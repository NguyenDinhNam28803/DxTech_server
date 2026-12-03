using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace server.Shared.Export;

/// <summary>
/// Ghi file Excel (.xlsx) một trang tính theo luồng (PR-25b, code review PR #25 mục M2).
/// <list type="bullet">
/// <item>Ô văn bản là <c>inlineStr</c> ⇒ Excel KHÔNG đoán kiểu: MST <c>0101234567</c> giữ nguyên số 0 đầu, và văn bản
///   không bao giờ thành công thức (XLSX tách hẳn ô công thức <c>&lt;f&gt;</c> khỏi ô chuỗi) ⇒ không cần thêm <c>'</c> như CSV.</item>
/// <item>Tiền/số lượng là ô số, định dạng <c>#,##0</c>. Thời điểm là ô ngày (giờ Việt Nam), định dạng <c>yyyy-mm-dd hh:mm:ss</c>.</item>
/// <item>Dòng tiêu đề chữ đậm, cố định khi cuộn.</item>
/// </list>
/// <para>
/// <b>Vì sao tự ghi gói OOXML thay vì dùng Open XML SDK:</b> SDK cần đọc lại gói khi thêm phần ⇒ gói phải mở đọc-ghi ⇒
/// <see cref="ZipArchive"/> chế độ Update giữ TOÀN BỘ trang tính (XML chưa nén) trong RAM tới lúc đóng — đo được ~257 MB bộ nhớ
/// managed cho 50.000 dòng × 22 cột. Ở đây zip mở chế độ <see cref="ZipArchiveMode.Create"/> (ghi tuần tự, nén ngay) và
/// trang tính ghi bằng <see cref="XmlWriter"/> ⇒ bộ nhớ gần như cố định. Gói chỉ có 6 phần tối thiểu; test kiểm tra file bằng
/// <c>OpenXmlValidator</c> của SDK (SDK chỉ là phụ thuộc của test).
/// </para>
/// <para>
/// Kestrel cấm ghi đồng bộ vào <c>Response.Body</c>, mà <see cref="XmlWriter"/>/<see cref="DeflateStream"/> ghi đồng bộ; file zip
/// cũng chỉ hoàn chỉnh khi có mục lục ở cuối. Nên ghi vào file tạm (tự xoá khi đóng), xong mới chép BẤT ĐỒNG BỘ sang luồng đích
/// trong <see cref="CompleteAsync"/>. Lỗi giữa chừng ⇒ không gọi <see cref="CompleteAsync"/> ⇒ không byte nào rời server,
/// client nhận ProblemDetails 500 thay vì một file hỏng.
/// </para>
/// </summary>
public sealed class XlsxWriter : ITableWriter
{
    /// <summary>Excel giới hạn 32.767 ký tự mỗi ô.</summary>
    internal const int MaxCellLength = 32_767;

    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string PackageRels = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string DocRels = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private const string MoneyStyle = "1";
    private const string DateStyle = "2";
    private const string HeaderStyle = "3";

    private static readonly XmlWriterSettings Settings = new() { Encoding = new UTF8Encoding(false), CloseOutput = true };

    private readonly Stream _output;
    private readonly FileStream _temp;
    private readonly ZipArchive _zip;
    private XmlWriter? _sheet;
    private string? _style;
    private uint _row;
    private int _column;
    private bool _rowOpen;
    private bool _completed;

