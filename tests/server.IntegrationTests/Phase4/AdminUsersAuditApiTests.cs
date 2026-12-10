using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using server.IntegrationTests.Infrastructure;

namespace server.IntegrationTests.Phase4;

/// <summary>
/// PR-23: khoá/mở tài khoản + nhật ký thao tác admin, trên PostgreSQL thật, qua HTTP như web gọi.
/// Kèm các bản sửa code review Phase 4 đi cùng PR: S3 (page rất lớn), S5 (role sai ⇒ 400).
/// Mỗi test tạo tài khoản riêng ⇒ chạy song song với lớp khác, chạy lại được.
/// </summary>
public class AdminUsersAuditApiTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private const string Password = "Ngựa vằn chạy 42 vòng";
    private const string AllowedOrigin = "https://dxtechs.com";
    private const string CookieName = "__Secure-dxt_rt";

    public Task InitializeAsync() => TestDatabase.EnsureMigratedAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------- Khoá ----------

    [Fact]
    public async Task Locking_a_customer_cuts_every_door_in_one_step_and_writes_exactly_one_audit_row()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();

        JsonElement locked = await JsonAsync(HttpMethod.Post, $"/api/admin/users/{buyer.Id}/lock", admin.Token,
            new { reason = "  Nghi gian lận thanh toán  " });
        Assert.Equal("locked", locked.GetProperty("status").GetString());
        Assert.Equal(buyer.Email, locked.GetProperty("email").GetString());

        // Đăng nhập lại: 403. Làm mới phiên bằng refresh token cũ: 401 (đã bị thu hồi lý do 'admin').
        HttpResponseMessage login = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { email = buyer.Email, password = Password });
        await AssertProblemAsync(login, HttpStatusCode.Forbidden, "auth.account_disabled");
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(buyer.RefreshToken)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM identity.refresh_tokens WHERE user_id = '{buyer.Id}' AND revoked_at IS NULL"));
        Assert.Equal("admin", await ScalarAsync<string>(
            $"SELECT DISTINCT revoked_reason FROM identity.refresh_tokens WHERE user_id = '{buyer.Id}'"));

        // Access token còn hạn (≤ 15 phút) vẫn bị chặn ở thao tác nguy hiểm duy nhất: tạo đơn đọc trạng thái trong DB.
        HttpResponseMessage order = await SendAsync(HttpMethod.Post, "/api/orders", buyer.Token,
            new { items = new[] { new { variantId = Guid.NewGuid(), quantity = 1 } } },
            r => r.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString()));
        await AssertProblemAsync(order, HttpStatusCode.Forbidden, "sales.account_inactive");

        // Đúng 1 dòng nhật ký, lý do đã bỏ khoảng trắng, không chứa email/tên (dữ liệu cá nhân).
        JsonElement audit = await JsonAsync(HttpMethod.Get, $"/api/admin/audit?entityType=user&entityId={buyer.Id}", admin.Token);
        JsonElement row = Assert.Single(audit.GetProperty("items").EnumerateArray());
        Assert.Equal("user.lock", row.GetProperty("action").GetString());
        Assert.Equal("Nghi gian lận thanh toán", row.GetProperty("reason").GetString());
        Assert.Equal(admin.Id, row.GetProperty("actorId").GetGuid());
        Assert.Equal("Quản trị PR23", row.GetProperty("actorName").GetString());
        Assert.Equal("active", row.GetProperty("before").GetProperty("status").GetString());
        Assert.Equal("locked", row.GetProperty("after").GetProperty("status").GetString());
        Assert.DoesNotContain(buyer.Email, row.GetRawText());
    }

    [Fact]
    public async Task A_locked_admin_loses_admin_access_immediately_with_the_same_access_token()
    {
        Account admin = await AccountAsync("admin");
        Account victim = await AccountAsync("admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/admin/audit", victim.Token)).StatusCode);

        await JsonAsync(HttpMethod.Post, $"/api/admin/users/{victim.Id}/lock", admin.Token, new { reason = "Nghỉ việc" });

        // Policy Admin đọc Status + SecurityStamp trong DB ở mỗi request ⇒ không có khoảng hở 15 phút.
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/admin/audit", victim.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"/api/admin/users/{admin.Id}/lock", victim.Token,
            new { reason = "Trả đũa" })).StatusCode);
    }

    [Fact]
    public async Task Two_admins_locking_each_other_at_the_same_time_cannot_both_succeed()
    {
        // Không có advisory lock + kiểm tra lại người thao tác sau khi giữ khoá thì cả hai cùng bị khoá
        // (hai dòng khác nhau ⇒ xmin không chặn) và hệ thống có thể mất hết admin.
        for (int round = 0; round < 5; round++)
        {
            Account a = await AccountAsync("admin");
            Account b = await AccountAsync("admin");

            HttpResponseMessage[] results = await Task.WhenAll(
                SendAsync(HttpMethod.Post, $"/api/admin/users/{b.Id}/lock", a.Token, new { reason = "Song song A" }),
                SendAsync(HttpMethod.Post, $"/api/admin/users/{a.Id}/lock", b.Token, new { reason = "Song song B" }));

            Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
            Assert.Equal(1L, await ScalarAsync<long>(
                $"SELECT count(*) FROM identity.users WHERE id IN ('{a.Id}', '{b.Id}') AND status = 'active'"));
            Assert.Equal(1L, await ScalarAsync<long>(
                $"SELECT count(*) FROM audit.admin_actions WHERE entity_id IN ('{a.Id}', '{b.Id}')"));
        }
    }

    [Fact]
    public async Task Rejected_operations_change_nothing_and_write_no_audit_row()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        Account gone = await AccountAsync();
        await SqlAsync($"UPDATE identity.users SET status = 'disabled' WHERE id = '{gone.Id}'");

        await AssertProblemAsync(await LockAsync(admin, admin.Id, "Tự khoá"), HttpStatusCode.Conflict, "identity.cannot_lock_self");
        await AssertProblemAsync(await LockAsync(admin, buyer.Id, "  x "), HttpStatusCode.BadRequest, "identity.reason_required");
        await AssertProblemAsync(await LockAsync(admin, buyer.Id, null), HttpStatusCode.BadRequest, "identity.reason_required");
        await AssertProblemAsync(await LockAsync(admin, Guid.NewGuid(), "Không tồn tại"), HttpStatusCode.NotFound, "identity.user_not_found");
        await AssertProblemAsync(await LockAsync(admin, gone.Id, "Đã ẩn danh"), (HttpStatusCode)422, "identity.user_disabled");
        await AssertProblemAsync(await UnlockAsync(admin, gone.Id, "Đã ẩn danh"), (HttpStatusCode)422, "identity.user_disabled");
        await AssertProblemAsync(await UnlockAsync(admin, buyer.Id, "Đang hoạt động"), HttpStatusCode.Conflict, "identity.not_locked");

        Assert.Equal(HttpStatusCode.OK, (await LockAsync(admin, buyer.Id, "Lần đầu")).StatusCode);
        await AssertProblemAsync(await LockAsync(admin, buyer.Id, "Lần hai"), HttpStatusCode.Conflict, "identity.already_locked");

        // Chỉ thao tác thành công có dấu vết.
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM audit.admin_actions WHERE entity_id IN ('{admin.Id}', '{gone.Id}')"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM audit.admin_actions WHERE entity_id = '{buyer.Id}'"));
        Assert.Equal("active", await ScalarAsync<string>($"SELECT status FROM identity.users WHERE id = '{admin.Id}'"));
        Assert.Equal("disabled", await ScalarAsync<string>($"SELECT status FROM identity.users WHERE id = '{gone.Id}'"));
    }

    [Fact]
    public async Task Non_admins_cannot_lock_or_read_the_audit_log()
    {
        Account buyer = await AccountAsync();
        Account editor = await AccountAsync("editor");
        foreach (Account who in new[] { buyer, editor })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await LockAsync(who, buyer.Id == who.Id ? editor.Id : buyer.Id, "Thử quyền")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/admin/audit", who.Token)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/admin/audit", null)).StatusCode);
    }

    // ---------- Mở khoá ----------

    [Fact]
    public async Task Unlocking_restores_login_resets_failed_attempts_and_is_audited()
    {
        Account admin = await AccountAsync("admin");
        Account buyer = await AccountAsync();
        Assert.Equal(HttpStatusCode.OK, (await LockAsync(admin, buyer.Id, "Tạm khoá để kiểm tra")).StatusCode);
        await SqlAsync($"UPDATE identity.users SET failed_login_count = 4, lockout_until = now() + interval '10 minutes' WHERE id = '{buyer.Id}'");

        JsonElement unlocked = await JsonAsync(HttpMethod.Post, $"/api/admin/users/{buyer.Id}/unlock", admin.Token, new { reason = "Đã xác minh" });
        Assert.Equal("active", unlocked.GetProperty("status").GetString());
        Assert.Equal(0, await ScalarAsync<int>($"SELECT failed_login_count FROM identity.users WHERE id = '{buyer.Id}'"));

        HttpResponseMessage login = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { email = buyer.Email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        JsonElement audit = await JsonAsync(HttpMethod.Get, $"/api/admin/audit?entityType=user&entityId={buyer.Id}", admin.Token);
        Assert.Equal(["user.unlock", "user.lock"],
            audit.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("action").GetString()).ToArray());

        JsonElement byAction = await JsonAsync(HttpMethod.Get, $"/api/admin/audit?actorId={admin.Id}&action=user.unlock", admin.Token);
        Assert.Equal(buyer.Id.ToString(), Assert.Single(byAction.GetProperty("items").EnumerateArray()).GetProperty("entityId").GetString());
    }

    // ---------- Nhật ký + bản sửa review ----------

    [Fact]
    public async Task Audit_filters_are_validated_and_huge_pages_return_empty_instead_of_500()
    {
        Account admin = await AccountAsync("admin");
        await AssertProblemAsync(await SendAsync(HttpMethod.Get, "/api/admin/audit?entityType=invoice", admin.Token),
            HttpStatusCode.BadRequest, "audit.bad_filter");
        await AssertProblemAsync(await SendAsync(HttpMethod.Get, "/api/admin/audit?action=user.delete", admin.Token),
            HttpStatusCode.BadRequest, "audit.bad_filter");

        // S3: page × pageSize vượt int ⇒ trước đây OFFSET âm ⇒ 500.
        foreach (string url in new[] { "/api/admin/audit?page=30000000&pageSize=100", "/api/admin/customers?page=30000000&pageSize=100" })
        {
            JsonElement page = await JsonAsync(HttpMethod.Get, url, admin.Token);
            Assert.Empty(page.GetProperty("items").EnumerateArray());
            Assert.Equal(100_000, page.GetProperty("page").GetInt32());
        }
    }

    [Fact]
    public async Task Customer_list_rejects_an_unknown_role_instead_of_silently_returning_everyone()
    {
        Account admin = await AccountAsync("admin");
        // S5: trước đây role gõ sai bị bỏ qua và trả MỌI tài khoản.
        await AssertProblemAsync(await SendAsync(HttpMethod.Get, "/api/admin/customers?role=admn", admin.Token),
            HttpStatusCode.BadRequest, "identity.bad_role");
        JsonElement admins = await JsonAsync(HttpMethod.Get, "/api/admin/customers?role=Admin&pageSize=100", admin.Token);
        Assert.All(admins.GetProperty("items").EnumerateArray(), i => Assert.Equal("admin", i.GetProperty("role").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/admin/customers?role=", admin.Token)).StatusCode);
    }

    // ---------- Hỗ trợ ----------

    private sealed record Account(Guid Id, string Email, string Token, string RefreshToken);

    private async Task<Account> AccountAsync(string role = "customer")
    {
        string email = $"{TestDatabase.Unique("p23" + role)}@dxtechs.test";
        string name = role == "admin" ? "Quản trị PR23" : "Khách PR23";
        HttpClient c = factory.CreateClient();
        (await c.PostAsJsonAsync("/api/auth/register", new { email, password = Password, fullName = name })).EnsureSuccessStatusCode();
        if (role != "customer")
        {
            await SqlAsync($"UPDATE identity.users SET role = '{role}' WHERE email = '{email}'");
        }

        HttpResponseMessage login = await c.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        Guid id = await ScalarAsync<Guid>($"SELECT id FROM identity.users WHERE email = '{email}'");
        string setCookie = login.Headers.GetValues("Set-Cookie").Single(h => h.StartsWith(CookieName + "="));
        return new Account(id, email, doc.RootElement.GetProperty("accessToken").GetString()!,
            setCookie[(CookieName.Length + 1)..setCookie.IndexOf(';')]);
    }

    private Task<HttpResponseMessage> LockAsync(Account admin, Guid id, string? reason)
        => SendAsync(HttpMethod.Post, $"/api/admin/users/{id}/lock", admin.Token, new { reason });

    private Task<HttpResponseMessage> UnlockAsync(Account admin, Guid id, string? reason)
        => SendAsync(HttpMethod.Post, $"/api/admin/users/{id}/unlock", admin.Token, new { reason });

    private Task<HttpResponseMessage> RefreshAsync(string raw)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        request.Headers.Add("Cookie", $"{CookieName}={raw}");
        request.Headers.Add("Origin", AllowedOrigin);
        return factory.CreateClient().SendAsync(request);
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

    private async Task<JsonElement> JsonAsync(HttpMethod method, string url, string token, object? body = null)
    {
        HttpResponseMessage res = await SendAsync(method, url, token, body);
        string text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"{method} {url}: {(int)res.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task AssertProblemAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        string text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == status, $"mong đợi {(int)status} {code}, nhận {(int)res.StatusCode} {text}");
        using JsonDocument doc = JsonDocument.Parse(text);
        Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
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
