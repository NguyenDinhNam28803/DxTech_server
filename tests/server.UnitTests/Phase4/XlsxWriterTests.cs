using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;
using server.Shared.Export;

namespace server.UnitTests.Phase4;

/// <summary>PR-25b: file Excel — MST giữ số 0 đầu (review PR #25 mục M2), không có công thức, đúng lược đồ OOXML.</summary>
public class XlsxWriterTests
{
    private static async Task<byte[]> WriteAsync(Func<ITableWriter, Task> body, bool complete = true)
    {
        var target = new AsyncOnlyStream(); // Kestrel: cấm ghi đồng bộ
        await using (var xlsx = new XlsxWriter(target, "Đơn hàng"))
        {
            await body(xlsx);
            if (complete)
            {
                await xlsx.CompleteAsync();
            }
        }

        return target.ToArray();
    }

    private static Task<byte[]> SampleAsync() => WriteAsync(async x =>
    {
        await x.HeaderAsync(["Mã đơn", "Mã số thuế", "Tổng (VND)", "Ngày tạo", "Ghi chú"]);
        await x.Text("DX123").Text("0101234567").Number(1_990_000)
            .Time(new DateTimeOffset(2026, 12, 1, 17, 30, 5, TimeSpan.Zero)).Text("=HYPERLINK(\"http://x\",\"bấm\")").EndRowAsync();
        await x.Text("DX124").Text("0312345678001").Number(null).Time(null).Text(null).EndRowAsync();
    });

    private static (SpreadsheetDocument Doc, Cell[][] Rows) Open(byte[] bytes)
    {
        SpreadsheetDocument doc = SpreadsheetDocument.Open(new MemoryStream(bytes), false);
        WorksheetPart sheet = doc.WorkbookPart!.WorksheetParts.Single();
        Cell[][] rows = sheet.Worksheet.Descendants<Row>().Select(r => r.Elements<Cell>().ToArray()).ToArray();
        return (doc, rows);
    }

    private static Cell At(Cell[][] rows, string reference) => rows.SelectMany(r => r).Single(c => c.CellReference == reference);

    [Fact]
    public async Task File_is_valid_ooxml_with_one_named_sheet()
    {
        (SpreadsheetDocument doc, _) = Open(await SampleAsync());
        using (doc)
        {
            Assert.Empty(new OpenXmlValidator().Validate(doc));
            Assert.Equal("Đơn hàng", doc.WorkbookPart!.Workbook.Sheets!.Elements<Sheet>().Single().Name!.Value);
        }
    }

    [Fact]
    public async Task Tax_codes_stay_text_so_excel_keeps_the_leading_zero()
    {
        (SpreadsheetDocument doc, Cell[][] rows) = Open(await SampleAsync());
        using (doc)
        {
            foreach ((string reference, string mst) in new[] { ("B2", "0101234567"), ("B3", "0312345678001") })
            {
                Cell c = At(rows, reference);
                Assert.Equal(CellValues.InlineString, c.DataType!.Value);
                Assert.Equal(mst, c.InlineString!.Text!.Text);
            }
        }
    }

    [Fact]
    public async Task Text_that_looks_like_a_formula_is_a_plain_string_without_an_apostrophe()
    {
        (SpreadsheetDocument doc, Cell[][] rows) = Open(await SampleAsync());
        using (doc)
        {
            Assert.Empty(rows.SelectMany(r => r).Where(c => c.CellFormula is not null));
            Assert.Equal("=HYPERLINK(\"http://x\",\"bấm\")", At(rows, "E2").InlineString!.Text!.Text);
        }
    }

    [Fact]
    public async Task Money_is_a_number_with_separators_and_times_are_vietnam_dates()
    {
        (SpreadsheetDocument doc, Cell[][] rows) = Open(await SampleAsync());
        using (doc)
        {
            CellFormat[] formats = doc.WorkbookPart!.WorkbookStylesPart!.Stylesheet.CellFormats!.Elements<CellFormat>().ToArray();

            Cell money = At(rows, "C2");
            Assert.Null(money.DataType); // không có t ⇒ mặc định là ô số
            Assert.Equal("1990000", money.CellValue!.Text);
            Assert.Equal(3u, formats[money.StyleIndex!.Value].NumberFormatId!.Value); // #,##0

            // 17:30:05 UTC ngày 01/12 = 00:30:05 ngày 02/12 giờ Việt Nam.
            Cell time = At(rows, "D2");
            Assert.Equal(new DateTime(2026, 12, 2, 0, 30, 5), DateTime.FromOADate(double.Parse(time.CellValue!.Text, System.Globalization.CultureInfo.InvariantCulture)));
            uint fmt = formats[time.StyleIndex!.Value].NumberFormatId!.Value;
            Assert.Equal("yyyy-mm-dd hh:mm:ss", doc.WorkbookPart.WorkbookStylesPart.Stylesheet.NumberingFormats!
                .Elements<NumberingFormat>().Single(n => n.NumberFormatId!.Value == fmt).FormatCode!.Value);

            Assert.Equal(["A3", "B3"], rows[2].Select(c => c.CellReference!.Value)); // ô null ⇒ bỏ trống, không ghi ô rỗng
        }
    }

