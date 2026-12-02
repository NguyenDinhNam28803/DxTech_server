using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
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
        Assert.Equal(["paid", "paid"], data.Where(r => r[0] == paidCode).Select(r => r[1])); // key đã giao, gói giao tay còn chờ
        string[] line = data.Single(r => r[0] == paidCode && r[15].StartsWith(ManualSku, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Công ty TNHH \"Bản Quyền\", Chi nhánh 1", line[9]); // dấu phẩy + ngoặc kép đọc lại đúng
        Assert.Equal("0312345678", line[10]);
        Assert.Equal(["100000", "2", "200000", "450000", "0", "450000"], line[16..22]);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", line[2]);
        Assert.Equal("pending_payment", data.Single(r => r[0] == pending.GetProperty("code").GetString())[1]);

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
        Assert.Equal([buyer.Email, "Khách " + tag, "customer", "active", $"Công ty {tag}", "0109999999"], r[..6]);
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

        // Hạn mức theo từng admin, không theo IP: admin khác (cùng máy) vẫn xuất được.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/api/admin/orders/export?q={none}", other)).StatusCode);

        // Lần xuất cũ hơn 1 giờ không còn tính.
        await SqlAsync($"UPDATE audit.admin_actions SET created_at = created_at - interval '61 minutes' WHERE actor_id = '{admin.Id}'");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/api/admin/orders/export?q={none}", admin)).StatusCode);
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

            HttpResponseMessage full = await SendAsync(HttpMethod.Get, "/api/admin/payments/unresolved", admin);
            Assert.Equal(full.Headers.GetValues("X-Total-Count").Single(), res.Headers.GetValues("X-Total-Count").Single());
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