    public XlsxWriter(Stream output, string sheetName)
    {
        _output = output;
        _temp = new FileStream(
            Path.Combine(Path.GetTempPath(), $"dxtechs-export-{Guid.NewGuid():N}.xlsx"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        _zip = new ZipArchive(_temp, ZipArchiveMode.Create, leaveOpen: true);

        // Các phần cố định (nhỏ) ghi trước; trang tính mở sau cùng và giữ mở tới khi xong (Create chỉ cho mở 1 mục một lúc).
        Part("[Content_Types].xml", x =>
        {
            x.WriteStartElement("Types", ContentTypes);
            Default(x, "rels", "application/vnd.openxmlformats-package.relationships+xml");
            Default(x, "xml", "application/xml");
            Override(x, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
            Override(x, "/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
            Override(x, "/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
            x.WriteEndElement();
        });
        Part("_rels/.rels", x => Relationships(x, ("rId1", $"{DocRels}/officeDocument", "xl/workbook.xml")));
        Part("xl/workbook.xml", x =>
        {
            x.WriteStartElement("workbook", Main);
            x.WriteAttributeString("xmlns", "r", null, DocRels);
            x.WriteStartElement("sheets", Main);
            x.WriteStartElement("sheet", Main);
            x.WriteAttributeString("name", sheetName);
            x.WriteAttributeString("sheetId", "1");
            x.WriteAttributeString("id", DocRels, "rId1");
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteEndElement();
        });
        Part("xl/_rels/workbook.xml.rels", x => Relationships(x,
            ("rId1", $"{DocRels}/worksheet", "worksheets/sheet1.xml"),
            ("rId2", $"{DocRels}/styles", "styles.xml")));
        Part("xl/styles.xml", WriteStyles);
    }

    public ITableWriter Text(string? value)
    {
        string text = Clean(value);
        if (text.Length > 0)
        {
            XmlWriter x = BeginCell(type: "inlineStr", style: _style);
            x.WriteStartElement("is", Main);
            x.WriteStartElement("t", Main);
            x.WriteAttributeString("xml", "space", null, "preserve");
            x.WriteString(text);
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteEndElement();
        }

        _column++;
        return this;
    }

    public ITableWriter Number(long? value)
    {
        if (value is long v)
        {
            Value(MoneyStyle, v.ToString(CultureInfo.InvariantCulture));
        }

        _column++;
        return this;
    }

    public ITableWriter Time(DateTimeOffset? value)
    {
        if (value is DateTimeOffset t)
        {
            // Excel không có múi giờ: lưu "giờ đồng hồ Việt Nam" dưới dạng số ngày OLE.
            Value(DateStyle, t.ToOffset(CsvWriter.VietnamOffset).DateTime.ToOADate().ToString("R", CultureInfo.InvariantCulture));
        }

        _column++;
        return this;
    }

    public Task HeaderAsync(IReadOnlyList<string> titles)
    {
        Start(titles.Count);
        _style = HeaderStyle;
        foreach (string title in titles)
        {
            Text(title);
        }

        _style = null;
        return EndRowAsync();
    }

    public Task EndRowAsync()
    {
        XmlWriter x = Start(_column);
        if (!_rowOpen)
        {
            OpenRow(x); // dòng không có ô nào vẫn chiếm một dòng
        }

        x.WriteEndElement(); // row
        _rowOpen = false;
        _column = 0;
        return Task.CompletedTask;
    }

    public async Task CompleteAsync()
    {
        XmlWriter x = Start(1);
        if (_rowOpen)
        {
            await EndRowAsync();
        }

        x.WriteEndElement(); // sheetData
        x.WriteEndElement(); // worksheet
        x.WriteEndDocument();
        x.Dispose(); // đóng mục zip của trang tính
        _sheet = null;
        _zip.Dispose(); // ghi mục lục zip
        _completed = true;

        _temp.Position = 0;
        await _temp.CopyToAsync(_output);
        await _output.FlushAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_completed)
        {
            try
            {
                _sheet?.Dispose();
                _zip.Dispose();
            }
            catch (Exception)
            {
                // Bỏ file dở; lỗi gốc đã được ném từ chỗ ghi dữ liệu. File tạm tự xoá khi đóng.
            }
        }

        await _temp.DisposeAsync();
    }

    /// <summary>Bỏ ký tự XML 1.0 không cho phép (ký tự điều khiển, nửa cặp surrogate lẻ) và cắt ở giới hạn của Excel.</summary>
    internal static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        StringBuilder? sb = null;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                sb?.Append(c).Append(value[i + 1]);
                i++;
                continue;
            }

            bool ok = XmlConvert.IsXmlChar(c); // loại cả nửa cặp surrogate lẻ (D800–DFFF không thuộc Char của XML 1.0)
            if (!ok && sb is null)
            {
                sb = new StringBuilder(value.Length).Append(value, 0, i);
            }
            else if (ok)
            {
                sb?.Append(c);
            }
        }

        string clean = sb?.ToString() ?? value;
        if (clean.Length > MaxCellLength)
        {
            int cut = char.IsHighSurrogate(clean[MaxCellLength - 1]) ? MaxCellLength - 1 : MaxCellLength;
            clean = clean[..cut];
        }

        return clean;
    }

    /// <summary>Số thứ tự cột (bắt đầu 0) ⇒ chữ cột Excel: 0 → A, 25 → Z, 26 → AA.</summary>
    internal static string ColumnName(int index)
    {
        string name = "";
        for (int n = index + 1; n > 0; n = (n - 1) / 26)
        {
            name = (char)('A' + ((n - 1) % 26)) + name;
        }

        return name;
    }

    private void Value(string style, string number)
    {
        XmlWriter x = BeginCell(type: null, style: style);
        x.WriteElementString("v", Main, number);
        x.WriteEndElement();
    }

    private XmlWriter BeginCell(string? type, string? style)
    {
        XmlWriter x = Start(_column + 1);
        if (!_rowOpen)
        {
            OpenRow(x);
        }

        x.WriteStartElement("c", Main);
        x.WriteAttributeString("r", ColumnName(_column) + _row.ToString(CultureInfo.InvariantCulture));
        if (style is not null)
        {
            x.WriteAttributeString("s", style);
        }

        if (type is not null)
        {
            x.WriteAttributeString("t", type);
        }

        return x;
    }

    private void OpenRow(XmlWriter x)
    {
        _row++;
        x.WriteStartElement("row", Main);
        x.WriteAttributeString("r", _row.ToString(CultureInfo.InvariantCulture));
        _rowOpen = true;
    }

    /// <summary>Mở trang tính ở lần ghi đầu: cố định dòng 1, độ rộng cột, rồi mở <c>sheetData</c> (thứ tự theo lược đồ OOXML).</summary>
    private XmlWriter Start(int columns)
    {
        if (_sheet is not null)
        {
            return _sheet;
        }

        XmlWriter x = XmlWriter.Create(_zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.Fastest).Open(), Settings);
        x.WriteStartDocument(standalone: true);
        x.WriteStartElement("worksheet", Main);
        x.WriteStartElement("sheetViews", Main);
        x.WriteStartElement("sheetView", Main);
        x.WriteAttributeString("tabSelected", "1");
        x.WriteAttributeString("workbookViewId", "0");
        x.WriteStartElement("pane", Main);
        x.WriteAttributeString("ySplit", "1");
        x.WriteAttributeString("topLeftCell", "A2");
        x.WriteAttributeString("activePane", "bottomLeft");
        x.WriteAttributeString("state", "frozen");
        x.WriteEndElement();
        x.WriteEndElement();
        x.WriteEndElement();
        x.WriteStartElement("cols", Main);
        x.WriteStartElement("col", Main);
        x.WriteAttributeString("min", "1");
        x.WriteAttributeString("max", Math.Max(columns, 1).ToString(CultureInfo.InvariantCulture));
        x.WriteAttributeString("width", "20");
        x.WriteAttributeString("customWidth", "1");
        x.WriteEndElement();
        x.WriteEndElement();
        x.WriteStartElement("sheetData", Main);
        _sheet = x;
        return x;
    }

