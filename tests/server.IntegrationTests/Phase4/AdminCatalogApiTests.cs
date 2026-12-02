using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using server.IntegrationTests.Infrastructure;
using server.Infrastructure.Persistence;
using server.Modules.Catalog.Domain;
using server.Modules.Inventory.Features.Import;
using server.Modules.Payments.Features.Sepay;

namespace server.IntegrationTests.Phase4;

/// <summary>
/// PR-24: quản lý sản phẩm, gói, giá qua HTTP như web gọi, trên PostgreSQL thật. Kèm S1 (top sản phẩm gom theo sản
/// phẩm hiện tại) và <c>expectedTotalVnd</c> khi tạo đơn. Mỗi test tạo danh mục/sản phẩm/tài khoản riêng.
/// </summary>
public class AdminCatalogApiTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private const string Password = "Ngựa vằn chạy 42 vòng";
    private const long CatalogRulesMaxPrice = 1_000_000_000;

    public Task InitializeAsync() => TestDatabase.EnsureMigratedAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------- Tạo + phân quyền ----------

    [Fact]
    public async Task Admin_creates_a_product_with_a_vietnamese_slug_and_its_first_variant_becomes_default()
    {
        Account admin = await AccountAsync("admin");
        Guid category = await CategoryAsync();
        string name = "Phần mềm Kế toán " + TestDatabase.Word();

        JsonElement product = await OkAsync(HttpMethod.Post, "/api/admin/catalog/products", admin, new
        {
            categoryId = category, name, licenseType = "subscription", platforms = new[] { "Windows", "macos" },
            features = new[] { "  Hoá đơn điện tử ", "" }, imageUrl = "/media/0123456789abcdef0123456789abcdef.webp",
        }, HttpStatusCode.Created);
        Assert.Equal("phan-mem-ke-toan-" + name.Split(' ')[^1], product.GetProperty("slug").GetString());
        Assert.Equal(["windows", "macos"], product.GetProperty("platforms").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(["Hoá đơn điện tử"], product.GetProperty("features").EnumerateArray().Select(p => p.GetString()));
        Guid id = product.GetProperty("id").GetGuid();

        JsonElement withVariants = await OkAsync(HttpMethod.Post, $"/api/admin/catalog/products/{id}/variants", admin,
            Variant("KT-" + TestDatabase.Word()[..8].ToUpperInvariant(), 990_000));
        JsonElement v = Assert.Single(withVariants.GetProperty("variants").EnumerateArray());
        Assert.True(v.GetProperty("isDefault").GetBoolean());

        // Khách thấy ngay (không có cache ở server).
        HttpResponseMessage pub = await SendAsync(HttpMethod.Get, $"/api/products/{product.GetProperty("slug").GetString()}", null);
        Assert.Equal(HttpStatusCode.OK, pub.StatusCode);

        string[] actions = await AuditActionsAsync(id.ToString(), v.GetProperty("id").GetGuid().ToString());
        Assert.Equal(["product.create", "variant.create"], actions.Order());
    }

    [Fact]
    public async Task Only_admins_can_touch_the_catalog_and_editors_cannot_change_prices()
    {
        Account admin = await AccountAsync("admin");
        (Guid productId, Guid variantId, _) = await ProductAsync(admin, 500_000);
        foreach (Account who in new[] { await AccountAsync("editor"), await AccountAsync() })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/admin/catalog/products", who)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Put, $"/api/admin/catalog/variants/{variantId}", who,
                Variant("X-123", 1_000, version: 1))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Delete, $"/api/admin/catalog/products/{productId}", who)).StatusCode);
        }
    }

    // ---------- Giá ----------

    [Fact]
    public async Task Changing_a_price_keeps_old_orders_and_writes_a_price_history_row()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        (Guid productId, Guid variantId, string sku) = await ProductAsync(admin, 199_000);
        JsonElement order = await OrderAsync(buyer, variantId);
        Assert.Equal(199_000, order.GetProperty("totalVnd").GetInt64());

        JsonElement detail = await OkAsync(HttpMethod.Put, $"/api/admin/catalog/variants/{variantId}", admin,
            Variant(sku, 249_000, compareAt: 299_000, version: await VersionAsync(admin, productId, variantId)));
        Assert.Equal(249_000, detail.GetProperty("variants")[0].GetProperty("priceVnd").GetInt64());

        // Đơn cũ giữ giá chụp lúc đặt; báo giá giỏ ra giá mới.
        JsonElement old = await OkAsync(HttpMethod.Get, $"/api/orders/{order.GetProperty("code").GetString()}", buyer);
        Assert.Equal(199_000, old.GetProperty("totalVnd").GetInt64());
        JsonElement quote = await OkAsync(HttpMethod.Post, "/api/cart/quote", null,
            new { items = new[] { new { variantId, quantity = 1 } } });
        Assert.Equal(249_000, quote.GetProperty("totalVnd").GetInt64());

        JsonElement history = await OkAsync(HttpMethod.Get,
            $"/api/admin/audit?entityType=variant&entityId={variantId}&action=variant.price_change", admin);
        JsonElement row = Assert.Single(history.GetProperty("items").EnumerateArray());
        Assert.Equal(199_000, row.GetProperty("before").GetProperty("priceVnd").GetInt64());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("before").GetProperty("compareAtPriceVnd").ValueKind);
        Assert.Equal(249_000, row.GetProperty("after").GetProperty("priceVnd").GetInt64());
        Assert.Equal(299_000, row.GetProperty("after").GetProperty("compareAtPriceVnd").GetInt64());
    }

    [Fact]
    public async Task A_price_change_over_50_percent_needs_explicit_confirmation()
    {
        Account admin = await AccountAsync("admin");
        (Guid productId, Guid variantId, string sku) = await ProductAsync(admin, 199_000);

        // Gõ thừa một số 0: 199.000 → 1.990.000.
        HttpResponseMessage typo = await SendAsync(HttpMethod.Put, $"/api/admin/catalog/variants/{variantId}", admin,
            Variant(sku, 1_990_000, version: await VersionAsync(admin, productId, variantId)));
        await AssertProblemAsync(typo, (HttpStatusCode)422, "catalog.price_change_large");
        Assert.Equal(199_000L, await ScalarAsync<long>($"SELECT price_vnd FROM catalog.product_variants WHERE id = '{variantId}'"));
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM audit.admin_actions WHERE entity_id = '{variantId}' AND action = 'variant.price_change'"));

        await OkAsync(HttpMethod.Put, $"/api/admin/catalog/variants/{variantId}", admin,
            Variant(sku, 1_990_000, version: await VersionAsync(admin, productId, variantId), confirm: true));
        // Giảm còn dưới một nửa cũng phải xác nhận.
        await AssertProblemAsync(await SendAsync(HttpMethod.Put, $"/api/admin/catalog/variants/{variantId}", admin,
            Variant(sku, 199_000, version: await VersionAsync(admin, productId, variantId))), (HttpStatusCode)422, "catalog.price_change_large");
    }

    [Fact]
    public async Task Ordering_with_a_stale_expected_total_returns_409_instead_of_charging_a_new_price()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        (Guid productId, Guid variantId, string sku) = await ProductAsync(admin, 199_000);
        await OkAsync(HttpMethod.Put, $"/api/admin/catalog/variants/{variantId}", admin,
            Variant(sku, 249_000, version: await VersionAsync(admin, productId, variantId)));

        HttpResponseMessage stale = await PostOrderAsync(buyer, variantId, expectedTotal: 199_000);
        await AssertProblemAsync(stale, HttpStatusCode.Conflict, "sales.price_changed");
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM sales.orders WHERE user_id = '{buyer.Id}'"));

        Assert.Equal(HttpStatusCode.Created, (await PostOrderAsync(buyer, variantId, expectedTotal: 249_000)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostOrderAsync(buyer, variantId, expectedTotal: null)).StatusCode); // web cũ
    }

    // ---------- Gói mặc định, ghi đè đồng thời ----------

    [Fact]
    public async Task Switching_the_default_variant_back_and_forth_never_breaks_the_one_default_rule()
    {
        Account admin = await AccountAsync("admin");
        (Guid productId, Guid a, _) = await ProductAsync(admin, 300_000);
        JsonElement detail = await OkAsync(HttpMethod.Post, $"/api/admin/catalog/products/{productId}/variants", admin,
            Variant("B-" + TestDatabase.Word()[..8].ToUpperInvariant(), 500_000));
        Guid b = detail.GetProperty("variants").EnumerateArray().Single(v => v.GetProperty("id").GetGuid() != a).GetProperty("id").GetGuid();

        foreach (Guid target in new[] { b, a, b })
        {
            JsonElement d = await OkAsync(HttpMethod.Post, $"/api/admin/catalog/variants/{target}/default", admin);
            Assert.Equal(target, d.GetProperty("variants").EnumerateArray().Single(v => v.GetProperty("isDefault").GetBoolean()).GetProperty("id").GetGuid());
        }

        await OkAsync(HttpMethod.Post, $"/api/admin/catalog/variants/{a}/deactivate", admin);
        await AssertProblemAsync(await SendAsync(HttpMethod.Post, $"/api/admin/catalog/variants/{a}/default", admin),
            (HttpStatusCode)422, "catalog.variant_inactive");
        Assert.Equal(3L, await ScalarAsync<long>($"SELECT count(*) FROM audit.admin_actions WHERE action = 'variant.set_default' AND entity_id IN ('{a}', '{b}')"));
    }

    [Fact]
    public async Task Two_admins_saving_the_same_variant_from_the_same_version_get_one_409()
    {
        Account admin = await AccountAsync("admin");
        (Guid productId, Guid variantId, string sku) = await ProductAsync(admin, 400_000);
        uint version = await VersionAsync(admin, productId, variantId);

        await OkAsync(HttpMethod.Put, $"/api/admin/catalog/variants/{variantId}", admin, Variant(sku, 410_000, version: version));
        await AssertProblemAsync(await SendAsync(HttpMethod.Put, $"/api/admin/catalog/variants/{variantId}", admin,
            Variant(sku, 420_000, version: version)), HttpStatusCode.Conflict, "catalog.variant_changed");
        Assert.Equal(410_000L, await ScalarAsync<long>($"SELECT price_vnd FROM catalog.product_variants WHERE id = '{variantId}'"));

        JsonElement product = await OkAsync(HttpMethod.Get, $"/api/admin/catalog/products/{productId}", admin);
        uint pv = product.GetProperty("version").GetUInt32();
        object edit(string n) => ProductBody(product, n, pv);
        await OkAsync(HttpMethod.Put, $"/api/admin/catalog/products/{productId}", admin, edit("Tên mới A"));
        await AssertProblemAsync(await SendAsync(HttpMethod.Put, $"/api/admin/catalog/products/{productId}", admin, edit("Tên mới B")),
            HttpStatusCode.Conflict, "catalog.product_changed");
    }

    // ---------- Kiểm tra dữ liệu ----------

    [Fact]
    public async Task Invalid_input_is_rejected_field_by_field_and_slug_cannot_change()
    {
        Account admin = await AccountAsync("admin");
        (Guid productId, Guid variantId, string sku) = await ProductAsync(admin, 300_000);
        string url = $"/api/admin/catalog/products/{productId}/variants";

        await AssertFieldAsync(await SendAsync(HttpMethod.Post, url, admin, Variant("OK-" + TestDatabase.Word()[..6].ToUpperInvariant(), 500)), "priceVnd");
        await AssertFieldAsync(await SendAsync(HttpMethod.Post, url, admin, Variant("OK-" + TestDatabase.Word()[..6].ToUpperInvariant(), 5_000, compareAt: 5_000)), "compareAtPriceVnd");
        await AssertFieldAsync(await SendAsync(HttpMethod.Post, url, admin, Variant("có dấu", 5_000)), "sku");
        await AssertProblemAsync(await SendAsync(HttpMethod.Post, url, admin, Variant(sku.ToLowerInvariant(), 5_000)), HttpStatusCode.Conflict, "catalog.sku_taken");

        JsonElement product = await OkAsync(HttpMethod.Get, $"/api/admin/catalog/products/{productId}", admin);
        uint version = product.GetProperty("version").GetUInt32();
        await AssertFieldAsync(await SendAsync(HttpMethod.Put, $"/api/admin/catalog/products/{productId}", admin,
            ProductBody(product, "Tên", version, slug: "slug-moi")), "slug");
        await AssertFieldAsync(await SendAsync(HttpMethod.Put, $"/api/admin/catalog/products/{productId}", admin,
            ProductBody(product, "Tên", version, imageUrl: "https://tracker.example/pixel.gif")), "imageUrl");
        await AssertFieldAsync(await SendAsync(HttpMethod.Put, $"/api/admin/catalog/products/{productId}", admin,
            ProductBody(product, "Tên", version, imageUrl: "/media/../../etc/passwd")), "imageUrl");
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM audit.admin_actions WHERE entity_id = '{productId}' AND action = 'product.update'"));
        _ = variantId;
    }

    // ---------- Tắt, xoá ----------

    [Fact]
    public async Task Deleting_is_blocked_by_stock_or_pending_orders_and_otherwise_hides_everything()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();

        // Còn key ⇒ không xoá được (key đã nhập sẽ không bao giờ được bán).
        (Guid keyed, Guid keyedVariant, string keyedSku) = await ProductAsync(admin, 300_000, delivery: "license_key");
        await using (AsyncServiceScope s = factory.Services.CreateAsyncScope())
        {
            await s.ServiceProvider.GetRequiredService<KeyImporter>().RunAsync(keyedSku, [$"K24-{Guid.NewGuid():N}"], "t", null, false, default);
        }

        await AssertProblemAsync(await SendAsync(HttpMethod.Delete, $"/api/admin/catalog/products/{keyed}", admin), (HttpStatusCode)422, "catalog.has_stock");
        await AssertProblemAsync(await SendAsync(HttpMethod.Put, $"/api/admin/catalog/variants/{keyedVariant}", admin,
            Variant(keyedSku, 300_000, delivery: "manual", version: await VersionAsync(admin, keyed, keyedVariant))), (HttpStatusCode)422, "catalog.delivery_has_stock");

        // Đơn chờ thanh toán ⇒ không xoá được.
        (Guid pending, Guid pendingVariant, _) = await ProductAsync(admin, 300_000);
        await OrderAsync(buyer, pendingVariant);
        await AssertProblemAsync(await SendAsync(HttpMethod.Delete, $"/api/admin/catalog/variants/{pendingVariant}", admin), (HttpStatusCode)422, "catalog.has_pending_orders");

        // Tắt ⇒ khách không thấy, giỏ không mua được; đơn đã tạo vẫn còn.
        JsonElement off = await OkAsync(HttpMethod.Post, $"/api/admin/catalog/products/{pending}/deactivate", admin);
        Assert.False(off.GetProperty("isActive").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/products/{off.GetProperty("slug").GetString()}", null)).StatusCode);
        JsonElement quote = await OkAsync(HttpMethod.Post, "/api/cart/quote", null, new { items = new[] { new { variantId = pendingVariant, quantity = 1 } } });
        Assert.False(quote.GetProperty("canCheckout").GetBoolean());

        // Không còn gì ràng buộc ⇒ xoá mềm; slug dùng lại được.
        (Guid free, _, _) = await ProductAsync(admin, 300_000);
        JsonElement freeDetail = await OkAsync(HttpMethod.Get, $"/api/admin/catalog/products/{free}", admin);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/admin/catalog/products/{free}", admin)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/admin/catalog/products/{free}", admin)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM catalog.products WHERE id = '{free}' AND deleted_at IS NOT NULL"));
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM catalog.product_variants WHERE product_id = '{free}' AND deleted_at IS NULL"));
        await OkAsync(HttpMethod.Post, "/api/admin/catalog/products", admin, new
        {
            categoryId = freeDetail.GetProperty("categoryId").GetGuid(), slug = freeDetail.GetProperty("slug").GetString(),
            name = "Tạo lại", licenseType = "perpetual",
        }, HttpStatusCode.Created);
    }

    // ---------- S1: top sản phẩm theo sản phẩm hiện tại ----------

    [Fact]
    public async Task Top_products_group_all_variants_of_a_renamed_product_into_one_row()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        // Giá trần (1 tỷ) ⇒ không test nào khác vượt được doanh thu này. Chạy lại test nhiều lần trong ngày thì các lần
        // trước hoà doanh thu; top 5 xếp hoà theo tên tăng dần ⇒ tên bắt đầu bằng "số đếm ngược thời gian" cho lần mới nhất đứng đầu.
        const long price = CatalogRulesMaxPrice;
        (Guid productId, Guid a, _) = await ProductAsync(admin, price);
        JsonElement d = await OkAsync(HttpMethod.Post, $"/api/admin/catalog/products/{productId}/variants", admin,
            Variant("S1B-" + TestDatabase.Word()[..6].ToUpperInvariant(), price));
        Guid b = d.GetProperty("variants").EnumerateArray().Single(v => v.GetProperty("id").GetGuid() != a).GetProperty("id").GetGuid();

        JsonElement o1 = await OrderAsync(buyer, a);
        await PayAsync(o1.GetProperty("code").GetString()!, price);
        JsonElement product = await OkAsync(HttpMethod.Get, $"/api/admin/catalog/products/{productId}", admin);
        string renamed = $"{9_999_999_999_999 - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():D13} Đổi tên {TestDatabase.Word()}";
        await OkAsync(HttpMethod.Put, $"/api/admin/catalog/products/{productId}", admin,
            ProductBody(product, renamed, product.GetProperty("version").GetUInt32()));
        JsonElement o2 = await OrderAsync(buyer, b);
        await PayAsync(o2.GetProperty("code").GetString()!, price);

        JsonElement overview = await OkAsync(HttpMethod.Get, "/api/admin/sales/overview?days=1", admin);
        JsonElement row = Assert.Single(overview.GetProperty("topProducts").EnumerateArray(),
            t => t.TryGetProperty("productId", out JsonElement id) && id.ValueKind == JsonValueKind.String && id.GetGuid() == productId);
        Assert.Equal(renamed, row.GetProperty("productName").GetString());
        Assert.Equal(2, row.GetProperty("quantity").GetInt32());
        Assert.Equal(2 * price, row.GetProperty("revenueVnd").GetInt64());
    }

    // ---------- Hỗ trợ ----------

    private sealed record Account(Guid Id, string Email, string Token);

    private static object Variant(string sku, long price, long? compareAt = null, uint? version = null, bool confirm = false, string delivery = "manual")
        => new { sku, name = "12 tháng", termMonths = 12, seats = 1, priceVnd = price, compareAtPriceVnd = compareAt, deliveryType = delivery,
                 sortOrder = 0, version, confirmLargeChange = confirm };

    private static object ProductBody(JsonElement p, string name, uint version, string? slug = null, string? imageUrl = null)
        => new
        {
            categoryId = p.GetProperty("categoryId").GetGuid(), slug, name, licenseType = p.GetProperty("licenseType").GetString(),
            brand = "DX", imageUrl, version,
        };

    private async Task<Guid> CategoryAsync()
    {
        await using AppDbContext db = TestDatabase.CreateContext();
        var cat = new Category(TestDatabase.Unique("p24-cat"), "Quản trị PR24");
        db.Add(cat);
        await db.SaveChangesAsync();
        return cat.Id;
    }

    private async Task<(Guid ProductId, Guid VariantId, string Sku)> ProductAsync(Account admin, long price, string delivery = "manual")
    {
        Guid category = await CategoryAsync();
        JsonElement p = await OkAsync(HttpMethod.Post, "/api/admin/catalog/products", admin, new
        {
            categoryId = category, name = "Sản phẩm PR24 " + TestDatabase.Word(), licenseType = "subscription",
        }, HttpStatusCode.Created);
        Guid id = p.GetProperty("id").GetGuid();
        string sku = "P24-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        JsonElement d = await OkAsync(HttpMethod.Post, $"/api/admin/catalog/products/{id}/variants", admin, Variant(sku, price, delivery: delivery));
        return (id, d.GetProperty("variants")[0].GetProperty("id").GetGuid(), sku);
    }

    private async Task<uint> VersionAsync(Account admin, Guid productId, Guid variantId)
    {
        JsonElement d = await OkAsync(HttpMethod.Get, $"/api/admin/catalog/products/{productId}", admin);
        return d.GetProperty("variants").EnumerateArray().Single(v => v.GetProperty("id").GetGuid() == variantId).GetProperty("version").GetUInt32();
    }

    private async Task<string[]> AuditActionsAsync(params string[] entityIds)
    {
        await using var conn = new NpgsqlConnection(ApiFactory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT action FROM audit.admin_actions WHERE entity_id = ANY(@ids)", conn);
        cmd.Parameters.AddWithValue("ids", entityIds);
        var list = new List<string>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            list.Add(r.GetString(0));
        }

        return [.. list];
    }

    private Task<HttpResponseMessage> PostOrderAsync(Account who, Guid variantId, long? expectedTotal = null)
        => SendAsync(HttpMethod.Post, "/api/orders", who,
            new { items = new[] { new { variantId, quantity = 1 } }, expectedTotalVnd = expectedTotal },
            r => r.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString()));

    private async Task<JsonElement> OrderAsync(Account who, Guid variantId)
    {
        HttpResponseMessage res = await PostOrderAsync(who, variantId);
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

    private async Task<Account> AccountAsync(string role = "customer")
    {
        string email = $"{TestDatabase.Unique("p24" + role)}@dxtechs.test";
        HttpClient c = factory.CreateClient();
        (await c.PostAsJsonAsync("/api/auth/register", new { email, password = Password, fullName = "PR24 " + role })).EnsureSuccessStatusCode();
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

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, Account? who, object? body = null, Action<HttpRequestMessage>? extra = null)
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
        return factory.CreateClient().SendAsync(req);
    }

    private async Task<JsonElement> OkAsync(HttpMethod method, string url, Account? who, object? body = null, HttpStatusCode expect = HttpStatusCode.OK)
    {
        HttpResponseMessage res = await SendAsync(method, url, who, body);
        string text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == expect, $"{method} {url}: {(int)res.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task AssertProblemAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        string text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == status, $"mong đợi {(int)status} {code}, nhận {(int)res.StatusCode} {text}");
        using JsonDocument doc = JsonDocument.Parse(text);
        Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
    }

    private static async Task AssertFieldAsync(HttpResponseMessage res, string field)
    {
        string text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.BadRequest, $"mong đợi 400 ({field}), nhận {(int)res.StatusCode} {text}");
        using JsonDocument doc = JsonDocument.Parse(text);
        Assert.True(doc.RootElement.GetProperty("errors").TryGetProperty(field, out _), $"thiếu lỗi trường {field}: {text}");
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
}
