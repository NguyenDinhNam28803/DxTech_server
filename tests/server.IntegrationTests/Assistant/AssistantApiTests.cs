using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using server.Infrastructure.Persistence;
using server.IntegrationTests.Infrastructure;
using server.Modules.Assistant.Domain;
using server.Modules.Assistant.Features.Chat;
using server.Modules.Assistant.Jobs;
using server.Modules.Assistant.Llm;
using server.Modules.Identity.Domain;

namespace server.IntegrationTests.Assistant;

/// <summary>
/// Kiểm thử tích hợp end-to-end cho module Assistant (ADR-016): HTTP SSE thực tế, vòng lặp tool với <see cref="FakeLlmClient"/>,
/// lưu lịch sử append-only, quyền sở hữu hội thoại, feedback 👍/👎, trần chi phí ngày (503), đóng hội thoại (409),
/// API quản trị AI-P và job dọn hội thoại của tài khoản <c>disabled</c>.
/// </summary>
public class AssistantApiTests(ApiFactory baseFactory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private const string Password = "Ngựa vằn chạy 42 vòng";

    public Task InitializeAsync() => TestDatabase.EnsureMigratedAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Status_is_disabled_by_default_and_chat_returns_404()
    {
        HttpClient anon = baseFactory.CreateClient();
        using JsonDocument status = JsonDocument.Parse(await anon.GetStringAsync("/api/assistant/status"));
        Assert.False(status.RootElement.GetProperty("enabled").GetBoolean());

        string token = await RegisterAndLoginAsync(baseFactory, "customer");
        HttpClient authed = WithBearer(baseFactory.CreateClient(), token);
        HttpResponseMessage res = await authed.PostAsJsonAsync("/api/assistant/chat", new { message = "Xin chào" });
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Chat_streams_sse_executes_tool_loop_persists_append_only_and_supports_feedback_and_admin()
    {
        var fakeLlm = new FakeLlmClient(
        [
            // Vòng 1: model gọi handoff_to_human
            [
                new ToolUseStarted("toolu_01", "handoff_to_human"),
                new TurnCompleted(
                    RawContentJson: """[{"type":"thinking","thinking":"need staff","signature":"sig1"},{"type":"tool_use","id":"toolu_01","name":"handoff_to_human","input":{"summary":"Khách cần báo giá 50 bản quyền Office"}}]""",
                    DisplayText: "",
                    StopReason: "tool_use",
                    Model: "fake-opus",
                    Usage: new LlmUsage(500, 80, 0, 400),
                    FirstTokenMs: 40,
                    DurationMs: 120,
                    ToolUses: [new LlmToolUseCall("toolu_01", "handoff_to_human", """{"summary":"Khách cần báo giá 50 bản quyền Office"}""")]),
            ],
            // Vòng 2: model trả lời sau khi nhận tool_result
            [
                new TextDelta("Mình đã chuyển "),
                new TextDelta("thông tin để nhân viên hỗ trợ bạn."),
                new TurnCompleted(
                    RawContentJson: """[{"type":"text","text":"Mình đã chuyển thông tin để nhân viên hỗ trợ bạn."}]""",
                    DisplayText: "Mình đã chuyển thông tin để nhân viên hỗ trợ bạn.",
                    StopReason: "end_turn",
                    Model: "fake-opus",
                    Usage: new LlmUsage(200, 40, 500, 0),
                    FirstTokenMs: 30,
                    DurationMs: 90,
                    ToolUses: []),
            ],
        ]);

        using var factory = CreateAssistantFactory(fakeLlm, allowedRoles: []);
        string user1Token = await RegisterAndLoginAsync(factory, "customer");
        string user2Token = await RegisterAndLoginAsync(factory, "customer");
        string adminToken = await RegisterAndLoginAsync(factory, "admin");

        // 1. Status công khai trả enabled = true, requiresLogin = true.
        using (JsonDocument status = JsonDocument.Parse(await factory.CreateClient().GetStringAsync("/api/assistant/status")))
        {
            Assert.True(status.RootElement.GetProperty("enabled").GetBoolean());
            Assert.True(status.RootElement.GetProperty("requiresLogin").GetBoolean());
        }

        // 2. Chưa đăng nhập gọi chat ⇒ 401.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await factory.CreateClient().PostAsJsonAsync("/api/assistant/chat", new { message = "Hi" })).StatusCode);

        // 3. Gửi chat SSE và kiểm tra đầy đủ các sự kiện.
        HttpClient c1 = WithBearer(factory.CreateClient(), user1Token);
        HttpResponseMessage chatResp = await c1.PostAsJsonAsync("/api/assistant/chat",
            new { conversationId = (Guid?)null, message = "Cần báo giá 50 bản quyền Office cho công ty" });
        Assert.Equal(HttpStatusCode.OK, chatResp.StatusCode);
        Assert.Equal("text/event-stream", chatResp.Content.Headers.ContentType?.MediaType);

        string sseBody = await chatResp.Content.ReadAsStringAsync();
        List<(string Event, JsonElement Data)> events = ParseSse(sseBody);
        Assert.Contains(events, e => e.Event == "meta");
        Assert.Contains(events, e => e.Event == "status");
        Assert.Contains(events, e => e.Event == "handoff" && e.Data.GetProperty("summary").GetString()!.Contains("50 bản quyền"));
        Assert.Contains(events, e => e.Event == "delta" && e.Data.GetProperty("text").GetString() == "Mình đã chuyển ");
        Assert.Contains(events, e => e.Event == "done");

        Guid conversationId = events.First(e => e.Event == "meta").Data.GetProperty("conversationId").GetGuid();
        Guid assistantMsgId = events.First(e => e.Event == "done").Data.GetProperty("messageId").GetGuid();

        // 4. Kiểm tra tiền tố lịch sử gửi lên LLM là append-only (lượt 2 chứa nguyên lượt 1).
        Assert.Equal(2, fakeLlm.RecordedRequests.Count);
        Assert.Equal(1, fakeLlm.RecordedRequests[0].History.Count);
        Assert.Equal(3, fakeLlm.RecordedRequests[1].History.Count);
        Assert.Equal(fakeLlm.RecordedRequests[0].History[0], fakeLlm.RecordedRequests[1].History[0]);
        Assert.Contains("\"signature\":\"sig1\"", fakeLlm.RecordedRequests[1].History[1].RawContentJson);

        // 5. Lịch sử hội thoại: chủ sở hữu xem được (200), user khác bị chặn (404).
        HttpResponseMessage ownHist = await c1.GetAsync($"/api/assistant/conversations/{conversationId}");
        Assert.Equal(HttpStatusCode.OK, ownHist.StatusCode);
        HttpClient c2 = WithBearer(factory.CreateClient(), user2Token);
        Assert.Equal(HttpStatusCode.NotFound, (await c2.GetAsync($"/api/assistant/conversations/{conversationId}")).StatusCode);

        // 6. Feedback 👍 rồi đổi sang 👎 kèm lý do.
        Assert.Equal(HttpStatusCode.NoContent,
            (await c1.PostAsJsonAsync($"/api/assistant/messages/{assistantMsgId}/feedback", new { rating = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await c1.PostAsJsonAsync($"/api/assistant/messages/{assistantMsgId}/feedback", new { rating = -1, reason = "Cần chi tiết hơn" })).StatusCode);

        // 7. Admin API: customer bị 403; admin xem được danh sách lọc 👎, chi tiết tool_calls và usage_daily.
        Assert.Equal(HttpStatusCode.Forbidden, (await c1.GetAsync("/api/admin/assistant/conversations")).StatusCode);
        HttpClient adminClient = WithBearer(factory.CreateClient(), adminToken);
        using (JsonDocument disliked = JsonDocument.Parse(await adminClient.GetStringAsync("/api/admin/assistant/conversations?onlyDisliked=true")))
        {
            Assert.Contains(disliked.RootElement.EnumerateArray(), x => x.GetProperty("id").GetGuid() == conversationId);
        }

        using (JsonDocument detail = JsonDocument.Parse(await adminClient.GetStringAsync($"/api/admin/assistant/conversations/{conversationId}")))
        {
            Assert.Equal("handed_off", detail.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, detail.RootElement.GetProperty("toolCalls").GetArrayLength());
        }

        using (JsonDocument usage = JsonDocument.Parse(await adminClient.GetStringAsync("/api/admin/assistant/usage?days=7")))
        {
            Assert.True(usage.RootElement.GetProperty("days").GetArrayLength() >= 1);
        }
    }

    [Fact]
    public async Task Chat_returns_409_when_prompt_version_mismatches_and_503_when_budget_exceeded()
    {
        var fakeLlm = new FakeLlmClient([]);
        using var factory = CreateAssistantFactory(fakeLlm, allowedRoles: [], dailyBudgetUsd: 1m);
        (string token, Guid userId) = await RegisterAndLoginWithIdAsync(factory, "customer");
        HttpClient client = WithBearer(factory.CreateClient(), token);

        // Tạo hội thoại với prompt_version cũ ⇒ 409 assistant.conversation_closed.
        Guid oldConvId;
        await using (AppDbContext db = TestDatabase.CreateContext())
        {
            var conv = new Conversation(userId, "old-version", "fake-opus", DateTimeOffset.UtcNow);
            db.Add(conv);
            await db.SaveChangesAsync();
            oldConvId = conv.Id;
        }

        HttpResponseMessage closedResp = await client.PostAsJsonAsync("/api/assistant/chat",
            new { conversationId = oldConvId, message = "Tiếp tục" });
        Assert.Equal(HttpStatusCode.Conflict, closedResp.StatusCode);
        Assert.Contains("assistant.conversation_closed", await closedResp.Content.ReadAsStringAsync());

        // Chạm trần chi phí ngày ⇒ 503 assistant.paused.
        DateOnly todayVn = ChatService.GetVietnamDate(DateTimeOffset.UtcNow);
        await using (AppDbContext db = TestDatabase.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO assistant.usage_daily
                    (day, model, requests, conversations, input_tokens, output_tokens,
                     cache_read_tokens, cache_write_tokens, cost_micro_usd, refusals, errors)
                VALUES ({todayVn}, 'budget-test-model', 1, 1, 0, 0, 0, 0, 2000000, 0, 0)
                ON CONFLICT (day, model) DO UPDATE SET cost_micro_usd = 2000000
                """);
        }

        try
        {
            HttpResponseMessage pausedResp = await client.PostAsJsonAsync("/api/assistant/chat",
                new { conversationId = (Guid?)null, message = "Hỏi mới" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, pausedResp.StatusCode);
            Assert.Contains("assistant.paused", await pausedResp.Content.ReadAsStringAsync());
        }
        finally
        {
            await using AppDbContext db = TestDatabase.CreateContext();
            await db.Database.ExecuteSqlAsync($"DELETE FROM assistant.usage_daily WHERE model = 'budget-test-model'");
        }
    }

    [Fact]
    public async Task Retention_deletes_conversations_of_disabled_users_and_keeps_active_users()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid disabledUserId;
        Guid activeUserId;
        Guid disabledConvId;
        Guid activeConvId;

        await using (AppDbContext db = TestDatabase.CreateContext())
        {
            var disabledUser = new User($"dis-{TestDatabase.Unique("u")}@dxtechs.test", "Disabled User", new string('h', 40), UserRole.Customer)
            {
                Status = UserStatus.Disabled,
            };
            var activeUser = new User($"act-{TestDatabase.Unique("u")}@dxtechs.test", "Active User", new string('h', 40), UserRole.Customer);
            db.AddRange(disabledUser, activeUser);
            await db.SaveChangesAsync();

            disabledUserId = disabledUser.Id;
            activeUserId = activeUser.Id;

            var c1 = new Conversation(disabledUserId, PromptBuilder.Version, "fake-opus", now);
            var c2 = new Conversation(activeUserId, PromptBuilder.Version, "fake-opus", now);
            db.AddRange(c1, c2);
            await db.SaveChangesAsync();

            disabledConvId = c1.Id;
            activeConvId = c2.Id;
        }

        AssistantRetention job = baseFactory.Services.GetRequiredService<AssistantRetention>();
        await job.RunOnceAsync(CancellationToken.None);

        await using (AppDbContext db = TestDatabase.CreateContext())
        {
            Assert.False(await db.Set<Conversation>().AnyAsync(c => c.Id == disabledConvId));
            Assert.True(await db.Set<Conversation>().AnyAsync(c => c.Id == activeConvId));
        }
    }

    private WebApplicationFactoryWithFakeLlm CreateAssistantFactory(
        FakeLlmClient fakeLlm,
        string[] allowedRoles,
        decimal dailyBudgetUsd = 100m)
        => new(fakeLlm, allowedRoles, dailyBudgetUsd);

    private static HttpClient WithBearer(HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<string> RegisterAndLoginAsync(ApiFactory factory, string role)
        => (await RegisterAndLoginWithIdAsync(factory, role)).Token;

    private static async Task<(string Token, Guid UserId)> RegisterAndLoginWithIdAsync(ApiFactory factory, string role)
    {
        string email = $"{role}-{TestDatabase.Unique("ai")}@dxtechs.test";
        HttpClient c = factory.CreateClient();
        HttpResponseMessage reg = await c.PostAsJsonAsync("/api/auth/register", new { email, password = Password, fullName = "Test User" });
        reg.EnsureSuccessStatusCode();
        using JsonDocument regDoc = JsonDocument.Parse(await reg.Content.ReadAsStringAsync());
        Guid userId = regDoc.RootElement.GetProperty("user").GetProperty("id").GetGuid();

        if (role != "customer")
        {
            await using AppDbContext db = TestDatabase.CreateContext();
            await db.Database.ExecuteSqlAsync($"UPDATE identity.users SET role = {role} WHERE id = {userId}");
        }

        HttpResponseMessage login = await c.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        using JsonDocument loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return (loginDoc.RootElement.GetProperty("accessToken").GetString()!, userId);
    }

    private static List<(string Event, JsonElement Data)> ParseSse(string raw)
    {
        var result = new List<(string, JsonElement)>();
        string normalized = raw.Replace("\r\n", "\n");
        foreach (string frame in normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string? ev = null;
            var dataLines = new List<string>();
            foreach (string line in frame.Split('\n'))
            {
                if (line.StartsWith(':')) continue;
                if (line.StartsWith("event:", StringComparison.Ordinal)) ev = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal)) dataLines.Add(line[5..].TrimStart());
            }

            if (ev is not null && dataLines.Count > 0)
            {
                using var doc = JsonDocument.Parse(string.Join('\n', dataLines));
                result.Add((ev, doc.RootElement.Clone()));
            }
        }

        return result;
    }

    private sealed class WebApplicationFactoryWithFakeLlm(
        FakeLlmClient fakeLlm,
        string[] allowedRoles,
        decimal dailyBudgetUsd) : ApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Assistant:Enabled", "true");
            builder.UseSetting("Assistant:Model", "fake-opus");
            builder.UseSetting("Assistant:ApiKey", "test-only-key");
            builder.UseSetting("Assistant:DailyBudgetUsd", dailyBudgetUsd.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Assistant:Pricing:fake-opus:InputPerMTok", "15");
            builder.UseSetting("Assistant:Pricing:fake-opus:OutputPerMTok", "75");
            builder.UseSetting("Assistant:Pricing:fake-opus:CacheReadPerMTok", "1.5");
            builder.UseSetting("Assistant:Pricing:fake-opus:CacheWritePerMTok", "18.75");

            for (int i = 0; i < allowedRoles.Length; i++)
            {
                builder.UseSetting($"Assistant:AllowedRoles:{i}", allowedRoles[i]);
            }

            if (allowedRoles.Length == 0)
            {
                builder.UseSetting("Assistant:AllowedRoles:0", "");
                builder.UseSetting("Assistant:AllowedRoles:1", "");
            }

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ILlmClient>();
                services.AddSingleton<ILlmClient>(fakeLlm);
            });
        }
    }

    private sealed class FakeLlmClient(IReadOnlyList<IReadOnlyList<LlmEvent>> script) : ILlmClient
    {
        private int _index;

        public List<LlmRequest> RecordedRequests { get; } = [];

        public async IAsyncEnumerable<LlmEvent> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            RecordedRequests.Add(request);
            IReadOnlyList<LlmEvent> turn = _index < script.Count ? script[_index++] : [];
            foreach (LlmEvent ev in turn)
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                yield return ev;
            }
        }
    }
}
