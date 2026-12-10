using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using server.Infrastructure.Persistence;
using server.Modules.Catalog.Domain;
using server.IntegrationTests.Infrastructure;
using server.Modules.Assistant.Llm;
using server.UnitTests.TestDoubles;

namespace server.IntegrationTests.Assistant;

/// <summary>
/// AI-1b: các endpoint HTTP của trợ lý (SSE, trạng thái, lịch sử, feedback, usage) qua TestServer trên PostgreSQL thật, với MODEL GIẢ —
/// không gọi mạng, không tốn tiền. Kiểm tra đúng những gì widget sẽ thấy: thứ tự sự kiện, header, mã lỗi trước/sau khi mở stream,
/// cổng theo vai trò (404), quyền sở hữu, và việc huỷ giữa chừng nhả khoá hội thoại.
/// </summary>
public class AssistantApiTests : IClassFixture<AssistantApiTests.Factory>, IAsyncLifetime
{
    private const string Password = "Ngựa vằn chạy 42 vòng";
    private const string FakeModel = "fake-model";

    public sealed class Factory : ApiFactory
    {
        private readonly string database = $"assistant_api_{Guid.NewGuid():N}";

        internal FakeLlmClient Llm { get; set; } = new();

        protected override string? ConnectionStringOverride
            => new NpgsqlConnectionStringBuilder(ConnectionString) { Database = database }.ConnectionString;

        public async Task CreateDatabaseAsync()
        {
            await using var admin = new NpgsqlConnection(ConnectionString);
            await admin.OpenAsync();
            await using (var cmd = new NpgsqlCommand($"CREATE DATABASE {database}", admin))
            {
                await cmd.ExecuteNonQueryAsync();
            }

            await using AsyncServiceScope scope = Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Assistant:Enabled", "true");
            builder.UseSetting("Assistant:Model", FakeModel);
            builder.UseSetting("Assistant:SsePingSeconds", "1");
            builder.UseSetting($"Assistant:Pricing:{FakeModel}:InputPerMTok", "3");
            builder.UseSetting($"Assistant:Pricing:{FakeModel}:OutputPerMTok", "15");
            builder.UseSetting($"Assistant:Pricing:{FakeModel}:CacheReadPerMTok", "0.3");
            builder.UseSetting($"Assistant:Pricing:{FakeModel}:CacheWritePerMTok", "3.75");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ILlmClient>();
                services.AddSingleton<ILlmClient>(_ => new Forwarder(this));
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                NpgsqlConnection.ClearAllPools();
                using var admin = new NpgsqlConnection(ConnectionString);
                admin.Open();
                using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS {database} WITH (FORCE)", admin);
                cmd.ExecuteNonQuery();
            }
        }

