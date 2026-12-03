using System.Globalization;
using System.Text;

namespace server.Shared.Export;

/// <summary>
/// Ghi CSV chuẩn RFC 4180 (dấu phẩy, CRLF) theo luồng, an toàn khi mở bằng Excel (PR-25, thiết kế mục C3):
/// <list type="bullet">
/// <item>BOM UTF-8 ở đầu file để Excel không đọc nhầm tiếng Việt thành Windows-1252.</item>
/// <item>Ô văn bản bắt đầu bằng <c>= + - @</c>, tab, CR được thêm <c>'</c> ở đầu (chống chèn công thức, OWASP) —
///   tên khách, tên công ty là dữ liệu người dùng tự nhập.</item>
/// <item>Ô có dấu phẩy, ngoặc kép, xuống dòng được bọc ngoặc kép, ngoặc kép bên trong nhân đôi.</item>
/// <item>Số ghi nguyên, không dấu phân cách (Excel vùng nào cũng hiểu là số); ngày ISO theo giờ Việt Nam.</item>
/// </list>
/// Không tự đóng luồng đích (luồng là <c>Response.Body</c> do ASP.NET Core quản lý). Mỗi dòng gom vào bộ nhớ rồi
/// ghi bằng <c>WriteAsync</c>: Kestrel cấm ghi đồng bộ vào <c>Response.Body</c>, mà <c>StreamWriter.Write</c> tự flush
/// ĐỒNG BỘ khi bộ đệm đầy ⇒ file lớn sẽ hỏng giữa chừng.
/// </summary>
public sealed class CsvWriter : ITableWriter
{
    public static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    /// <summary>Ký tự đầu ô khiến Excel/LibreOffice/Google Sheets hiểu là công thức.</summary>
    private static readonly char[] FormulaStarts = ['=', '+', '-', '@', '\t', '\r'];

    private readonly StreamWriter _writer;
    private readonly StringBuilder _row = new(512);
    private bool _firstInRow = true;

    public CsvWriter(Stream output)
    {
        // UTF8Encoding(true) ⇒ StreamWriter tự ghi BOM ở byte đầu tiên.
        _writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), bufferSize: 16 * 1024, leaveOpen: true);
    }

    /// <summary>Ô văn bản (null ⇒ ô trống).</summary>
    public CsvWriter Text(string? value)
    {
        Separator();
        _row.Append(Escape(value));
        return this;
    }

    public CsvWriter Number(long? value)
    {
        Separator();
        if (value is long v)
        {
            _row.Append(v.ToString(CultureInfo.InvariantCulture));
        }

        return this;
    }

    /// <summary>Thời điểm theo giờ Việt Nam, <c>yyyy-MM-dd HH:mm:ss</c> (null ⇒ ô trống).</summary>
    public CsvWriter Time(DateTimeOffset? value)
    {
        Separator();
        if (value is DateTimeOffset t)
        {
            _row.Append(t.ToOffset(VietnamOffset).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        }

        return this;
    }

    /// <summary>Một dòng toàn văn bản (dòng tiêu đề).</summary>
    public Task RowAsync(params string?[] texts)
    {
        foreach (string? t in texts)
        {
            Text(t);
        }

        return EndRowAsync();
    }

    public async Task EndRowAsync()
    {
        _row.Append("\r\n");
        await _writer.WriteAsync(_row);
        _row.Clear();
        _firstInRow = true;
    }

    public Task FlushAsync() => _writer.FlushAsync();

    ITableWriter ITableWriter.Text(string? value) => Text(value);

    ITableWriter ITableWriter.Number(long? value) => Number(value);

    ITableWriter ITableWriter.Time(DateTimeOffset? value) => Time(value);

    Task ITableWriter.HeaderAsync(IReadOnlyList<string> titles) => RowAsync([.. titles]);

    /// <summary>CSV ghi theo luồng nên "kết thúc" chỉ là đẩy nốt bộ đệm.</summary>
    public Task CompleteAsync() => _writer.FlushAsync();

    public async ValueTask DisposeAsync()
    {
        await _writer.FlushAsync();
        await _writer.DisposeAsync();
    }

    /// <summary>Thoát một ô văn bản: chặn công thức rồi bọc ngoặc kép khi cần.</summary>
    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (Array.IndexOf(FormulaStarts, value[0]) >= 0)
        {
            value = "'" + value;
        }

        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    private void Separator()
    {
        if (!_firstInRow)
        {
            _row.Append(',');
        }

        _firstInRow = false;
    }
}
