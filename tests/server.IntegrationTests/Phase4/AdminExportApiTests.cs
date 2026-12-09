using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using server.IntegrationTests.Infrastructure;
using server.Infrastructure.Persistence;
using server.Modules.Catalog.Domain;
using server.Modules.Inventory.Features.Import;
using server.Modules.Payments.Features.Sepay;

namespace server.IntegrationTests.Phase4;

/// <summary>
/// PR-25: xuất CSV đơn hàng / khách hàng qua HTTP như web gọi, trên PostgreSQL thật — bộ lọc giống trang danh sách,
/// không lộ key, chống chèn công thức, nhật ký, giới hạn dòng, hạn mức theo admin. Kèm S6 (khoản lệch tối đa 200 dòng).
/// PR-25b: định dạng XLSX (MST giữ số 0 đầu), nhãn trạng thái tiếng Việt, ngày biên ⇒ 400, <c>Retry-After</c>, cấu hình sai ⇒ không khởi động.
/// </summary>
public class AdminExportApiTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private const string Password = "Ngựa vằn chạy 42 vòng";

    public Task InitializeAsync() => TestDatabase.EnsureMigratedAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------- Đơn hàng ----------

    [Fact]
    public async Task Order_export_matches_the_list_filter_has_one_row_per_line_and_never_leaks_keys()
    {
        Account admin = await AccountAsync("admin");
        string tag = TestDatabase.Word();
        Account buyer = await AccountAsync(name: "Khách " + tag);
        (Guid keyed, string keySecret) = await KeyedVariantAsync(250_000);
        Guid manual = await VariantAsync(100_000, DeliveryType.Manual);

        // Đơn 2 gói, có thông tin hoá đơn, đã trả ⇒ key được giao. Đơn thứ hai chờ thanh toán.
        JsonElement paid = await OrderAsync(buyer, [(keyed, 1), (manual, 2)],
            vat: new { companyName = "Công ty TNHH \"Bản Quyền\", Chi nhánh 1", taxCode = "0312345678", address = "12 Lê Lợi, Q1", email = "ketoan@cty.test" });
        await PayAsync(paid.GetProperty("code").GetString()!, 450_000);
        JsonElement pending = await OrderAsync(buyer, [(manual, 1)]);

        HttpResponseMessage res = await SendAsync(HttpMethod.Get, $"/api/admin/orders/export?q={Uri.EscapeDataString(tag)}", admin);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/csv", res.Content.Headers.ContentType!.MediaType);
        Assert.Equal("utf-8", res.Content.Headers.ContentType.CharSet);
        Assert.Equal("attachment", res.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Matches(@"^""?dxtechs-don-hang-\d{4}-\d{2}-\d{2}-\d{4}\.csv""?$", res.Content.Headers.ContentDisposition.FileName!);
        Assert.Contains("no-store", res.Headers.CacheControl!.ToString());

        byte[] bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        string text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.DoesNotContain(keySecret, text);
        Assert.DoesNotContain(keySecret[^4..], text);

        List<string[]> rows = Csv(text);
        Assert.Equal(22, rows[0].Length);
        List<string[]> data = rows.Skip(1).ToList();
        Assert.Equal(3, data.Count); // 2 dòng của đơn đã trả + 1 dòng của đơn chờ

        // Cùng bộ lọc trang danh sách ⇒ cùng tập đơn.
        JsonElement list = await JsonAsync(HttpMethod.Get, $"/api/admin/orders?q={Uri.EscapeDataString(tag)}&pageSize=100", admin);
        Assert.Equal(list.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("code").GetString()).Order(),
            data.Select(r => r[0]).Distinct().Order());

        string paidCode = paid.GetProperty("code").GetString()!;
        // Nhãn giống web (review N1). Key đã giao, gói giao tay còn chờ ⇒ đơn vẫn "đã nhận tiền, chờ giao".
        Assert.Equal(["Đã nhận tiền, chờ giao", "Đã nhận tiền, chờ giao"], data.Where(r => r[0] == paidCode).Select(r => r[1]));
        string[] line = data.Single(r => r[0] == paidCode && r[15].StartsWith(ManualSku, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Công ty TNHH \"Bản Quyền\", Chi nhánh 1", line[9]); // dấu phẩy + ngoặc kép đọc lại đúng
        Assert.Equal("0312345678", line[10]);
        Assert.Equal(["100000", "2", "200000", "450000", "0", "450000"], line[16..22]);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", line[2]);
        Assert.Equal("Chờ thanh toán", data.Single(r => r[0] == pending.GetProperty("code").GetString())[1]);

        JsonElement audit = await JsonAsync(HttpMethod.Get, $"/api/admin/audit?action=export.orders&entityType=export&actorId={admin.Id}", admin);
        JsonElement mine = audit.GetProperty("items").EnumerateArray().First(a => a.GetProperty("actorId").GetGuid() == admin.Id);
        Assert.Equal(3, mine.GetProperty("after").GetProperty("rowCount").GetInt32());
        Assert.Equal(tag, mine.GetProperty("after").GetProperty("filters").GetProperty("q").GetString());
    }

    [Fact]
    public async Task A_customer_name_that_looks_like_a_formula_is_neutralised_in_the_file()
    {
        Account admin = await AccountAsync("admin");
        string tag = TestDatabase.Word();
        Account evil = await AccountAsync(name: $"=HYPERLINK(\"http://evil.test/{tag}\",\"Bấm\")");
        await OrderAsync(evil, [(await VariantAsync(100_000, DeliveryType.Manual), 1)]);

        string orders = await CsvTextAsync($"/api/admin/orders/export?q={tag}", admin);
        string customers = await CsvTextAsync($"/api/admin/customers/export?q={tag}", admin);
        foreach (string text in new[] { orders, customers })
        {
            string cell = Csv(text).Skip(1).Single().Single(c => c.Contains(tag));
            Assert.StartsWith("'=HYPERLINK", cell);
        }
    }

    [Fact]
    public async Task Date_range_uses_vietnam_days_and_is_shared_with_the_list()
    {
        Account admin = await AccountAsync("admin");
        string tag = TestDatabase.Word();
        Account buyer = await AccountAsync(name: "Khách " + tag);
        JsonElement o = await OrderAsync(buyer, [(await VariantAsync(100_000, DeliveryType.Manual), 1)]);
        // 17:30 UTC ngày 01/03 = 00:30 ngày 02/03 giờ Việt Nam.
        await SqlAsync($"UPDATE sales.orders SET created_at = '2026-03-01T17:30:00Z' WHERE code = '{o.GetProperty("code").GetString()}'");

        foreach ((string range, int expected) in new[] { ("from=2026-03-02&to=2026-03-02", 1), ("to=2026-03-01", 0), ("from=2026-03-03", 0) })
        {
            JsonElement list = await JsonAsync(HttpMethod.Get, $"/api/admin/orders?q={tag}&{range}", admin);
            Assert.Equal(expected, list.GetProperty("total").GetInt32());
            Assert.Equal(expected, Csv(await CsvTextAsync($"/api/admin/orders/export?q={tag}&{range}", admin)).Count - 1);
        }

        HttpResponseMessage bad = await SendAsync(HttpMethod.Get, "/api/admin/orders/export?from=2026-03-05&to=2026-03-01", admin);
        await AssertProblemAsync(bad, HttpStatusCode.BadRequest, "sales.bad_range");
    }

    [Theory]
    [InlineData("from=0001-01-01")] // đổi sang UTC lùi về năm 0
    [InlineData("to=9999-12-31")] // + 1 ngày tràn DateOnly
    [InlineData("from=2019-12-31")]
    [InlineData("to=2101-01-01")]
    public async Task Dates_outside_2020_2100_are_rejected_with_400_not_500(string range)
    {
        Account admin = await AccountAsync("admin");
        await AssertProblemAsync(await SendAsync(HttpMethod.Get, $"/api/admin/orders?{range}", admin), HttpStatusCode.BadRequest, "sales.bad_range");
        long before = await AuditCountAsync(admin.Id);
        await AssertProblemAsync(await SendAsync(HttpMethod.Get, $"/api/admin/orders/export?{range}", admin), HttpStatusCode.BadRequest, "sales.bad_range");
        Assert.Equal(before, await AuditCountAsync(admin.Id));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/admin/orders?from=2020-01-01&to=2100-12-31", admin)).StatusCode);
    }

    // ---------- XLSX (PR-25b) ----------

    [Fact]
    public async Task Xlsx_export_keeps_tax_codes_as_text_and_has_the_same_rows_as_csv()
    {
        Account admin = await AccountAsync("admin");
        string tag = TestDatabase.Word();
        Account buyer = await AccountAsync(name: $"=HYPERLINK(\"http://evil.test/{tag}\",\"Bấm\")");
        await SqlAsync($"UPDATE identity.users SET tax_code = '0101234567' WHERE id = '{buyer.Id}'");
        JsonElement o = await OrderAsync(buyer, [(await VariantAsync(1_250_000, DeliveryType.Manual), 2)],
            vat: new { companyName = "Công ty " + tag, taxCode = "0312345678001", address = "1 Lê Lợi", email = "kt@cty.test" });
        await PayAsync(o.GetProperty("code").GetString()!, 2_500_000);

        HttpResponseMessage res = await SendAsync(HttpMethod.Get, $"/api/admin/orders/export?q={Uri.EscapeDataString(tag)}&format=XLSX", admin);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", res.Content.Headers.ContentType!.MediaType);
        Assert.Matches(@"^""?dxtechs-don-hang-\d{4}-\d{2}-\d{2}-\d{4}\.xlsx""?$", res.Content.Headers.ContentDisposition!.FileName!);

        using (SpreadsheetDocument doc = SpreadsheetDocument.Open(new MemoryStream(await res.Content.ReadAsByteArrayAsync()), false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(doc));
            string[][] rows = Sheet(doc);
            Assert.Equal(AdminExportsHeader.Order, rows[0]);
            string[] line = Assert.Single(rows.Skip(1));
            Assert.Equal("0312345678001", line[10]); // MST 13 số, số 0 đầu còn nguyên — lỗi M2 của bản CSV
            Assert.Equal("Đã nhận tiền, chờ giao", line[1]);
            Assert.StartsWith("=HYPERLINK", line[8]); // ô chuỗi, không phải công thức ⇒ không cần thêm '
            Assert.Equal(["1250000", "2", "2500000"], line[16..19]);
            Assert.Empty(doc.WorkbookPart!.WorksheetParts.Single().Worksheet.Descendants<CellFormula>());

            // Cùng dữ liệu với CSV: văn bản/số giống hệt; tên khách CSV có thêm ' ; ngày XLSX là số ngày OLE cùng giờ Việt Nam.
            string[] csv = Csv(await CsvTextAsync($"/api/admin/orders/export?q={Uri.EscapeDataString(tag)}", admin)).Skip(1).Single();
            int[] same = [0, 1, 7, .. Enumerable.Range(9, 13)];
            Assert.Equal(same.Select(i => csv[i]), same.Select(i => line[i]));
            Assert.Equal("'" + line[8], csv[8]);
            Assert.Equal(csv[2], DateTime.FromOADate(double.Parse(line[2], System.Globalization.CultureInfo.InvariantCulture))
                .ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        }

        using (SpreadsheetDocument doc = SpreadsheetDocument.Open(new MemoryStream(
                   await (await SendAsync(HttpMethod.Get, $"/api/admin/customers/export?q={Uri.EscapeDataString(tag)}&format=xlsx", admin)).Content.ReadAsByteArrayAsync()), false))
        {
            string[] c = Sheet(doc).Skip(1).Single();
            Assert.Equal(["Khách hàng", "Hoạt động"], c[2..4]);
            Assert.Equal("0101234567", c[5]);
        }

        JsonElement audit = await JsonAsync(HttpMethod.Get, $"/api/admin/audit?action=export.orders&entityType=export&actorId={admin.Id}", admin);
        Assert.Contains(audit.GetProperty("items").EnumerateArray(),
            a => a.GetProperty("after").GetProperty("filters").GetProperty("format").GetString() == "xlsx");
    }

    [Fact]
    public async Task Unknown_format_is_rejected_before_anything_is_logged()
    {
        Account admin = await AccountAsync("admin");
        foreach (string url in new[] { "/api/admin/orders/export?format=pdf", "/api/admin/customers/export?format=xls" })
        {
            await AssertProblemAsync(await SendAsync(HttpMethod.Get, url, admin), HttpStatusCode.BadRequest, "sales.bad_format");
        }

        Assert.Equal(0L, await AuditCountAsync(admin.Id));
    }

    // ---------- Khách hàng ----------

    [Fact]
    public async Task Customer_export_has_purchase_totals_tax_code_and_the_same_role_check_as_the_list()
    {
        Account admin = await AccountAsync("admin");
        string tag = TestDatabase.Word();
        Account buyer = await AccountAsync(name: "Khách " + tag);
        await SqlAsync($"UPDATE identity.users SET company_name = 'Công ty {tag}', tax_code = '0109999999' WHERE id = '{buyer.Id}'");
        JsonElement o = await OrderAsync(buyer, [(await VariantAsync(300_000, DeliveryType.Manual), 1)]);
        await PayAsync(o.GetProperty("code").GetString()!, 300_000);
        await OrderAsync(buyer, [(await VariantAsync(100_000, DeliveryType.Manual), 1)]); // chờ — không tính vào tổng chi

        List<string[]> rows = Csv(await CsvTextAsync($"/api/admin/customers/export?q={tag}&role=customer", admin));
        Assert.Equal(11, rows[0].Length);
        string[] r = Assert.Single(rows.Skip(1));
        Assert.Equal([buyer.Email, "Khách " + tag, "Khách hàng", "Hoạt động", $"Công ty {tag}", "0109999999"], r[..6]);
        Assert.Equal(["1", "300000"], r[8..10]);

        Assert.Single(Csv(await CsvTextAsync($"/api/admin/customers/export?q={tag}", admin)).Skip(1));
        Assert.Empty(Csv(await CsvTextAsync($"/api/admin/customers/export?q={tag}&role=admin", admin)).Skip(1));

        long before = await AuditCountAsync(admin.Id);
        await AssertProblemAsync(await SendAsync(HttpMethod.Get, "/api/admin/customers/export?role=root", admin), HttpStatusCode.BadRequest, "identity.bad_role");
        Assert.Equal(before, await AuditCountAsync(admin.Id)); // lỗi đầu vào không tính là đã xuất
    }

    // ---------- Quyền, giới hạn, hạn mức ----------

    [Fact]
    public async Task Only_admins_can_export()
    {
        foreach (Account who in new[] { await AccountAsync("editor"), await AccountAsync() })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/admin/orders/export", who)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/admin/customers/export", who)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/admin/orders/export", null)).StatusCode);
    }

    [Fact]
    public async Task Too_many_rows_returns_422_before_any_file_is_sent_and_is_not_logged()
    {
        WebApplicationFactory<Program> small = factory.WithWebHostBuilder(b => b.UseSetting("Sales:MaxExportRows", "2"));
        Account admin = await AccountAsync("admin");
        string tag = TestDatabase.Word();
        Account buyer = await AccountAsync(name: "Khách " + tag);
        Guid v = await VariantAsync(100_000, DeliveryType.Manual);
        await OrderAsync(buyer, [(v, 1)]);
        await OrderAsync(buyer, [(v, 1)]);

        Assert.Equal(2, Csv(await CsvTextAsync($"/api/admin/orders/export?q={tag}", admin, small)).Count - 1);
        await OrderAsync(buyer, [(v, 1)]);
        HttpResponseMessage res = await SendAsync(HttpMethod.Get, $"/api/admin/orders/export?q={tag}", admin, client: small.CreateClient());
        await AssertProblemAsync(res, (HttpStatusCode)422, "sales.export_too_large");
        Assert.Equal(1L, await AuditCountAsync(admin.Id));
    }

    [Fact]
    public async Task Each_admin_gets_10_exports_per_hour_even_when_requests_race()
    {
        Account admin = await AccountAsync("admin");
        Account other = await AccountAsync("admin");
        string none = "khong-khop-" + TestDatabase.Word();

        // 12 request song song của cùng một admin: khoá advisory xếp hàng ⇒ đúng 10 lần lọt.
        HttpResponseMessage[] burst = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            SendAsync(HttpMethod.Get, i % 2 == 0 ? $"/api/admin/orders/export?q={none}" : $"/api/admin/customers/export?q={none}", admin)));
        Assert.Equal(10, burst.Count(r => r.StatusCode == HttpStatusCode.OK));
        HttpResponseMessage limited = burst.First(r => r.StatusCode != HttpStatusCode.OK);
        await AssertProblemAsync(limited, HttpStatusCode.TooManyRequests, "sales.export_rate_limited");
        Assert.Equal(10L, await AuditCountAsync(admin.Id));

        // Retry-After (review L3): lần xuất cũ nhất trong cửa sổ vừa xảy ra ⇒ chờ gần trọn 1 giờ.
        TimeSpan wait = limited.Headers.RetryAfter!.Delta!.Value;
        Assert.InRange(wait.TotalSeconds, 3000, 3600);
        using (JsonDocument problem = JsonDocument.Parse(await limited.Content.ReadAsStringAsync()))
        {
            Assert.Equal((long)wait.TotalSeconds, problem.RootElement.GetProperty("retryAfterSeconds").GetInt64());
        }

        // Lùi 9 lần xuất về 59 phút trước ⇒ lần thứ 10 tính từ mới nhất hết hạn sau ~1 phút.
        await SqlAsync($"UPDATE audit.admin_actions SET created_at = now() - interval '59 minutes' WHERE id IN " +
                       $"(SELECT id FROM audit.admin_actions WHERE actor_id = '{admin.Id}' ORDER BY created_at LIMIT 9)");
        HttpResponseMessage soon = await SendAsync(HttpMethod.Get, $"/api/admin/orders/export?q={none}", admin);
        Assert.Equal(HttpStatusCode.TooManyRequests, soon.StatusCode);
        Assert.InRange(soon.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 61);

        // Hạn mức theo từng admin, không theo IP: admin khác (cùng máy) vẫn xuất được.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/api/admin/orders/export?q={none}", other)).StatusCode);

        // Lần xuất cũ hơn 1 giờ không còn tính.
        await SqlAsync($"UPDATE audit.admin_actions SET created_at = created_at - interval '61 minutes' WHERE actor_id = '{admin.Id}'");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/api/admin/orders/export?q={none}", admin)).StatusCode);
    }

    [Theory]
    [InlineData("Payments:UnresolvedPageSize", "0")]
    [InlineData("Payments:UnresolvedPageSize", "nhiều")]
    [InlineData("Sales:ExportsPerAdminPerHour", "0")]
    [InlineData("Sales:MaxExportRows", "-1")]
    public void Bad_limits_stop_the_api_at_startup_instead_of_failing_every_request(string key, string value)
    {
        // Review N2: trước đây Payments:UnresolvedPageSize sai ⇒ MỌI request đối soát trả 500.
        WebApplicationFactory<Program> bad = factory.WithWebHostBuilder(b => b.UseSetting(key, value));
        Exception e = Assert.ThrowsAny<Exception>(() => bad.CreateClient());
        // Range sai ⇒ OptionsValidationException; chữ thay cho số ⇒ lỗi chuyển đổi cấu hình (InvalidOperationException) — cả hai
        // đều nêu tên khoá để người vận hành biết sửa gì.
        string all = string.Join(" | ", Flatten(e).Select(x => $"{x.GetType().Name}: {x.Message}"));
        Assert.Contains(Flatten(e), x => x is Microsoft.Extensions.Options.OptionsValidationException or InvalidOperationException);
        Assert.Contains(key.Split(':')[1], all);
    }

    // ---------- S6 ----------

    [Fact]
    public async Task Unresolved_payments_are_capped_oldest_first_with_the_real_total_in_a_header()
    {
        // Cỡ trang nhỏ qua cấu hình (mặc định 200): không tạo hàng trăm khoản lệch trong DB mà các lớp test khác đang
        // dùng song song — test khác tìm khoản lệch MỚI của nó trong danh sách "cũ nhất trước".
        WebApplicationFactory<Program> small = factory.WithWebHostBuilder(b => b.UseSetting("Payments:UnresolvedPageSize", "3"));
        Account admin = await AccountAsync("admin");
        string tag = TestDatabase.Word();
        for (int i = 0; i < 4; i++)
        {
            await PayAsync($"KHONG MA {tag} {i}", 1_000 + i);
        }

        try
        {
            HttpResponseMessage res = await SendAsync(HttpMethod.Get, "/api/admin/payments/unresolved", admin, client: small.CreateClient());
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            long total = long.Parse(res.Headers.GetValues("X-Total-Count").Single());
            Assert.True(total >= 4, $"X-Total-Count = {total}");
            using JsonDocument doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(3, doc.RootElement.GetArrayLength());
            DateTimeOffset[] created = doc.RootElement.EnumerateArray().Select(p => p.GetProperty("createdAt").GetDateTimeOffset()).ToArray();
            Assert.Equal(created.Order(), created); // cũ nhất trước

            // Review R3: KHÔNG so bằng hai tổng đọc ở hai thời điểm — các lớp test khác chạy song song trên cùng database và có thể
            // thêm/giải quyết khoản lệch giữa hai request (test chập chờn). Chỉ kiểm điều chắc chắn đúng: cỡ trang mặc định lớn hơn
            // 3 thì trả nhiều dòng hơn, và header vẫn là tổng thật (≥ 4 khoản của riêng test này).
            HttpResponseMessage full = await SendAsync(HttpMethod.Get, "/api/admin/payments/unresolved", admin);
            Assert.True(long.Parse(full.Headers.GetValues("X-Total-Count").Single()) >= 4);
            using JsonDocument fullDoc = JsonDocument.Parse(await full.Content.ReadAsStringAsync());
            Assert.True(fullDoc.RootElement.GetArrayLength() > 3, "Cỡ trang mặc định phải lớn hơn cỡ trang thử (3).");
        }
        finally
        {
            await SqlAsync($"UPDATE payments.payments SET resolved_at = now(), resolved_by = '{admin.Id}', resolution_note = 'dọn test' " +
                           $"WHERE transfer_content LIKE 'KHONG MA {tag} %'");
        }
    }

    // ---------- Hỗ trợ ----------

    private sealed record Account(Guid Id, string Email, string Token);

    private const string ManualSku = "manual"; // đánh dấu cột SKU của gói giao tay (đặt ở VariantAsync)

    /// <summary>Đọc CSV RFC 4180 (ngoặc kép, dấu phẩy, xuống dòng trong ô).</summary>
    private static List<string[]> Csv(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') { quoted = false; }
                else { cell.Append(c); }
            }
            else if (c == '"') { quoted = true; }
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add([.. row]); row.Clear(); i++; }
            else { cell.Append(c); }
        }

        return rows;
    }

    private static IEnumerable<Exception> Flatten(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            yield return x;
            if (x is AggregateException agg)
            {
                foreach (Exception inner in agg.InnerExceptions.SelectMany(Flatten))
                {
                    yield return inner;
                }
            }
        }
    }

    /// <summary>Tiêu đề cột lấy thẳng từ handler — test không chép lại danh sách.</summary>
    private static class AdminExportsHeader
    {
        public static string[] Order => server.Modules.Sales.Features.Admin.AdminExportHandler.OrderHeader;
    }

    /// <summary>Đọc trang tính duy nhất thành mảng chuỗi theo đúng vị trí cột (ô trống ⇒ "").</summary>
    private static string[][] Sheet(SpreadsheetDocument doc)
    {
        var rows = new List<string[]>();
        foreach (Row row in doc.WorkbookPart!.WorksheetParts.Single().Worksheet.Descendants<Row>())
        {
            var cells = new List<string>();
            foreach (Cell c in row.Elements<Cell>())
            {
                int col = 0;
                foreach (char ch in new string(c.CellReference!.Value!.TakeWhile(char.IsLetter).ToArray()))
                {
                    col = (col * 26) + (ch - 'A' + 1);
                }

                while (cells.Count < col - 1)
                {
                    cells.Add("");
                }

                cells.Add(c.DataType?.Value == CellValues.InlineString ? c.InlineString!.Text!.Text : c.CellValue?.Text ?? "");
            }

            rows.Add([.. cells]);
        }

        return [.. rows];
    }

    private async Task<string> CsvTextAsync(string url, Account who, WebApplicationFactory<Program>? app = null)
    {
        HttpResponseMessage res = await SendAsync(HttpMethod.Get, url, who, client: (app ?? factory).CreateClient());
        byte[] bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"{url}: {(int)res.StatusCode} {Encoding.UTF8.GetString(bytes)}");
        return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
    }

    private async Task<Guid> VariantAsync(long price, DeliveryType delivery)
    {
        await using AppDbContext db = TestDatabase.CreateContext();
        var cat = new Category(TestDatabase.Unique("p25-cat"), "Xuất CSV");
        var prod = new Product(cat.Id, TestDatabase.Unique("p25-prod"), "Phần mềm PR25 " + TestDatabase.Word(), LicenseType.Subscription);
        string sku = delivery == DeliveryType.Manual ? ManualSku + "-" + Guid.NewGuid().ToString("N")[..8] : TestDatabase.Unique("P25");
        var v = new ProductVariant(prod.Id, sku, "12 tháng", price, delivery);
        db.AddRange(cat, prod, v);
        await db.SaveChangesAsync();
        return v.Id;
    }

    private async Task<(Guid Variant, string Key)> KeyedVariantAsync(long price)
    {
        Guid id = await VariantAsync(price, DeliveryType.LicenseKey);
        string sku = await ScalarAsync<string>($"SELECT sku FROM catalog.product_variants WHERE id = '{id}'");
        string key = $"P25K-{Guid.NewGuid():N}".ToUpperInvariant();
        await using AsyncServiceScope s = factory.Services.CreateAsyncScope();
        await s.ServiceProvider.GetRequiredService<KeyImporter>().RunAsync(sku, [key], "t", null, false, default);
        return (id, key);
    }

    private async Task<JsonElement> OrderAsync(Account who, (Guid Variant, int Qty)[] items, object? vat = null)
    {
        HttpResponseMessage res = await SendAsync(HttpMethod.Post, "/api/orders", who,
            new { items = items.Select(i => new { variantId = i.Variant, quantity = i.Qty }), vatInfo = vat },
            extra: r => r.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString()));
        string text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task PayAsync(string content, long amount)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = Random.Shared.NextInt64(1, long.MaxValue).ToString(), gateway = "Vietcombank", transactionDate = "2026-12-02 12:00:00",
            accountNumber = "0011001234567", code = (string?)null, content, transferType = "in", transferAmount = amount,
            referenceCode = "FT" + Random.Shared.Next(100000, 999999), description = "",
        });
        string ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/payments/webhooks/sepay") { Content = new ByteArrayContent(body) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.Add(SepaySignature.SignatureHeader, SepaySignature.Sign(ApiFactory.TestSepaySecret, ts, body));
        req.Headers.Add(SepaySignature.TimestampHeader, ts);
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().SendAsync(req)).StatusCode);
    }

    private async Task<Account> AccountAsync(string role = "customer", string? name = null)
    {
        string email = $"{TestDatabase.Unique("p25" + role)}@dxtechs.test";
        HttpClient c = factory.CreateClient();
        HttpResponseMessage reg = await c.PostAsJsonAsync("/api/auth/register", new { email, password = Password, fullName = name ?? "PR25 " + role });
        Assert.True(reg.IsSuccessStatusCode, await reg.Content.ReadAsStringAsync());
        if (role != "customer")
        {
            await SqlAsync($"UPDATE identity.users SET role = '{role}' WHERE email = '{email}'");
        }

        HttpResponseMessage login = await c.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return new Account(await ScalarAsync<Guid>($"SELECT id FROM identity.users WHERE email = '{email}'"), email,
            doc.RootElement.GetProperty("accessToken").GetString()!);
    }

    private Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string url, Account? who, object? body = null, Action<HttpRequestMessage>? extra = null, HttpClient? client = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            req.Content = JsonContent.Create(body);
        }

        if (who is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", who.Token);
        }

        extra?.Invoke(req);
        return (client ?? factory.CreateClient()).SendAsync(req);
    }

    private async Task<JsonElement> JsonAsync(HttpMethod method, string url, Account who)
    {
        HttpResponseMessage res = await SendAsync(method, url, who);
        string text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"{url}: {(int)res.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task AssertProblemAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        string text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == status, $"mong đợi {(int)status} {code}, nhận {(int)res.StatusCode} {text}");
        using JsonDocument doc = JsonDocument.Parse(text);
        Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
    }

    private static Task<long> AuditCountAsync(Guid actor)
        => ScalarAsync<long>($"SELECT count(*) FROM audit.admin_actions WHERE actor_id = '{actor}' AND action LIKE 'export.%'");

    private static async Task SqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ApiFactory.ConnectionString);
        await conn.OpenAsync();
        await new NpgsqlCommand(sql, conn).ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(ApiFactory.ConnectionString);
        await conn.OpenAsync();
        return (T)(await new NpgsqlCommand(sql, conn).ExecuteScalarAsync())!;
    }
}