    [Fact]
    public async Task Header_is_bold_and_frozen()
    {
        (SpreadsheetDocument doc, Cell[][] rows) = Open(await SampleAsync());
        using (doc)
        {
            Stylesheet styles = doc.WorkbookPart!.WorkbookStylesPart!.Stylesheet;
            CellFormat header = styles.CellFormats!.Elements<CellFormat>().ElementAt((int)rows[0][0].StyleIndex!.Value);
            Assert.NotNull(styles.Fonts!.Elements<Font>().ElementAt((int)header.FontId!.Value).Bold);
            Assert.Equal(5, rows[0].Length);

            Pane pane = doc.WorkbookPart.WorksheetParts.Single().Worksheet.Descendants<Pane>().Single();
            Assert.Equal(PaneStateValues.Frozen, pane.State!.Value);
            Assert.Equal("A2", pane.TopLeftCell!.Value);
        }
    }

    [Fact]
    public async Task A_failed_export_sends_nothing()
    {
        byte[] bytes = await WriteAsync(async x =>
        {
            await x.HeaderAsync(["A"]);
            await x.Text("dở dang").EndRowAsync();
        }, complete: false);

        Assert.Empty(bytes); // client nhận ProblemDetails thay vì một file .xlsx hỏng
    }

    [Fact]
    public async Task Large_files_never_write_synchronously_and_stay_valid()
    {
        byte[] bytes = await WriteAsync(async x =>
        {
            await x.HeaderAsync(["Tên", "Số"]);
            for (int i = 0; i < 20_000; i++)
            {
                await x.Text("Phần mềm bản quyền " + i).Number(i).EndRowAsync();
            }
        });

        (SpreadsheetDocument doc, Cell[][] rows) = Open(bytes);
        using (doc)
        {
            Assert.Equal(20_001, rows.Length);
            Assert.Equal("19999", At(rows, "B20001").CellValue!.Text);
        }
    }

    [Theory]
    [InlineData("Tên\u0001lạ\u0008", "Tênlạ")] // ký tự điều khiển: XML 1.0 không cho phép ⇒ bỏ
    [InlineData("Đẹp 😀 quá", "Đẹp 😀 quá")] // emoji (cặp surrogate) giữ nguyên
    [InlineData("dòng 1\r\ndòng 2\tTab", "dòng 1\r\ndòng 2\tTab")]
    [InlineData(null, "")]
    public void Clean_keeps_only_xml_characters(string? value, string expected) => Assert.Equal(expected, XlsxWriter.Clean(value));

    [Fact]
    public void Clean_drops_a_lone_surrogate() // không để trong InlineData: xUnit đổi nửa cặp lẻ thành U+FFFD khi tuần tự hoá
        => Assert.Equal("lẻ", XlsxWriter.Clean("lẻ" + (char)0xD800));

    [Fact]
    public void Clean_cuts_at_the_excel_cell_limit_without_splitting_a_surrogate_pair()
    {
        Assert.Equal(XlsxWriter.MaxCellLength, XlsxWriter.Clean(new string('a', 40_000)).Length);
        string tricky = new string('a', XlsxWriter.MaxCellLength - 1) + "😀";
        Assert.Equal(XlsxWriter.MaxCellLength - 1, XlsxWriter.Clean(tricky).Length);
    }

    [Theory]
    [InlineData(0, "A")]
    [InlineData(25, "Z")]
    [InlineData(26, "AA")]
    [InlineData(21, "V")] // cột thứ 22 = cột cuối của file đơn hàng
    [InlineData(701, "ZZ")]
    [InlineData(702, "AAA")]
    public void Column_names_follow_excel(int index, string name) => Assert.Equal(name, XlsxWriter.ColumnName(index));
}
