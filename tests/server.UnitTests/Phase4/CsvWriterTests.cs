using System.Text;
using server.Shared.Csv;

namespace server.UnitTests.Phase4;

/// <summary>PR-25: ghi CSV an toàn khi mở bằng Excel (thiết kế mục C3).</summary>
public class CsvWriterTests
{
    private static async Task<byte[]> WriteAsync(Func<CsvWriter, Task> body)
    {
        using var ms = new MemoryStream();
        await using (var csv = new CsvWriter(ms))
        {
            await body(csv);
        }

        return ms.ToArray();
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes.AsSpan(3));

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+84 912", "'+84 912")]
    [InlineData("-5", "'-5")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\tTab", "'\tTab")]
    [InlineData("\rCR", "\"'\rCR\"")]
    public void Cells_that_start_like_a_formula_get_an_apostrophe(string value, string expected)
        => Assert.Equal(expected, CsvWriter.Escape(value));

    [Theory]
    [InlineData("Nguyễn Văn An", "Nguyễn Văn An")]
    [InlineData("Công ty A, B", "\"Công ty A, B\"")]
    [InlineData("Phần mềm \"xịn\"", "\"Phần mềm \"\"xịn\"\"\"")]
    [InlineData("dòng 1\ndòng 2", "\"dòng 1\ndòng 2\"")]
    [InlineData("a=b", "a=b")] // dấu = ở giữa không phải công thức
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Commas_quotes_and_newlines_are_quoted(string? value, string expected)
        => Assert.Equal(expected, CsvWriter.Escape(value));

    [Fact]
    public void A_formula_with_a_comma_is_both_neutralised_and_quoted()
        => Assert.Equal("\"'=HYPERLINK(\"\"http://x\"\",\"\"bấm\"\")\"", CsvWriter.Escape("=HYPERLINK(\"http://x\",\"bấm\")"));

    [Fact]
    public async Task File_starts_with_a_utf8_bom_and_uses_crlf()
    {
        byte[] bytes = await WriteAsync(async csv =>
        {
            await csv.RowAsync("Tên", "Ghi chú");
            await csv.Text("Đặng").Text(null).EndRowAsync();
        });

        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        Assert.Equal("Tên,Ghi chú\r\nĐặng,\r\n", Text(bytes));
    }

    [Fact]
    public async Task Numbers_have_no_separators_and_times_are_vietnam_iso()
    {
        string text = Text(await WriteAsync(async csv =>
            await csv.Number(1_990_000).Number(null).Number(-5)
                .Time(new DateTimeOffset(2026, 12, 1, 17, 30, 5, TimeSpan.Zero)).Time(null)
                .EndRowAsync()));

        // 17:30 UTC = 00:30 ngày hôm sau giờ Việt Nam. Số âm do server sinh không bị thêm ' (không phải ô văn bản).
        Assert.Equal("1990000,,-5,2026-12-02 00:30:05,\r\n", text);
    }

    [Fact]
    public async Task Large_files_never_write_synchronously()
    {
        // Kestrel cấm ghi đồng bộ vào Response.Body: luồng này ném nếu ai gọi Write/Flush đồng bộ.
        await using var target = new AsyncOnlyStream();
        await using (var csv = new CsvWriter(target))
        {
            for (int i = 0; i < 5_000; i++)
            {
                await csv.Text("Phần mềm bản quyền " + i).Number(i).EndRowAsync();
            }
        }

        Assert.True(target.Length > 100_000);
    }

    private sealed class AsyncOnlyStream : Stream
    {
        private readonly MemoryStream _inner = new();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException("ghi đồng bộ");

        public override void Write(ReadOnlySpan<byte> buffer) => throw new InvalidOperationException("ghi đồng bộ");

        public override void Flush() => throw new InvalidOperationException("flush đồng bộ");

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _inner.WriteAsync(buffer, ct);

        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