    private void Part(string name, Action<XmlWriter> write)
    {
        using XmlWriter x = XmlWriter.Create(_zip.CreateEntry(name, CompressionLevel.Fastest).Open(), Settings);
        x.WriteStartDocument(standalone: true);
        write(x);
        x.WriteEndDocument();
    }

    private static void Default(XmlWriter x, string extension, string contentType)
    {
        x.WriteStartElement("Default", ContentTypes);
        x.WriteAttributeString("Extension", extension);
        x.WriteAttributeString("ContentType", contentType);
        x.WriteEndElement();
    }

    private static void Override(XmlWriter x, string part, string contentType)
    {
        x.WriteStartElement("Override", ContentTypes);
        x.WriteAttributeString("PartName", part);
        x.WriteAttributeString("ContentType", contentType);
        x.WriteEndElement();
    }

    private static void Relationships(XmlWriter x, params (string Id, string Type, string Target)[] rels)
    {
        x.WriteStartElement("Relationships", PackageRels);
        foreach ((string id, string type, string target) in rels)
        {
            x.WriteStartElement("Relationship", PackageRels);
            x.WriteAttributeString("Id", id);
            x.WriteAttributeString("Type", type);
            x.WriteAttributeString("Target", target);
            x.WriteEndElement();
        }

        x.WriteEndElement();
    }

