using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using server.IntegrationTests.Infrastructure;
using server.Infrastructure.Persistence;
using server.Modules.Catalog.Domain;
using server.Modules.Identity.Contracts;
using server.Modules.Inventory.Domain;
using server.Modules.Inventory.Features.Import;
using server.Modules.Payments.Contracts;
using server.Modules.Payments.Features.Sepay;
using server.Modules.Sales.Features.Admin;
using server.Modules.Sales.Features.Orders;

namespace server.IntegrationTests.Phase4;

/// <summary>
/// Trang quản trị bán hàng (Phase 4) trên PostgreSQL thật, qua HTTP như web gọi: phân quyền, tổng quan doanh thu,
/// đơn hàng (huỷ / hoàn tiền / giao tay), khoản tiền lệch, kho key và nhập key từ web, khách hàng.
/// Mỗi test tạo gói, key, tài khoản riêng ⇒ chạy song song với lớp khác, chạy lại được.
/// </summary>
public class AdminSalesApiTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Password = "Ngựa vằn chạy 42 vòng";

    public Task InitializeAsync() => TestDatabase.EnsureMigratedAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------- Hỗ trợ ----------

    private sealed record Account(Guid Id, string Email, string Token);

    private async Task<Account> AccountAsync(string role = "customer", string name = "Khách Quản Trị")
    {
        string email = $"{TestDatabase.Unique(role == "admin" ? "p4admin" : "p4buyer")}@dxtechs.test";
        HttpClient c = factory.CreateClient();
        (await c.PostAsJsonAsync("/api/auth/register", new { email, password = Password, fullName = name })).EnsureSuccessStatusCode();
        if (role != "customer")
        {
            await SqlAsync($"UPDATE identity.users SET role = '{role}' WHERE email = '{email}'");
        }

        HttpResponseMessage login = await c.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        using JsonDocument doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        Guid id = await ScalarAsync<Guid>($"SELECT id FROM identity.users WHERE email = '{email}'");
        return new Account(id, email, doc.RootElement.GetProperty("accessToken").GetString()!);
    }

    private async Task<ProductVariant> VariantAsync(int keys, DeliveryType delivery = DeliveryType.LicenseKey, long price = 1_000_000, string? productName = null)
    {
        ProductVariant v;
        await using (AppDbContext db = TestDatabase.CreateContext())
        {
            var cat = new Category(TestDatabase.Unique("p4-cat"), "Quản trị");
            var prod = new Product(cat.Id, TestDatabase.Unique("p4-prod"), productName ?? TestDatabase.Unique("Phần mềm P4"), LicenseType.Subscription);
            v = new ProductVariant(prod.Id, TestDatabase.Unique("P4"), "12 tháng", price, delivery);
            db.AddRange(cat, prod, v);
            await db.SaveChangesAsync();
        }

        if (keys > 0)
        {
            await using AsyncServiceScope s = factory.Services.CreateAsyncScope();
            await s.ServiceProvider.GetRequiredService<KeyImporter>()
                .RunAsync(v.Sku, Enumerable.Range(0, keys).Select(_ => $"P4K-{Guid.NewGuid():N}"), "t", null, false, default);
        }

        return v;
    }

    private async Task<OrderView> OrderAsync(Account who, params (Guid Variant, int Qty)[] items)
    {
        HttpResponseMessage res = await SendAsync(HttpMethod.Post, "/api/orders", who.Token,
            new { items = items.Select(i => new { variantId = i.Variant, quantity = i.Qty }) },
            r => r.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<OrderView>(Json))!;
    }

    private async Task PayAsync(string content, long amount)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = Random.Shared.NextInt64(1, long.MaxValue).ToString(), gateway = "Vietcombank", transactionDate = "2026-11-30 12:00:00",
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

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? token, object? body = null, Action<HttpRequestMessage>? extra = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            req.Content = JsonContent.Create(body);
        }

        if (token is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        extra?.Invoke(req);
        return factory.CreateClient().SendAsync(req);
    }

    private async Task<JsonDocument> JsonAsync(HttpMethod method, string url, string token, object? body = null, HttpStatusCode expect = HttpStatusCode.OK)
    {
        HttpResponseMessage res = await SendAsync(method, url, token, body);
        string text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == expect, $"{method} {url}: {(int)res.StatusCode} {text}");
        return JsonDocument.Parse(text.Length == 0 ? "{}" : text);
    }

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

    /// <summary>Các dòng nhật ký quản trị (PR-33) của một đối tượng, mới nhất trước: (action, actor, reason, before, after).</summary>
    private static async Task<List<(string Action, Guid? Actor, string? Reason, string? Before, string? After)>> AuditAsync(string entityType, string entityId)
    {
        await using var conn = new NpgsqlConnection(ApiFactory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT action, actor_id, reason, before::text, after::text FROM audit.admin_actions WHERE entity_type = @t AND entity_id = @i ORDER BY id DESC", conn);
        cmd.Parameters.AddWithValue("t", entityType);
        cmd.Parameters.AddWithValue("i", entityId);
        var rows = new List<(string, Guid?, string?, string?, string?)>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        }

        return rows;
    }

    private static string Status(JsonDocument d) => d.RootElement.GetProperty("status").GetString()!;

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // ---------- Phân quyền ----------

    [Fact]
    public async Task Admin_endpoints_reject_anonymous_customers_and_editors()
    {
        Account customer = await AccountAsync();
        Account editor = await AccountAsync("editor");
        (HttpMethod Method, string Url, object? Body)[] endpoints =
        [
            (HttpMethod.Get, "/api/admin/sales/overview", null),
            (HttpMethod.Get, "/api/admin/orders", null),
            (HttpMethod.Get, "/api/admin/orders/DXAAAAAAAA", null),
            (HttpMethod.Post, "/api/admin/orders/DXAAAAAAAA/refund", new { reason = "thử", revokeKeys = false }),
            (HttpMethod.Get, "/api/admin/customers", null),
            (HttpMethod.Get, "/api/admin/inventory", null),
            (HttpMethod.Post, "/api/admin/inventory/import", new { sku = "X", keys = "ABCDE-12345" }),
            (HttpMethod.Post, $"/api/admin/payments/{Guid.NewGuid()}/resolve", new { note = "đã hoàn" }),
        ];

        foreach ((HttpMethod method, string url, object? body) in endpoints)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(method, url, null, body)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(method, url, customer.Token, body)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(method, url, editor.Token, body)).StatusCode);
        }
    }

    // ---------- Tổng quan ----------

    /// <summary>
    /// Dữ liệu tạo qua API rồi dời cả khối về một tuần ngẫu nhiên trong quá khứ (2000–2019) để không lẫn đơn của lớp
    /// test khác chạy song song; handler chạy với đồng hồ cố định ở tuần đó.
    /// </summary>
    [Fact]
    public async Task Overview_sums_paid_revenue_per_vietnam_day_and_leaves_refunds_out()
    {
        Account admin = await AccountAsync("admin");
        Account a = await AccountAsync();
        Account b = await AccountAsync();
        ProductVariant keyed = await VariantAsync(keys: 5, price: 1_000_000, productName: TestDatabase.Unique("Office P4"));
        ProductVariant manual = await VariantAsync(keys: 0, delivery: DeliveryType.Manual, price: 500_000, productName: TestDatabase.Unique("Cài đặt P4"));

        OrderView o1 = await OrderAsync(a, (keyed.Id, 2));
        await PayAsync(o1.Code, 2_000_000);
        OrderView o2 = await OrderAsync(a, (keyed.Id, 1));
        await PayAsync(o2.Code, 1_000_000);
        (await JsonAsync(HttpMethod.Post, $"/api/admin/orders/{o2.Code}/refund", admin.Token, new { reason = "Khách đổi ý", revokeKeys = true })).Dispose();
        OrderView o3 = await OrderAsync(a, (keyed.Id, 1)); // để chờ
        OrderView o4 = await OrderAsync(b, (manual.Id, 1));
        await PayAsync(o4.Code, 500_000);

        // 12:00 giờ VN của một ngày ngẫu nhiên; o1 lùi thêm 1 ngày để kiểm tra chia theo ngày.
        DateTimeOffset target = new DateTimeOffset(2000, 1, 3, 5, 0, 0, TimeSpan.Zero).AddDays(Random.Shared.Next(0, 7000));
        string codes = string.Join(", ", new[] { o1, o2, o3, o4 }.Select(o => $"'{o.Code}'"));
        string shift = $"(now() - '{target:O}'::timestamptz)";
        await SqlAsync($"""
            UPDATE sales.orders SET created_at = created_at - {shift}, expires_at = expires_at - {shift},
                   paid_at = paid_at - {shift}, fulfilled_at = fulfilled_at - {shift}, refunded_at = refunded_at - {shift}
             WHERE code IN ({codes});
            UPDATE sales.orders SET created_at = created_at - interval '1 day', expires_at = expires_at - interval '1 day',
                   paid_at = paid_at - interval '1 day', fulfilled_at = fulfilled_at - interval '1 day'
             WHERE code = '{o1.Code}';
            UPDATE identity.users SET created_at = created_at - {shift} WHERE id = '{b.Id}';
            """);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        IServiceProvider sp = scope.ServiceProvider;
        var handler = new SalesOverviewHandler(sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IUserDirectory>(),
            sp.GetRequiredService<IPaymentLedger>(), sp.GetRequiredService<server.Modules.Catalog.Contracts.IVariantDirectory>(),
            new FixedTime(target.AddMinutes(30)));
        SalesOverview r = await handler.HandleAsync(7, default);

        DateOnly day = DateOnly.FromDateTime(target.ToOffset(TimeSpan.FromHours(7)).DateTime);
        Assert.Equal(day, r.To);
        Assert.Equal(day.AddDays(-6), r.From);
        Assert.Equal(new SalesKpis(2_500_000, 2, 1_250_000, 2, 1_000_000, 1), r.Current);
        Assert.Equal(new SalesKpis(0, 0, 0, 0, 0, 0), r.Previous);
        Assert.Equal(7, r.Daily.Count);
        Assert.Equal(new DailySales(day, 500_000, 1), r.Daily[^1]);
        Assert.Equal(new DailySales(day.AddDays(-1), 2_000_000, 1), r.Daily[^2]);
        Assert.All(r.Daily.Take(5), d => Assert.Equal(0, d.RevenueVnd));
        Assert.Equal(1, r.Statuses.Single(s => s.Status == "fulfilled").Count);
        Assert.Equal(1, r.Statuses.Single(s => s.Status == "refunded").Count);
        Assert.Equal(1, r.Statuses.Single(s => s.Status == "pending_payment").Count);
        Assert.Equal(1, r.Statuses.Single(s => s.Status == "paid").Count);
        Assert.Equal(0, r.Statuses.Single(s => s.Status == "cancelled").Count);
        Assert.Equal(2, r.TopProducts.Count);
        Assert.Equal((o1.Lines[0].ProductName, 2, 2_000_000L), (r.TopProducts[0].ProductName, r.TopProducts[0].Quantity, r.TopProducts[0].RevenueVnd));
        Assert.NotNull(r.TopProducts[0].ProductId);
        Assert.Equal(500_000, r.TopProducts[1].RevenueVnd);
        Assert.Equal(1, r.NewCustomers);
        Assert.True(r.PaidAwaitingDelivery >= 1); // đếm "lúc này", toàn hệ thống
    }

    [Fact]
    public async Task Overview_endpoint_returns_a_continuous_daily_series()
    {
        Account admin = await AccountAsync("admin");
        using JsonDocument d = await JsonAsync(HttpMethod.Get, "/api/admin/sales/overview?days=30", admin.Token);
        Assert.Equal(30, d.RootElement.GetProperty("days").GetInt32());
        Assert.Equal(30, d.RootElement.GetProperty("daily").GetArrayLength());
        Assert.Equal(5, d.RootElement.GetProperty("statuses").GetArrayLength());

        using JsonDocument clamped = await JsonAsync(HttpMethod.Get, "/api/admin/sales/overview?days=9999", admin.Token);
        Assert.Equal(SalesOverviewHandler.MaxDays, clamped.RootElement.GetProperty("daily").GetArrayLength());
    }

    // ---------- Đơn hàng ----------

    [Fact]
    public async Task Order_list_filters_by_status_and_finds_by_code_or_email()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync(name: "Trần Thị Tìm Được");
        ProductVariant v = await VariantAsync(keys: 2);
        OrderView pending = await OrderAsync(buyer, (v.Id, 1));
        OrderView paid = await OrderAsync(buyer, (v.Id, 1));
        await PayAsync(paid.Code, 1_000_000);

        string local = buyer.Email.Split('@')[0];
        using JsonDocument byEmail = await JsonAsync(HttpMethod.Get, $"/api/admin/orders?q={local}", admin.Token);
        Assert.Equal(2, byEmail.RootElement.GetProperty("total").GetInt32());
        Assert.Equal([paid.Code, pending.Code], byEmail.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()));

        using JsonDocument filtered = await JsonAsync(HttpMethod.Get, $"/api/admin/orders?q={local}&status=pending_payment", admin.Token);
        JsonElement only = Assert.Single(filtered.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(pending.Code, only.GetProperty("code").GetString());
        Assert.Equal("Trần Thị Tìm Được", only.GetProperty("customerName").GetString());

        using JsonDocument byCode = await JsonAsync(HttpMethod.Get, $"/api/admin/orders?q={paid.Code.ToLowerInvariant()}", admin.Token);
        Assert.Equal(paid.Code, Assert.Single(byCode.RootElement.GetProperty("items").EnumerateArray()).GetProperty("code").GetString());

        // "%" là ký tự thường, không phải "khớp tất cả".
        using JsonDocument wildcard = await JsonAsync(HttpMethod.Get, "/api/admin/orders?q=%25%25%25", admin.Token);
        Assert.Equal(0, wildcard.RootElement.GetProperty("total").GetInt32());

        (await JsonAsync(HttpMethod.Get, "/api/admin/orders?status=dang_giao", admin.Token, expect: HttpStatusCode.BadRequest)).Dispose();
        (await JsonAsync(HttpMethod.Get, "/api/admin/orders/DX00000000", admin.Token, expect: HttpStatusCode.NotFound)).Dispose();
    }

    [Fact]
    public async Task Order_detail_shows_key_hints_and_payments_but_never_the_keys()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        ProductVariant v = await VariantAsync(keys: 2);
        OrderView order = await OrderAsync(buyer, (v.Id, 2));
        await PayAsync($"MBVCB {order.Code}", 2_000_000);
        OrderView mine = (await (await SendAsync(HttpMethod.Get, $"/api/orders/{order.Code}", buyer.Token)).Content.ReadFromJsonAsync<OrderView>(Json))!;
        string[] keys = mine.Lines[0].Keys.ToArray();

        HttpResponseMessage res = await SendAsync(HttpMethod.Get, $"/api/admin/orders/{order.Code}", admin.Token);
        string raw = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.All(keys, k => Assert.DoesNotContain(k, raw));

        using JsonDocument d = JsonDocument.Parse(raw);
        JsonElement root = d.RootElement;
        Assert.Equal("fulfilled", Status(d));
        Assert.Equal(buyer.Id, root.GetProperty("customerId").GetGuid());
        JsonElement[] hints = root.GetProperty("lines")[0].GetProperty("keys").EnumerateArray().ToArray();
        Assert.Equal(2, hints.Length);
        Assert.All(hints, h => Assert.Equal("delivered", h.GetProperty("status").GetString()));
        Assert.All(hints, h => Assert.InRange(h.GetProperty("hint").GetString()!.Length, 1, 8));
        JsonElement payment = Assert.Single(root.GetProperty("payments").EnumerateArray());
        Assert.Equal("matched", payment.GetProperty("matchStatus").GetString());
        Assert.Equal(2_000_000, payment.GetProperty("amountVnd").GetInt64());
        Assert.Equal(["pending_payment", "paid", "fulfilled"], root.GetProperty("timeline").EnumerateArray().Select(t => t.GetProperty("toStatus").GetString()));
        JsonElement actions = root.GetProperty("actions");
        Assert.False(actions.GetProperty("canCancel").GetBoolean());
        Assert.True(actions.GetProperty("canRefund").GetBoolean());
        Assert.False(actions.GetProperty("canFulfill").GetBoolean());
    }

    [Fact]
    public async Task Admin_cancel_releases_the_reserved_keys_and_records_who_did_it()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        ProductVariant v = await VariantAsync(keys: 3);
        OrderView order = await OrderAsync(buyer, (v.Id, 2));
        Assert.Equal(1, await ScalarAsync<long>($"SELECT count(*) FROM inventory.license_keys WHERE variant_id = '{v.Id}' AND status = 'available'"));

        using JsonDocument d = await JsonAsync(HttpMethod.Post, $"/api/admin/orders/{order.Code}/cancel", admin.Token, new { reason = "Khách gọi điện nhờ huỷ" });

        Assert.Equal("cancelled", Status(d));
        Assert.Equal("admin", d.RootElement.GetProperty("cancelReason").GetString());
        JsonElement last = d.RootElement.GetProperty("timeline").EnumerateArray().Last();
        Assert.Equal("admin", last.GetProperty("actorType").GetString());
        Assert.Equal(admin.Id, last.GetProperty("actorUserId").GetGuid());
        Assert.Equal("Khách gọi điện nhờ huỷ", last.GetProperty("reason").GetString());
        Assert.Equal(3, await ScalarAsync<long>($"SELECT count(*) FROM inventory.license_keys WHERE variant_id = '{v.Id}' AND status = 'available'"));

        (await JsonAsync(HttpMethod.Post, $"/api/admin/orders/{order.Code}/cancel", admin.Token, new { }, HttpStatusCode.Conflict)).Dispose();
        (await JsonAsync(HttpMethod.Post, $"/api/admin/orders/{order.Code}/refund", admin.Token, new { reason = "Không được", revokeKeys = false }, HttpStatusCode.Conflict)).Dispose();

        // PR-33: một dòng nhật ký chung — chỉ cho lần thành công; hai lần bị 409 không để lại gì.
        var audit = await AuditAsync("order", order.Code);
        (string action, Guid? actor, string? reason, string? before, string? after) = Assert.Single(audit);
        Assert.Equal("order.cancel", action);
        Assert.Equal(admin.Id, actor);
        Assert.Equal("Khách gọi điện nhờ huỷ", reason);
        Assert.Contains("pending_payment", before);
        Assert.Contains("cancelled", after);
    }

    [Fact]
    public async Task Refund_with_revoke_takes_the_keys_back_from_the_customer()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        ProductVariant v = await VariantAsync(keys: 1);
        OrderView order = await OrderAsync(buyer, (v.Id, 1));
        await PayAsync(order.Code, 1_000_000);

        (await JsonAsync(HttpMethod.Post, $"/api/admin/orders/{order.Code}/refund", admin.Token, new { revokeKeys = true }, HttpStatusCode.BadRequest)).Dispose();
        using JsonDocument d = await JsonAsync(HttpMethod.Post, $"/api/admin/orders/{order.Code}/refund", admin.Token,
            new { reason = "Key lỗi kích hoạt, đã hoàn 1.000.000đ", revokeKeys = true });

        Assert.Equal("refunded", Status(d));
        Assert.True(d.RootElement.TryGetProperty("refundedAt", out JsonElement at) && at.ValueKind == JsonValueKind.String);
        Assert.Equal("revoked", d.RootElement.GetProperty("lines")[0].GetProperty("keys")[0].GetProperty("status").GetString());
        Assert.False(d.RootElement.GetProperty("actions").GetProperty("canRefund").GetBoolean());
        string? revokedReason = await ScalarAsync<string>($"SELECT revoked_reason FROM inventory.license_keys WHERE variant_id = '{v.Id}'");
        Assert.StartsWith($"refund {order.Code}:", revokedReason);

        OrderView mine = (await (await SendAsync(HttpMethod.Get, $"/api/orders/{order.Code}", buyer.Token)).Content.ReadFromJsonAsync<OrderView>(Json))!;
        Assert.Equal("refunded", mine.Status);
        Assert.Empty(mine.Lines[0].Keys);

        (await JsonAsync(HttpMethod.Post, $"/api/admin/orders/{order.Code}/refund", admin.Token, new { reason = "Lần hai", revokeKeys = true }, HttpStatusCode.Conflict)).Dispose();

        // PR-33: đúng một dòng (lần thiếu lý do và lần hai bị 409 không ghi), có lý do, số tiền và cờ thu hồi key.
        var audit = await AuditAsync("order", order.Code);
        (string action, Guid? actor, string? reason, string? before, string? after) = Assert.Single(audit);
        Assert.Equal("order.refund", action);
        Assert.Equal(admin.Id, actor);
        Assert.Equal("Key lỗi kích hoạt, đã hoàn 1.000.000đ", reason);
        Assert.Contains("fulfilled", before);
        Assert.Contains("\"revokeKeys\": true", after);
        Assert.Contains("1000000", after);
    }

    [Fact]
    public async Task Refund_without_revoke_keeps_the_keys_delivered()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        ProductVariant v = await VariantAsync(keys: 1);
        OrderView order = await OrderAsync(buyer, (v.Id, 1));
        await PayAsync(order.Code, 1_000_000);

        using JsonDocument d = await JsonAsync(HttpMethod.Post, $"/api/admin/orders/{order.Code}/refund", admin.Token,
            new { reason = "Giảm giá sau bán, hoàn tiền giữ key", revokeKeys = false });

        Assert.Equal("refunded", Status(d));
        Assert.Equal("delivered", await ScalarAsync<string>($"SELECT status FROM inventory.license_keys WHERE variant_id = '{v.Id}'"));
    }

    [Fact]
    public async Task Manual_delivery_order_is_fulfilled_by_the_admin()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        ProductVariant v = await VariantAsync(keys: 0, delivery: DeliveryType.Manual, price: 300_000);
        OrderView order = await OrderAsync(buyer, (v.Id, 1));
        await PayAsync(order.Code, 300_000);

        using JsonDocument before = await JsonAsync(HttpMethod.Get, $"/api/admin/orders/{order.Code}", admin.Token);
        Assert.Equal("paid", Status(before));
        Assert.True(before.RootElement.GetProperty("actions").GetProperty("canFulfill").GetBoolean());

        using JsonDocument after = await JsonAsync(HttpMethod.Post, $"/api/admin/orders/{order.Code}/fulfill", admin.Token, new { note = "Đã cài từ xa qua UltraViewer" });
        Assert.Equal("fulfilled", Status(after));
        Assert.True(after.RootElement.GetProperty("lines")[0].TryGetProperty("fulfilledAt", out JsonElement f) && f.ValueKind == JsonValueKind.String);
        Assert.Equal("Đã cài từ xa qua UltraViewer", after.RootElement.GetProperty("timeline").EnumerateArray().Last().GetProperty("reason").GetString());

        (await JsonAsync(HttpMethod.Post, $"/api/admin/orders/{order.Code}/fulfill", admin.Token, new { }, HttpStatusCode.Conflict)).Dispose();

        (string action, Guid? actor, string? reason, _, _) = Assert.Single(await AuditAsync("order", order.Code));
        Assert.Equal("order.fulfill", action);
        Assert.Equal(admin.Id, actor);
        Assert.Equal("Đã cài từ xa qua UltraViewer", reason);
    }

    // ---------- Khoản tiền lệch ----------

    [Fact]
    public async Task Unmatched_payment_is_resolved_once_with_a_note()
    {
        Account admin = await AccountAsync("admin");
        string marker = TestDatabase.Word();
        await PayAsync($"chuyen tien {marker} khong ma", 777_000);
        Guid id = await ScalarAsync<Guid>($"SELECT id FROM payments.payments WHERE transfer_content LIKE '%{marker}%'");

        using (JsonDocument q = await JsonAsync(HttpMethod.Get, "/api/admin/payments/unresolved", admin.Token))
        {
            Assert.Contains(q.RootElement.EnumerateArray(), p => p.GetProperty("id").GetGuid() == id);
        }

        (await JsonAsync(HttpMethod.Post, $"/api/admin/payments/{id}/resolve", admin.Token, new { note = "ok" }, HttpStatusCode.BadRequest)).Dispose();
        (await JsonAsync(HttpMethod.Post, $"/api/admin/payments/{id}/resolve", admin.Token,
            new { note = "Đã gọi khách, hoàn 777.000đ qua VCB" }, HttpStatusCode.NoContent)).Dispose();

        using (JsonDocument q = await JsonAsync(HttpMethod.Get, "/api/admin/payments/unresolved", admin.Token))
        {
            Assert.DoesNotContain(q.RootElement.EnumerateArray(), p => p.GetProperty("id").GetGuid() == id);
        }

        Assert.Equal(admin.Id, await ScalarAsync<Guid>($"SELECT resolved_by FROM payments.payments WHERE id = '{id}'"));
        (await JsonAsync(HttpMethod.Post, $"/api/admin/payments/{id}/resolve", admin.Token, new { note = "Lần hai ghi đè" }, HttpStatusCode.Conflict)).Dispose();
        Assert.Equal("Đã gọi khách, hoàn 777.000đ qua VCB", await ScalarAsync<string>($"SELECT resolution_note FROM payments.payments WHERE id = '{id}'"));

        // PR-33: đúng một dòng — lần thiếu ghi chú (400) và lần hai (409) không ghi.
        (string action, Guid? actor, string? reason, string? before, string? after) = Assert.Single(await AuditAsync("payment", id.ToString()));
        Assert.Equal("payment.resolve", action);
        Assert.Equal(admin.Id, actor);
        Assert.Equal("Đã gọi khách, hoàn 777.000đ qua VCB", reason);
        Assert.Contains("\"resolved\": false", before);
        Assert.Contains("777000", after);
        (await JsonAsync(HttpMethod.Post, $"/api/admin/payments/{Guid.NewGuid()}/resolve", admin.Token, new { note = "Không có" }, HttpStatusCode.NotFound)).Dispose();
    }

    // ---------- Kho key ----------

    [Fact]
    public async Task Web_import_counts_duplicates_and_records_the_admin_without_echoing_keys()
    {
        Account admin = await AccountAsync("admin");
        ProductVariant v = await VariantAsync(keys: 0);
        string k1 = $"WEB-{Guid.NewGuid():N}", k2 = $"WEB-{Guid.NewGuid():N}";
        string text = $"# lô thử\r\n{k1}\r\n\r\n{k2}\r\n{k1}\r\nab\r\n";

        HttpResponseMessage dry = await SendAsync(HttpMethod.Post, "/api/admin/inventory/import", admin.Token, new { sku = v.Sku, keys = text, dryRun = true });
        string dryRaw = await dry.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, dry.StatusCode);
        Assert.DoesNotContain(k1, dryRaw);
        using (JsonDocument d = JsonDocument.Parse(dryRaw))
        {
            Assert.True(d.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.Equal(2, d.RootElement.GetProperty("inserted").GetInt32());
            Assert.Equal(1, d.RootElement.GetProperty("duplicates").GetInt32());
            Assert.Equal([6], d.RootElement.GetProperty("invalidLines").EnumerateArray().Select(x => x.GetInt32()));
        }

        Assert.Equal(0, await ScalarAsync<long>($"SELECT count(*) FROM inventory.license_keys WHERE variant_id = '{v.Id}'"));

        using (JsonDocument d = await JsonAsync(HttpMethod.Post, "/api/admin/inventory/import", admin.Token, new { sku = v.Sku, keys = text, note = "HĐ 0001234" }))
        {
            Assert.Equal(2, d.RootElement.GetProperty("inserted").GetInt32());
            Guid batch = d.RootElement.GetProperty("batchId").GetGuid();
            Assert.Equal("admin", await ScalarAsync<string>($"SELECT source FROM inventory.import_batches WHERE id = '{batch}'"));
            Assert.Equal(admin.Id, await ScalarAsync<Guid>($"SELECT imported_by FROM inventory.import_batches WHERE id = '{batch}'"));
            Assert.Equal("web", await ScalarAsync<string>($"SELECT file_name FROM inventory.import_batches WHERE id = '{batch}'"));

            // PR-33: "Kiểm tra" (dry-run) không ghi gì; lần nhập thật ghi đúng một dòng, có SKU + số đếm, KHÔNG có nội dung key.
            (string action, Guid? actor, string? reason, _, string? after) = Assert.Single(await AuditAsync("inventory", batch.ToString()));
            Assert.Equal("inventory.import", action);
            Assert.Equal(admin.Id, actor);
            Assert.Equal("HĐ 0001234", reason);
            Assert.Contains(v.Sku, after);
            Assert.Contains("\"inserted\": 2", after);
            Assert.DoesNotContain(k1, after);
            Assert.DoesNotContain(k2, after);
            Assert.Equal(1, await ScalarAsync<long>(
                $"SELECT count(*) FROM audit.admin_actions WHERE action = 'inventory.import' AND after->>'sku' = '{v.Sku}'"));
        }

        using (JsonDocument again = await JsonAsync(HttpMethod.Post, "/api/admin/inventory/import", admin.Token, new { sku = v.Sku, keys = $"{k2}\n" }))
        {
            Assert.Equal(0, again.RootElement.GetProperty("inserted").GetInt32());
            Assert.Equal(1, again.RootElement.GetProperty("duplicates").GetInt32());
        }

        using (JsonDocument stock = await JsonAsync(HttpMethod.Get, "/api/admin/inventory", admin.Token))
        {
            JsonElement row = stock.RootElement.EnumerateArray().Single(s => s.GetProperty("variantId").GetGuid() == v.Id);
            Assert.Equal(2, row.GetProperty("available").GetInt32());
            Assert.Equal(0, row.GetProperty("reserved").GetInt32());
            Assert.Equal(JsonValueKind.String, row.GetProperty("lastImportAt").ValueKind);
        }

        using (JsonDocument batches = await JsonAsync(HttpMethod.Get, "/api/admin/inventory/batches?take=100", admin.Token))
        {
            JsonElement mine = batches.RootElement.EnumerateArray().First(b => b.GetProperty("sku").GetString() == v.Sku);
            Assert.Equal("admin", mine.GetProperty("source").GetString());
            Assert.Equal(1, mine.GetProperty("duplicateRows").GetInt32()); // lần nhập cuối: 1 key trùng
        }
    }

    [Fact]
    public async Task Web_import_rejects_bad_input_with_problem_details()
    {
        Account admin = await AccountAsync("admin");
        ProductVariant manual = await VariantAsync(keys: 0, delivery: DeliveryType.Manual);

        (await JsonAsync(HttpMethod.Post, "/api/admin/inventory/import", admin.Token, new { sku = manual.Sku, keys = "" }, HttpStatusCode.BadRequest)).Dispose();
        (await JsonAsync(HttpMethod.Post, "/api/admin/inventory/import", admin.Token, new { sku = "", keys = "ABCDE-1" }, HttpStatusCode.BadRequest)).Dispose();
        using JsonDocument wrongType = await JsonAsync(HttpMethod.Post, "/api/admin/inventory/import", admin.Token,
            new { sku = manual.Sku, keys = "ABCDE-12345" }, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("inventory.import_rejected", wrongType.RootElement.GetProperty("code").GetString());
        (await JsonAsync(HttpMethod.Post, "/api/admin/inventory/import", admin.Token,
            new { sku = "KHONG-CO-SKU-NAY", keys = "ABCDE-12345" }, HttpStatusCode.UnprocessableEntity)).Dispose();
    }

    [Fact]
    public async Task Stock_counts_follow_the_order_lifecycle()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        ProductVariant v = await VariantAsync(keys: 4);
        OrderView held = await OrderAsync(buyer, (v.Id, 1));
        OrderView sold = await OrderAsync(buyer, (v.Id, 2));
        await PayAsync(sold.Code, 2_000_000);
        Assert.NotNull(held);

        using JsonDocument stock = await JsonAsync(HttpMethod.Get, "/api/admin/inventory", admin.Token);
        JsonElement row = stock.RootElement.EnumerateArray().Single(s => s.GetProperty("variantId").GetGuid() == v.Id);
        Assert.Equal((1, 1, 2, 0), (row.GetProperty("available").GetInt32(), row.GetProperty("reserved").GetInt32(),
            row.GetProperty("delivered").GetInt32(), row.GetProperty("revoked").GetInt32()));
        Assert.Equal(v.Sku, row.GetProperty("sku").GetString());
    }

    // ---------- Khách hàng ----------

    [Fact]
    public async Task Customer_list_joins_paid_orders_and_spending()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync(name: "Lê Văn Chi Tiêu");
        ProductVariant v = await VariantAsync(keys: 3, price: 450_000);
        OrderView paid = await OrderAsync(buyer, (v.Id, 2));
        await PayAsync(paid.Code, 900_000);
        await OrderAsync(buyer, (v.Id, 1)); // đơn chờ: không tính vào chi tiêu
        string local = buyer.Email.Split('@')[0];

        using JsonDocument d = await JsonAsync(HttpMethod.Get, $"/api/admin/customers?q={local}", admin.Token);
        JsonElement c = Assert.Single(d.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("Lê Văn Chi Tiêu", c.GetProperty("fullName").GetString());
        Assert.Equal("customer", c.GetProperty("role").GetString());
        Assert.Equal("active", c.GetProperty("status").GetString());
        Assert.Equal(1, c.GetProperty("paidOrders").GetInt32());
        Assert.Equal(900_000, c.GetProperty("spentVnd").GetInt64());
        Assert.False(c.TryGetProperty("passwordHash", out _));

        using JsonDocument admins = await JsonAsync(HttpMethod.Get, $"/api/admin/customers?role=admin&q={admin.Email.Split('@')[0]}", admin.Token);
        Assert.Equal("admin", Assert.Single(admins.RootElement.GetProperty("items").EnumerateArray()).GetProperty("role").GetString());
        using JsonDocument none = await JsonAsync(HttpMethod.Get, $"/api/admin/customers?role=admin&q={local}", admin.Token);
        Assert.Equal(0, none.RootElement.GetProperty("total").GetInt32());
    }
}