        private sealed class Forwarder(Factory owner) : ILlmClient
        {
            public IAsyncEnumerable<LlmEvent> StreamAsync(LlmRequest request, CancellationToken ct) => owner.Llm.StreamAsync(request, ct);
        }
    }

    private static readonly SemaphoreSlim DatabaseOnce = new(1, 1);
    private static bool databaseCreated;
    private readonly Factory factory;

    public AssistantApiTests(Factory factory) => this.factory = factory;

    public async Task InitializeAsync()
    {
        factory.Llm = new FakeLlmClient();
        await DatabaseOnce.WaitAsync();
        try
        {
            if (!databaseCreated)
            {
                await factory.CreateDatabaseAsync();
                databaseCreated = true;
            }
        }
        finally
        {
            DatabaseOnce.Release();
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------- trạng thái & cổng truy cập ----------

    [Fact]
    public async Task Status_follows_the_role_gate_and_never_answers_401()
    {
        Account admin = await AccountAsync("admin");
        Account customer = await AccountAsync();

        // Mặc định chỉ admin/editor: khách ẩn danh và khách hàng thường không thấy widget, nhưng vẫn nhận 200 (web không phải xử lý lỗi).
        Assert.False((await StatusAsync(null)).GetProperty("enabled").GetBoolean());
        Assert.False((await StatusAsync(customer.Token)).GetProperty("enabled").GetBoolean());
        JsonElement forAdmin = await StatusAsync(admin.Token);
        Assert.True(forAdmin.GetProperty("enabled").GetBoolean());
        Assert.True(forAdmin.GetProperty("requiresLogin").GetBoolean());
        Assert.Contains("90 ngày", forAdmin.GetProperty("notice").GetString());

        // Mở cho mọi vai trò: khách hàng thấy, và khách ẩn danh cũng được báo "bật" (đăng nhập sau là dùng được).
        using var open = Open(b => { b.UseSetting("Assistant:AllowedRoles:2", "customer"); });
        Assert.True((await StatusAsync(customer.Token, open.CreateClient())).GetProperty("enabled").GetBoolean());

        // Tắt hẳn: status vẫn 200 nhưng enabled=false, chat 404.
        using var off = Open(b => b.UseSetting("Assistant:Enabled", "false"));
        Assert.False((await StatusAsync(admin.Token, off.CreateClient())).GetProperty("enabled").GetBoolean());
        HttpResponseMessage chat = await PostChatAsync(off.CreateClient(), admin.Token, null, "xin chào");
        Assert.Equal(HttpStatusCode.NotFound, chat.StatusCode);
    }

    [Fact]
    public async Task Chat_is_hidden_with_404_from_disallowed_roles_and_401_without_a_token()
    {
        Account customer = await AccountAsync();
        factory.Llm.ThenText("không bao giờ được gọi");

        Assert.Equal(HttpStatusCode.Unauthorized, (await PostChatAsync(factory.CreateClient(), null, null, "xin chào")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostChatAsync(factory.CreateClient(), customer.Token, null, "xin chào")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync($"/api/assistant/conversations/{Guid.NewGuid()}", customer.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync($"/api/assistant/messages/{Guid.NewGuid()}/feedback", customer.Token, new { rating = 1 })).StatusCode);
        Assert.Equal(1, factory.Llm.Remaining); // model giả không bị gọi
    }

    // ---------- chat (SSE) ----------

    [Fact]
    public async Task Chat_streams_meta_then_deltas_then_done_with_the_headers_nginx_needs_and_history_matches()
    {
        Account admin = await AccountAsync("admin");
        factory.Llm.ThenText("Chào bạn, bạn cần phần mềm gì?");

        HttpResponseMessage res = await PostChatAsync(factory.CreateClient(), admin.Token, null, "Xin chào");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType!.MediaType);
        Assert.Equal("no-cache", res.Headers.CacheControl!.ToString());
        Assert.Equal("no", res.Headers.GetValues("X-Accel-Buffering").Single());

        List<SseEvent> events = Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("meta", events[0].Name);
        Assert.Equal("done", events[^1].Name);
        Assert.Contains(events, e => e.Name == "delta" && e.Data.GetProperty("text").GetString() == "Chào bạn, bạn cần phần mềm gì?");
        Assert.DoesNotContain(events, e => e.Name == "error");

        Guid conversationId = events[0].Data.GetProperty("conversationId").GetGuid();
        Guid answerId = events[^1].Data.GetProperty("messageId").GetGuid();
        Assert.Equal("end_turn", events[^1].Data.GetProperty("stopReason").GetString());

        JsonElement history = await JsonAsync(HttpMethod.Get, $"/api/assistant/conversations/{conversationId}", admin.Token);
        Assert.Equal("open", history.GetProperty("status").GetString());
        Assert.True(history.GetProperty("canContinue").GetBoolean());
        JsonElement[] messages = history.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["user", "assistant"], messages.Select(m => m.GetProperty("role").GetString()).ToArray());
        Assert.Equal("Xin chào", messages[0].GetProperty("text").GetString());
        Assert.Equal(answerId, messages[1].GetProperty("id").GetGuid());
        Assert.DoesNotContain("thinking", history.GetRawText()); // không lộ nội dung thô của model

        // Tin thứ hai nối tiếp đúng hội thoại.
        factory.Llm.ThenText("Mình gợi ý Office.");
        List<SseEvent> second = Parse(await (await PostChatAsync(factory.CreateClient(), admin.Token, conversationId, "Cho mình xem Office")).Content.ReadAsStringAsync());
        Assert.Equal(conversationId, second[0].Data.GetProperty("conversationId").GetGuid());
        Assert.Equal(4, (await JsonAsync(HttpMethod.Get, $"/api/assistant/conversations/{conversationId}", admin.Token)).GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task A_tool_round_shows_a_status_event_before_the_answer()
    {
        Account admin = await AccountAsync("admin");
        factory.Llm.ThenToolUses(("t1", "search_products", "{\"query\":\"office\"}")).ThenText("Hiện chưa có sản phẩm khớp.");

        List<SseEvent> events = Parse(await (await PostChatAsync(factory.CreateClient(), admin.Token, null, "Tìm Office")).Content.ReadAsStringAsync());

        int status = events.FindIndex(e => e.Name == "status");
        int delta = events.FindIndex(e => e.Name == "delta");
        Assert.True(status > 0 && status < delta, "status phải đến trước chữ trả lời");
        Assert.Equal("done", events[^1].Name);
    }

    [Fact]
    public async Task Errors_before_the_stream_opens_are_plain_json_problems_and_do_not_open_a_conversation()
    {
        Account admin = await AccountAsync("admin");
        long before = await ScalarAsync<long>("SELECT count(*) FROM assistant.conversations");

        HttpResponseMessage empty = await PostChatAsync(factory.CreateClient(), admin.Token, null, "   ");
        await AssertProblemAsync(empty, HttpStatusCode.BadRequest, "assistant.message_invalid");
        Assert.NotEqual("text/event-stream", empty.Content.Headers.ContentType?.MediaType);

        HttpResponseMessage tooLong = await PostChatAsync(factory.CreateClient(), admin.Token, null, new string('a', 2001));
        await AssertProblemAsync(tooLong, HttpStatusCode.BadRequest, "assistant.message_invalid");

        HttpResponseMessage unknown = await PostChatAsync(factory.CreateClient(), admin.Token, Guid.NewGuid(), "xin chào");
        await AssertProblemAsync(unknown, HttpStatusCode.NotFound, "assistant.conversation_not_found");

        Assert.Equal(before, await ScalarAsync<long>("SELECT count(*) FROM assistant.conversations"));
    }

    [Fact]
    public async Task A_model_failure_after_the_stream_opened_arrives_as_an_error_event_with_http_200()
    {
        Account admin = await AccountAsync("admin");
        factory.Llm.ThenThrow(new LlmException(LlmErrorKind.RateLimited, "429 từ nhà cung cấp", TimeSpan.FromSeconds(30)));

        HttpResponseMessage res = await PostChatAsync(factory.CreateClient(), admin.Token, null, "Xin chào");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        List<SseEvent> events = Parse(await res.Content.ReadAsStringAsync());

        Assert.Equal("meta", events[0].Name);
        SseEvent error = events[^1];
        Assert.Equal("error", error.Name);
        Assert.Equal("assistant.llm_rate_limited", error.Data.GetProperty("code").GetString());
        Assert.DoesNotContain("429 từ nhà cung cấp", error.Data.GetRawText()); // không lộ chi tiết nội bộ
        Assert.DoesNotContain(events, e => e.Name == "done");
    }

    [Fact]
    public async Task Messages_over_the_per_minute_limit_get_429_with_retry_after_before_any_stream()
    {
        Account admin = await AccountAsync("admin");
        using var limited = Open(b => b.UseSetting("Assistant:MessagesPerMinute", "2"));
        factory.Llm.ThenText("một").ThenText("hai");

        Assert.Equal(HttpStatusCode.OK, (await PostChatAsync(limited.CreateClient(), admin.Token, null, "1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostChatAsync(limited.CreateClient(), admin.Token, null, "2")).StatusCode);
        HttpResponseMessage third = await PostChatAsync(limited.CreateClient(), admin.Token, null, "3");

        await AssertProblemAsync(third, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.True(third.Headers.RetryAfter?.Delta > TimeSpan.Zero);
    }

    [Fact]
    public async Task A_silent_stream_is_kept_alive_with_ping_comments()
    {
        Account admin = await AccountAsync("admin");
        factory.Llm.ThenCustom((_, ct) => SlowAnswer(TimeSpan.FromMilliseconds(2600), ct));

        string body = await (await PostChatAsync(factory.CreateClient(), admin.Token, null, "Xin chào")).Content.ReadAsStringAsync();

        Assert.Contains(": ping\n\n", body);
        Assert.Equal("done", Parse(body)[^1].Name); // ping không làm hỏng việc tách sự kiện
    }

    [Fact]
    public async Task Closing_the_connection_mid_answer_releases_the_conversation_and_stores_no_half_answer()
    {
        Account admin = await AccountAsync("admin");
        factory.Llm.ThenCustom(HangAfterFirstWord);
        using var cts = new CancellationTokenSource();

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/assistant/chat") { Content = JsonContent.Create(new { message = "Xin chào" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin.Token);
        HttpResponseMessage res = await factory.CreateClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));
        string acc = "";
        while (!acc.Contains("event: delta"))
        {
            acc += (char)reader.Read();
        }

        Guid conversationId = Guid.Parse(System.Text.RegularExpressions.Regex.Match(acc, "\"conversationId\":\"([0-9a-f-]{36})\"").Groups[1].Value);
        await cts.CancelAsync();
        res.Dispose();

        // Khoá phải được nhả (nếu không, khách phải đợi 2 phút mới nhắn tiếp được) và chưa có lượt model nào được lưu.
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (await ScalarAsync<long>($"SELECT count(*) FROM assistant.conversations WHERE id = '{conversationId}' AND busy_until IS NULL") == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "khoá hội thoại không được nhả sau khi khách ngắt kết nối");
            await Task.Delay(100);
        }

        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM assistant.messages WHERE conversation_id = '{conversationId}' AND role = 'assistant'"));
        factory.Llm.ThenText("Mình đây.");
        Assert.Equal("done", Parse(await (await PostChatAsync(factory.CreateClient(), admin.Token, conversationId, "Còn đó không?")).Content.ReadAsStringAsync())[^1].Name);
    }

    // ---------- lịch sử & feedback ----------

    [Fact]
    public async Task Another_users_conversation_and_answers_are_not_found()
    {
        Account owner = await AccountAsync("admin");
        Account stranger = await AccountAsync("admin");
        factory.Llm.ThenText("Chào bạn.");
        List<SseEvent> events = Parse(await (await PostChatAsync(factory.CreateClient(), owner.Token, null, "Xin chào")).Content.ReadAsStringAsync());
        Guid conversationId = events[0].Data.GetProperty("conversationId").GetGuid();
        Guid answerId = events[^1].Data.GetProperty("messageId").GetGuid();

        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync($"/api/assistant/conversations/{conversationId}", stranger.Token)).StatusCode);
        factory.Llm.ThenText("không dùng");
        HttpResponseMessage hijack = await PostChatAsync(factory.CreateClient(), stranger.Token, conversationId, "xin chào");
        await AssertProblemAsync(hijack, HttpStatusCode.NotFound, "assistant.conversation_not_found");
        await AssertProblemAsync(await PostAsync($"/api/assistant/messages/{answerId}/feedback", stranger.Token, new { rating = -1 }),
            HttpStatusCode.NotFound, "assistant.message_not_found");
    }

    [Fact]
    public async Task Feedback_is_one_row_per_answer_overwritten_on_change_and_validated()
    {
        Account admin = await AccountAsync("admin");
        factory.Llm.ThenText("Mình gợi ý Office.");
        List<SseEvent> events = Parse(await (await PostChatAsync(factory.CreateClient(), admin.Token, null, "Gợi ý giúp mình")).Content.ReadAsStringAsync());
        Guid conversationId = events[0].Data.GetProperty("conversationId").GetGuid();
        Guid userMessageId = events[0].Data.GetProperty("messageId").GetGuid();
        Guid answerId = events[^1].Data.GetProperty("messageId").GetGuid();
        string url = $"/api/assistant/messages/{answerId}/feedback";

        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(url, admin.Token, new { rating = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(url, admin.Token, new { rating = -1, reason = "  Sai giá  " })).StatusCode);

        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM assistant.feedback WHERE message_id = '{answerId}'"));
        Assert.Equal(-1, await ScalarAsync<short>($"SELECT rating FROM assistant.feedback WHERE message_id = '{answerId}'"));
        Assert.Equal("Sai giá", await ScalarAsync<string>($"SELECT reason FROM assistant.feedback WHERE message_id = '{answerId}'"));
        JsonElement history = await JsonAsync(HttpMethod.Get, $"/api/assistant/conversations/{conversationId}", admin.Token);
        Assert.Equal(-1, history.GetProperty("messages")[1].GetProperty("rating").GetInt32());

        await AssertProblemAsync(await PostAsync(url, admin.Token, new { rating = 5 }), HttpStatusCode.BadRequest, "assistant.feedback_invalid");
        await AssertProblemAsync(await PostAsync(url, admin.Token, new { rating = 1, reason = new string('x', 501) }), HttpStatusCode.BadRequest, "assistant.feedback_invalid");
        // Tin của khách (không phải câu trả lời) và id không tồn tại đều "không tìm thấy".
        await AssertProblemAsync(await PostAsync($"/api/assistant/messages/{userMessageId}/feedback", admin.Token, new { rating = 1 }),
            HttpStatusCode.NotFound, "assistant.message_not_found");
        await AssertProblemAsync(await PostAsync($"/api/assistant/messages/{Guid.NewGuid()}/feedback", admin.Token, new { rating = 1 }),
            HttpStatusCode.NotFound, "assistant.message_not_found");
    }

    // ---------- AI-2 ----------

    [Fact]
    public async Task My_orders_tool_returns_only_the_signed_in_customers_orders_through_the_whole_stack()
    {
        Account alice = await AccountAsync();
        Account bob = await AccountAsync();
        Guid variant = await AccountVariantAsync(TestDatabase.Unique("Gói Alice"));
        string aliceCode = await OrderCodeAsync(alice, variant);
        string bobCode = await OrderCodeAsync(bob, await AccountVariantAsync(TestDatabase.Unique("Gói Bob")));

        using var open = Open(b => b.UseSetting("Assistant:AllowedRoles:2", "customer"));
        factory.Llm.ThenToolUses(("t1", "get_my_orders", "{}")).ThenText("Đơn của bạn đang chờ thanh toán.");
        List<SseEvent> events = Parse(await (await PostChatAsync(open.CreateClient(), alice.Token, null, "Đơn của mình tới đâu rồi?")).Content.ReadAsStringAsync());

        Assert.Equal("done", events[^1].Name);
        string toolResult = factory.Llm.Requests[1].History.Last().ContentJson;
        Assert.Contains(aliceCode, toolResult);
        Assert.Contains("pending_payment", toolResult);
        Assert.DoesNotContain(bobCode, toolResult); // userId lấy từ JWT, không từ model
    }

    [Fact]
    public async Task Handoff_emits_the_event_with_masked_text_and_closes_the_conversation_for_further_chat()
    {
        Account admin = await AccountAsync("admin");
        factory.Llm.ThenToolUses(("h1", "handoff_to_human", "{\"summary\":\"Cần báo giá 20 máy Office. Gọi 0912345678 hoặc an@example.com\"}"))
            .ThenText("Mình đã mở biểu mẫu liên hệ, bạn điền giúp mình nhé.");

        List<SseEvent> events = Parse(await (await PostChatAsync(factory.CreateClient(), admin.Token, null, "Mình cần báo giá riêng cho công ty")).Content.ReadAsStringAsync());

        SseEvent handoff = Assert.Single(events, e => e.Name == "handoff");
        Assert.Equal("Cần báo giá 20 máy Office. Gọi [số] hoặc [email]", handoff.Data.GetProperty("summary").GetString());
        Assert.True(events.IndexOf(handoff) < events.FindIndex(e => e.Name == "delta"), "form phải mở trước câu trả lời cuối");
        Assert.Equal("done", events[^1].Name);

        Guid conversationId = events[0].Data.GetProperty("conversationId").GetGuid();
        JsonElement history = await JsonAsync(HttpMethod.Get, $"/api/assistant/conversations/{conversationId}", admin.Token);
        Assert.Equal("handed_off", history.GetProperty("status").GetString());
        Assert.False(history.GetProperty("canContinue").GetBoolean());
        await AssertProblemAsync(await PostChatAsync(factory.CreateClient(), admin.Token, conversationId, "Còn đó không?"),
            HttpStatusCode.Conflict, "assistant.conversation_closed");
        // Bản lưu kết quả tool không chứa nội dung bản tóm tắt.
        string stored = await ScalarAsync<string>($"SELECT result_summary::text FROM assistant.tool_calls WHERE conversation_id = '{conversationId}'");
        Assert.DoesNotContain("0912", stored);
        Assert.DoesNotContain("example.com", stored);
    }

    // ---------- admin ----------

    [Fact]
    public async Task Admin_usage_reports_todays_estimated_cost_and_is_admin_only()
    {
        Account admin = await AccountAsync("admin");
        Account editor = await AccountAsync("editor");
        factory.Llm.ThenText("Chào bạn.");
        await PostChatAsync(factory.CreateClient(), admin.Token, null, "Xin chào");

        JsonElement usage = await JsonAsync(HttpMethod.Get, "/api/admin/assistant/usage", admin.Token);
        Assert.Equal(10m, usage.GetProperty("dailyBudgetUsd").GetDecimal());
        Assert.True(usage.GetProperty("todayCostUsd").GetDecimal() > 0m);
        Assert.False(usage.GetProperty("paused").GetBoolean());
        JsonElement today = usage.GetProperty("days").EnumerateArray().First();
        Assert.Equal(FakeModel, today.GetProperty("model").GetString());
        Assert.True(today.GetProperty("requests").GetInt32() >= 1);

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/api/admin/assistant/usage", editor.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync("/api/admin/assistant/usage", null)).StatusCode);
    }

    // ---------- trợ giúp ----------

    private static async IAsyncEnumerable<LlmEvent> SlowAnswer(TimeSpan delay, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(delay, ct);
        yield return new TextDelta("Xin chào!");
        yield return FakeLlmClient.Turn("[{\"type\":\"text\",\"text\":\"Xin chào!\"}]", "end_turn");
    }

    private static async IAsyncEnumerable<LlmEvent> HangAfterFirstWord(LlmRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        yield return new TextDelta("Xin");
        await Task.Delay(Timeout.Infinite, ct);
    }

    private async Task<Guid> AccountVariantAsync(string productName)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cat = new Category(TestDatabase.Unique("ai-cat"), "Trợ lý");
        var prod = new Product(cat.Id, TestDatabase.Unique("ai-prod"), productName, LicenseType.Subscription);
        var variant = new ProductVariant(prod.Id, TestDatabase.Unique("AI"), "12 tháng", 500_000, DeliveryType.Account);
        db.AddRange(cat, prod, variant);
        await db.SaveChangesAsync();
        return variant.Id;
    }

    private async Task<string> OrderCodeAsync(Account who, Guid variantId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new { items = new[] { new { variantId, quantity = 1 } } }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", who.Token);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        HttpResponseMessage res = await factory.CreateClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private sealed record SseEvent(string Name, JsonElement Data);

    /// <summary>Tách theo quy tắc SSE: khối cách nhau dòng trống; dòng bắt đầu bằng ":" là chú thích (bỏ qua).</summary>
    private static List<SseEvent> Parse(string body)
    {
        var events = new List<SseEvent>();
        foreach (string block in body.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string? name = null, data = null;
            foreach (string line in block.Split('\n'))
            {
                if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
                else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
            }

            if (name is not null && data is not null)
            {
                events.Add(new SseEvent(name, JsonDocument.Parse(data).RootElement.Clone()));
            }
        }

        return events;
    }

    private sealed record Account(Guid Id, string Token);

    private async Task<Account> AccountAsync(string role = "customer")
    {
        string email = $"{TestDatabase.Unique("ai1b" + role)}@dxtechs.test";
        HttpClient c = factory.CreateClient();
        (await c.PostAsJsonAsync("/api/auth/register", new { email, password = Password, fullName = "Khách AI-1b" })).EnsureSuccessStatusCode();
        if (role != "customer")
        {
            await ExecAsync($"UPDATE identity.users SET role = '{role}' WHERE email = '{email}'");
        }

        HttpResponseMessage login = await c.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return new Account(await ScalarAsync<Guid>($"SELECT id FROM identity.users WHERE email = '{email}'"), doc.RootElement.GetProperty("accessToken").GetString()!);
    }

    private WebApplicationFactory<Program> Open(Action<IWebHostBuilder> configure) => factory.WithWebHostBuilder(configure);

    private static Task<HttpResponseMessage> PostChatAsync(HttpClient client, string? token, Guid? conversationId, string message)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/assistant/chat") { Content = JsonContent.Create(new { conversationId, message }) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client.SendAsync(request, HttpCompletionOption.ResponseContentRead);
    }

    private async Task<JsonElement> StatusAsync(string? token, HttpClient? client = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/assistant/status");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        HttpResponseMessage res = await (client ?? factory.CreateClient()).SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private Task<HttpResponseMessage> GetAsync(string url, string? token) => SendAsync(HttpMethod.Get, url, token, null);

    private Task<HttpResponseMessage> PostAsync(string url, string? token, object body) => SendAsync(HttpMethod.Post, url, token, body);

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? token, object? body)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return factory.CreateClient().SendAsync(request);
    }

    private async Task<JsonElement> JsonAsync(HttpMethod method, string url, string? token)
    {
        HttpResponseMessage res = await SendAsync(method, url, token, null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task AssertProblemAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        Assert.Equal(status, res.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ApiFactory.ConnectionString) { Database = await DatabaseNameAsync() }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ApiFactory.ConnectionString) { Database = await DatabaseNameAsync() }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private Task<string> DatabaseNameAsync()
    {
        using IServiceScope scope = factory.Services.CreateScope();
        return Task.FromResult(scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetDbConnection().Database);
    }
}