    /// <summary>Kiểu ô: 0 mặc định · 1 số <c>#,##0</c> · 2 ngày giờ · 3 tiêu đề đậm.</summary>
    private static void WriteStyles(XmlWriter x)
    {
        x.WriteStartElement("styleSheet", Main);

        x.WriteStartElement("numFmts", Main);
        x.WriteAttributeString("count", "1");
        x.WriteStartElement("numFmt", Main);
        x.WriteAttributeString("numFmtId", "164"); // id ≥ 164 là định dạng tự khai báo
        x.WriteAttributeString("formatCode", "yyyy-mm-dd hh:mm:ss");
        x.WriteEndElement();
        x.WriteEndElement();

        x.WriteStartElement("fonts", Main);
        x.WriteAttributeString("count", "2");
        foreach (bool bold in new[] { false, true })
        {
            x.WriteStartElement("font", Main);
            if (bold)
            {
                x.WriteStartElement("b", Main);
                x.WriteEndElement();
            }

            x.WriteStartElement("sz", Main);
            x.WriteAttributeString("val", "11");
            x.WriteEndElement();
            x.WriteStartElement("name", Main);
            x.WriteAttributeString("val", "Calibri");
            x.WriteEndElement();
            x.WriteEndElement();
        }

        x.WriteEndElement();

        x.WriteStartElement("fills", Main);
        x.WriteAttributeString("count", "2");
        foreach (string pattern in new[] { "none", "gray125" })
        {
            x.WriteStartElement("fill", Main);
            x.WriteStartElement("patternFill", Main);
            x.WriteAttributeString("patternType", pattern);
            x.WriteEndElement();
            x.WriteEndElement();
        }

        x.WriteEndElement();

        x.WriteStartElement("borders", Main);
        x.WriteAttributeString("count", "1");
        x.WriteStartElement("border", Main);
        foreach (string side in new[] { "left", "right", "top", "bottom", "diagonal" })
        {
            x.WriteStartElement(side, Main);
            x.WriteEndElement();
        }

        x.WriteEndElement();
        x.WriteEndElement();

        x.WriteStartElement("cellStyleXfs", Main);
        x.WriteAttributeString("count", "1");
        Xf(x, numFmt: "0", font: "0", xfId: null, apply: null);
        x.WriteEndElement();

        x.WriteStartElement("cellXfs", Main);
        x.WriteAttributeString("count", "4");
        Xf(x, "0", "0", "0", null);
        Xf(x, "3", "0", "0", "applyNumberFormat");
        Xf(x, "164", "0", "0", "applyNumberFormat");
        Xf(x, "0", "1", "0", "applyFont");
        x.WriteEndElement();

        x.WriteStartElement("cellStyles", Main);
        x.WriteAttributeString("count", "1");
        x.WriteStartElement("cellStyle", Main);
        x.WriteAttributeString("name", "Normal");
        x.WriteAttributeString("xfId", "0");
        x.WriteAttributeString("builtinId", "0");
        x.WriteEndElement();
        x.WriteEndElement();

        x.WriteEndElement();
    }

    private static void Xf(XmlWriter x, string numFmt, string font, string? xfId, string? apply)
    {
        x.WriteStartElement("xf", Main);
        x.WriteAttributeString("numFmtId", numFmt);
        x.WriteAttributeString("fontId", font);
        x.WriteAttributeString("fillId", "0");
        x.WriteAttributeString("borderId", "0");
        if (xfId is not null)
        {
            x.WriteAttributeString("xfId", xfId);
        }

        if (apply is not null)
        {
            x.WriteAttributeString(apply, "1");
        }

        x.WriteEndElement();
    }
}
