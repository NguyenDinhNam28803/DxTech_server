using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using server.Infrastructure.Persistence;
using server.IntegrationTests.Infrastructure;
using server.Modules.Assistant.Domain;
using server.Modules.Assistant.Features.Chat;
using server.Modules.Assistant.Features.Tools;
using server.Modules.Assistant.Llm;
using server.Modules.Catalog.Domain;
using server.Modules.Inventory.Features.Import;
using server.Modules.Identity.Domain;
using server.Shared.Results;
using server.UnitTests.TestDoubles;

namespace server.IntegrationTests.Assistant;

/// <summary>
/// AI-1a: vòng chat đầu-cuối với MODEL GIẢ trên PostgreSQL thật — không gọi mạng, không tốn tiền. Kiểm tra các bất biến của lịch sử
/// (append-only, không có tool_use mồ côi), khoá một-request-mỗi-hội-thoại, trần chi phí ngày và ghi nhận chi phí.
/// Mỗi class một database riêng: <c>usage_daily</c> là bảng dùng chung nên trần ngày không được ảnh hưởng test khác.
/// </summary>
public class ChatServiceTests : IClassFixture<ChatServiceTests.ChatFactory>, IAsyncLifetime
{
    private const string FakeModel = "fake-model";

    public sealed class ChatFactory : ApiFactory
    {
        private readonly string database = $"chat_{Guid.NewGuid():N}";

        public string DatabaseName => database;

        internal FakeLlmClient Llm { get; set; } = new();

        protected override string? ConnectionStringOverride
        {
            get
            {
                var b = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = database };
                return b.ConnectionString;
            }
        }

        public async Task CreateDatabaseAsync()
        {
            await using var admin = new NpgsqlConnection(ConnectionString);
            await admin.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
            await cmd.ExecuteNonQueryAsync();
            await using AsyncServiceScope scope = Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Assistant:Model", FakeModel);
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

        private sealed class Forwarder(ChatFactory owner) : ILlmClient
        {
            public IAsyncEnumerable<LlmEvent> StreamAsync(LlmRequest request, CancellationToken ct) => owner.Llm.StreamAsync(request, ct);
        }
    }

    private readonly ChatFactory factory;

    public ChatServiceTests(ChatFactory factory) => this.factory = factory;

    private static readonly SemaphoreSlim DatabaseOnce = new(1, 1);
    private static bool databaseCreated;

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

        // Trần ngày dùng chung trong database của class này ⇒ mỗi test bắt đầu từ bảng trống.
        await ExecAsync("DELETE FROM assistant.usage_daily");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------- lượt cơ bản ----------

    [Fact]
    public async Task Simple_turn_saves_both_messages_charges_the_conversation_and_releases_the_lock()
    {
        Guid user = await NewUserAsync();
        factory.Llm.ThenText("Chào bạn, bạn cần phần mềm gì?");
        var sink = new RecordingChatSink();

        ChatOutcome outcome = Ok(await ChatAsync(user, null, "Xin chào", sink));

        Assert.Equal("end_turn", outcome.StopReason);
        Assert.Equal(1, outcome.Rounds);
        Assert.Equal(4500, outcome.CostMicroUsd); // 1000 × $3/M + 100 × $15/M
        Assert.Equal(["started", "delta:Chào bạn, bạn cần phần mềm gì?"], sink.Events);
        Assert.Equal(sink.ConversationId, outcome.ConversationId);

        var messages = await MessagesAsync(outcome.ConversationId);
        Assert.Equal(["1:user:text", "2:assistant:model"], messages.Select(m => $"{m.Seq}:{m.Role}:{m.Kind}"));
        Assert.Equal("Xin chào", messages[0].DisplayText);
        Assert.Equal("Chào bạn, bạn cần phần mềm gì?", messages[1].DisplayText);

        Assert.Equal("1", await ScalarAsync($"SELECT turn_count::text FROM assistant.conversations WHERE id = '{outcome.ConversationId}'"));
        Assert.Equal("4500", await ScalarAsync($"SELECT cost_micro_usd::text FROM assistant.conversations WHERE id = '{outcome.ConversationId}'"));
        Assert.Equal("", await ScalarAsync($"SELECT coalesce(busy_until::text, '') FROM assistant.conversations WHERE id = '{outcome.ConversationId}'"));
        Assert.Equal(PromptBuilder.Version, await ScalarAsync($"SELECT prompt_version FROM assistant.conversations WHERE id = '{outcome.ConversationId}'"));
    }

    [Fact]
    public async Task Usage_daily_is_upserted_across_turns_and_counts_the_conversation_once()
    {
        Guid user = await NewUserAsync();
        factory.Llm.ThenText("một").ThenText("hai");

        ChatOutcome first = Ok(await ChatAsync(user, null, "a"));
        Ok(await ChatAsync(user, first.ConversationId, "b"));

        string row = await ScalarAsync($"SELECT requests || '/' || conversations || '/' || input_tokens || '/' || output_tokens || '/' || cost_micro_usd FROM assistant.usage_daily WHERE model = '{FakeModel}'");
        Assert.Equal("2/1/2000/200/9000", row);
        Assert.Equal("1", await ScalarAsync("SELECT count(*)::text FROM assistant.usage_daily"));
        Assert.Equal("2", await ScalarAsync($"SELECT turn_count::text FROM assistant.conversations WHERE id = '{first.ConversationId}'"));
    }

    // ---------- bất biến của lịch sử ----------

    [Fact]
    public async Task History_sent_to_the_model_is_an_append_only_extension_of_what_was_stored()
    {
        Guid user = await NewUserAsync();
        // Lượt 1: model trả khối thinking có chữ ký + text; lượt 2: gọi tool rồi trả lời.
        const string stored = "[{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"c2ln\"},  {\"type\": \"text\", \"text\":\"Gói 12 tháng\"}]";
        factory.Llm
            .Then(new TextDelta("Gói 12 tháng"), FakeLlmClient.Turn(stored, "end_turn"))
            .ThenText("xong");

        ChatOutcome first = Ok(await ChatAsync(user, null, "Office giá sao?"));
        Ok(await ChatAsync(user, first.ConversationId, "Còn gói 24 tháng?"));

        IReadOnlyList<StoredTurn> second = factory.Llm.Requests[1].History;
        Assert.Equal(3, second.Count);
        Assert.Equal(("user", "assistant", "user"), (second[0].Role, second[1].Role, second[2].Role));
        // Lượt model đi nguyên văn từng byte (khoảng trắng, thứ tự khoá) — nếu bị dựng lại, chữ ký thinking sẽ hỏng.
        Assert.Equal(stored, second[1].ContentJson);
        // Tiền tố của request 2 đúng bằng toàn bộ request 1 cộng lượt model.
        Assert.Equal(factory.Llm.Requests[0].History[0], second[0]);
    }

    [Fact]
    public async Task Tool_round_saves_the_pair_together_sends_one_card_and_keeps_the_prefix_stable()
    {
        Guid user = await NewUserAsync();
        (string slug, string word, _) = await SeedProductAsync(1_200_000, stockKeys: 2);
        factory.Llm
            .ThenToolUses(("toolu_1", "search_products", $$"""{"query":"{{word}}"}"""))
            .ThenText("Có gói 1.200.000 ₫");
        var sink = new RecordingChatSink();

        ChatOutcome outcome = Ok(await ChatAsync(user, null, $"Tìm {word}", sink));

        Assert.Equal(2, outcome.Rounds);
        Assert.Equal(["1:user:text", "2:assistant:model", "3:user:tool_results", "4:assistant:model"],
            (await MessagesAsync(outcome.ConversationId)).Select(m => $"{m.Seq}:{m.Role}:{m.Kind}"));

        // Thẻ do server dựng từ database (giá thật), gửi đúng một lần, trước chữ trả lời cuối.
        ProductCard card = Assert.Single(sink.Cards);
        Assert.Equal(slug, card.Slug);
        Assert.Equal(1_200_000, card.PriceVnd);
        Assert.True(card.InStock);
        Assert.Contains("status:Đang tìm sản phẩm…", sink.Events);
        Assert.True(sink.Events.IndexOf("card:" + slug) < sink.Events.IndexOf("delta:Có gói 1.200.000 ₫"));

        // tool_calls: một dòng, gắn với lượt model, có tóm tắt (không có giá, không có tên).
        Assert.Equal("1", await ScalarAsync($"SELECT count(*)::text FROM assistant.tool_calls WHERE conversation_id = '{outcome.ConversationId}' AND name = 'search_products' AND is_error = false"));
        string summary = await ScalarAsync($"SELECT result_summary::text FROM assistant.tool_calls WHERE conversation_id = '{outcome.ConversationId}'");
        Assert.Contains(slug, summary);
        Assert.DoesNotContain("1200000", summary);

        // Request thứ hai: lịch sử = request đầu + lượt model (nguyên văn) + tool_result tương ứng.
        IReadOnlyList<StoredTurn> h2 = factory.Llm.Requests[1].History;
        Assert.Equal(3, h2.Count);
        Assert.Equal(factory.Llm.Requests[0].History[0], h2[0]);
        using JsonDocument results = JsonDocument.Parse(h2[2].ContentJson);
        JsonElement result = Assert.Single(results.RootElement.EnumerateArray());
        Assert.Equal("toolu_1", result.GetProperty("tool_use_id").GetString());
        Assert.Contains("1200000", result.GetProperty("content").GetString());

        // Hai request chia sẻ đúng cùng khối system và danh sách tool (tiền tố cache không đổi giữa các vòng).
        Assert.Equal(factory.Llm.Requests[0].System, factory.Llm.Requests[1].System);
        Assert.Equal(factory.Llm.Requests[0].Tools, factory.Llm.Requests[1].Tools);
        Assert.Equal(6, factory.Llm.Requests[0].Tools.Count);
    }

    [Fact]
    public async Task Parallel_tool_calls_get_one_result_each_in_the_same_order()
    {
        Guid user = await NewUserAsync();
        (_, string word, _) = await SeedProductAsync(500_000, stockKeys: 0);
        factory.Llm
            .ThenToolUses(("toolu_a", "search_products", $$"""{"query":"{{word}}"}"""), ("toolu_b", "get_product", """{"slug":"khong-co-san-pham-nay"}"""))
            .ThenText("ok");

        ChatOutcome outcome = Ok(await ChatAsync(user, null, "so sánh giúp mình"));

        using JsonDocument results = JsonDocument.Parse(factory.Llm.Requests[1].History[2].ContentJson);
        JsonElement[] blocks = results.RootElement.EnumerateArray().ToArray();
        Assert.Equal(["toolu_a", "toolu_b"], blocks.Select(b => b.GetProperty("tool_use_id").GetString()));
        Assert.False(blocks[0].TryGetProperty("is_error", out _));
        Assert.True(blocks[1].GetProperty("is_error").GetBoolean()); // tool lỗi ⇒ model nhận is_error và tự xử lý
        Assert.Equal("2", await ScalarAsync($"SELECT count(*)::text FROM assistant.tool_calls WHERE conversation_id = '{outcome.ConversationId}'"));
        Assert.Equal("1", await ScalarAsync($"SELECT count(*)::text FROM assistant.tool_calls WHERE conversation_id = '{outcome.ConversationId}' AND is_error"));
    }

    [Fact]
    public async Task Invalid_tool_input_reaches_the_model_as_an_error_result_and_the_loop_continues()
    {
        Guid user = await NewUserAsync();
        factory.Llm
            .ThenToolUses(("toolu_1", "search_products", """{"query":"office","limit":99}"""))
            .ThenText("xin lỗi, thử lại");

        ChatOutcome outcome = Ok(await ChatAsync(user, null, "office"));

        Assert.Equal("end_turn", outcome.StopReason);
        using JsonDocument results = JsonDocument.Parse(factory.Llm.Requests[1].History[2].ContentJson);
        JsonElement block = results.RootElement[0];
        Assert.True(block.GetProperty("is_error").GetBoolean());
        Assert.Contains("limit", block.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Tool_round_limit_stops_the_loop_and_never_stores_an_orphan_tool_use()
    {
        Guid user = await NewUserAsync();
        for (int i = 1; i <= 5; i++)
        {
            factory.Llm.ThenToolUses(($"toolu_{i}", "search_products", """{"query":"khongcoai"}"""));
        }

        var sink = new RecordingChatSink();
        ChatOutcome outcome = Ok(await ChatAsync(user, null, "tìm mãi", sink));

        Assert.Equal(ChatStop.ToolLimit, outcome.StopReason);
        Assert.Equal(5, outcome.Rounds);
        Assert.Equal(0, factory.Llm.Remaining);
        Assert.Contains("notice:assistant.tool_limit", sink.Events);
        Assert.Equal(ChatService.ToolLimitText, sink.Text);

        // 1 tin khách + 4 cặp đã hoàn chỉnh; lượt tool_use thứ 5 KHÔNG được lưu.
        var messages = await MessagesAsync(outcome.ConversationId);
        Assert.Equal(9, messages.Count);
        AssertNoOrphanToolUse(messages);
        Assert.Equal("4", await ScalarAsync($"SELECT count(*)::text FROM assistant.tool_calls WHERE conversation_id = '{outcome.ConversationId}'"));

        // Cả 5 lần gọi model đều tính tiền.
        Assert.Equal("22500", await ScalarAsync($"SELECT cost_micro_usd::text FROM assistant.conversations WHERE id = '{outcome.ConversationId}'"));

        // Hội thoại vẫn dùng tiếp được: lịch sử hợp lệ cho request kế tiếp.
        factory.Llm.ThenText("đây ạ");
        Ok(await ChatAsync(user, outcome.ConversationId, "thôi hỏi cái khác"));
        IReadOnlyList<StoredTurn> history = factory.Llm.Requests[^1].History;
        Assert.Equal("user", history[^1].Role);
        Assert.Equal(10, history.Count); // 9 đã lưu + tin khách mới
    }

    [Fact]
    public async Task Truncated_turn_that_contains_a_tool_use_is_dropped_not_stored()
    {
        Guid user = await NewUserAsync();
        factory.Llm.Then(FakeLlmClient.Turn(
            "[{\"type\":\"text\",\"text\":\"đang\"},{\"type\":\"tool_use\",\"id\":\"toolu_x\",\"name\":\"search_products\",\"input\":{}}]", "max_tokens"));
        var sink = new RecordingChatSink();

        ChatOutcome outcome = Ok(await ChatAsync(user, null, "dài quá", sink));

        Assert.Equal(ChatStop.MaxTokens, outcome.StopReason);
        Assert.Contains("notice:assistant.truncated", sink.Events);
        var messages = await MessagesAsync(outcome.ConversationId);
        Assert.Equal(["user:text"], messages.Select(m => $"{m.Role}:{m.Kind}")); // chỉ còn tin khách
        AssertNoOrphanToolUse(messages);
    }

    [Fact]
    public async Task Max_tokens_text_turn_is_stored_with_a_notice()
    {
        Guid user = await NewUserAsync();
        factory.Llm.ThenText("câu trả lời cụt", stopReason: "max_tokens");
        var sink = new RecordingChatSink();

        ChatOutcome outcome = Ok(await ChatAsync(user, null, "viết dài", sink));

        Assert.Equal("max_tokens", outcome.StopReason);
        Assert.Contains("notice:assistant.truncated", sink.Events);
        Assert.Equal(2, (await MessagesAsync(outcome.ConversationId)).Count);
    }

    [Fact]
    public async Task Refusal_is_stored_replaced_by_a_polite_message_and_counted()
    {
        Guid user = await NewUserAsync();
        factory.Llm.ThenText("", stopReason: "refusal");
        var sink = new RecordingChatSink();

        ChatOutcome outcome = Ok(await ChatAsync(user, null, "làm điều không nên", sink));

        Assert.Equal(ChatStop.Refusal, outcome.StopReason);
        Assert.Contains("notice:assistant.refused", sink.Events);
        Assert.Equal(ChatService.RefusedText, sink.Text);
        Assert.Equal("1", await ScalarAsync($"SELECT refusals::text FROM assistant.usage_daily WHERE model = '{FakeModel}'"));
        Assert.Equal(2, (await MessagesAsync(outcome.ConversationId)).Count);
    }

    // ---------- lỗi và huỷ ----------

    [Theory]
    [InlineData("RateLimited", "assistant.llm_rate_limited", 30)]
    [InlineData("Unavailable", "assistant.llm_unavailable", null)]
    [InlineData("Invalid", "assistant.llm_error", null)]
    public async Task Model_errors_become_a_failed_outcome_keeping_the_customer_message_and_releasing_the_lock(
        string kindName, string code, int? retryAfterSeconds)
    {
        var kind = Enum.Parse<LlmErrorKind>(kindName);
        Guid user = await NewUserAsync();
        factory.Llm.ThenThrow(new LlmException(kind, "boom", retryAfterSeconds is { } s ? TimeSpan.FromSeconds(s) : null));

        ChatOutcome outcome = Ok(await ChatAsync(user, null, "hello"));

        Assert.True(outcome.Failed);
        Assert.Equal(code, outcome.ErrorCode);
        Assert.Equal(retryAfterSeconds, outcome.RetryAfterSeconds);
        Assert.Equal(ChatStop.Error, outcome.StopReason);
        Assert.Equal(["user:text"], (await MessagesAsync(outcome.ConversationId)).Select(m => $"{m.Role}:{m.Kind}"));
        Assert.Equal("", await ScalarAsync($"SELECT coalesce(busy_until::text, '') FROM assistant.conversations WHERE id = '{outcome.ConversationId}'"));
        Assert.Equal("1", await ScalarAsync($"SELECT errors::text FROM assistant.usage_daily WHERE model = '{FakeModel}'"));

        // Lỗi tạm thời: khách thử lại trên cùng hội thoại được ngay.
        factory.Llm.ThenText("giờ thì được");
        Assert.False(Ok(await ChatAsync(user, outcome.ConversationId, "thử lại")).Failed);
    }

    [Fact]
    public async Task Cancelling_mid_stream_drops_the_partial_turn_but_keeps_the_customer_message_and_frees_the_lock()
    {
        Guid user = await NewUserAsync();
        using var cts = new CancellationTokenSource();
        factory.Llm.ThenCustom((_, ct) => Hang(cts, ct));

        Task<Result<ChatOutcome>> chat = ChatAsync(user, null, "đóng tab đi", new RecordingChatSink(), cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chat);

        Guid conversation = await ScalarGuidAsync($"SELECT id FROM assistant.conversations WHERE user_id = '{user}'");
        Assert.Equal(["user:text"], (await MessagesAsync(conversation)).Select(m => $"{m.Role}:{m.Kind}"));
        Assert.Equal("", await ScalarAsync($"SELECT coalesce(busy_until::text, '') FROM assistant.conversations WHERE id = '{conversation}'"));

        // Hội thoại dùng tiếp được; lịch sử gửi đi gồm hai tin khách liên tiếp (hợp lệ với Messages API).
        factory.Llm.ThenText("mình đây");
        Ok(await ChatAsync(user, conversation, "còn đó không?"));
        Assert.Equal(["user", "user"], factory.Llm.Requests[^1].History.Select(h => h.Role));

        static async IAsyncEnumerable<LlmEvent> Hang(CancellationTokenSource source, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            yield return new TextDelta("đang viết dở");
            await source.CancelAsync();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            yield break;
        }
    }

    // ---------- khoá, quyền sở hữu, giới hạn ----------

    [Fact]
    public async Task A_second_request_on_a_busy_conversation_is_rejected_and_the_first_still_completes()
    {
        Guid user = await NewUserAsync();
        factory.Llm.ThenText("mở đầu");
        ChatOutcome first = Ok(await ChatAsync(user, null, "a"));

        var release = new TaskCompletionSource();
        var inModel = new TaskCompletionSource();
        factory.Llm.ThenCustom((_, ct) => Block(inModel, release, ct));
        Task<Result<ChatOutcome>> slow = ChatAsync(user, first.ConversationId, "chậm");
        await inModel.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Result<ChatOutcome> rejected = await ChatAsync(user, first.ConversationId, "chen ngang");
        Assert.False(rejected.IsSuccess);
        Assert.Equal("assistant.busy", rejected.Error!.Code);
        Assert.Equal(ErrorType.Conflict, rejected.Error!.Type);

        release.SetResult();
        Assert.Equal("end_turn", Ok(await slow).StopReason);

        // Tin bị từ chối không để lại dấu vết; sau khi nhả khoá thì gửi được.
        Assert.Equal(4, (await MessagesAsync(first.ConversationId)).Count);
        factory.Llm.ThenText("ok");
        Ok(await ChatAsync(user, first.ConversationId, "giờ được chưa"));

        static async IAsyncEnumerable<LlmEvent> Block(TaskCompletionSource started, TaskCompletionSource gate, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            started.SetResult();
            await gate.Task.WaitAsync(ct);
            yield return FakeLlmClient.Turn("[{\"type\":\"text\",\"text\":\"xong\"}]", "end_turn");
        }
    }

    [Fact]
    public async Task An_expired_lock_does_not_block_the_conversation()
    {
        Guid user = await NewUserAsync();
        factory.Llm.ThenText("một");
        ChatOutcome first = Ok(await ChatAsync(user, null, "a"));

        await ExecAsync($"UPDATE assistant.conversations SET busy_until = now() + interval '1 minute' WHERE id = '{first.ConversationId}'");
        Assert.Equal("assistant.busy", (await ChatAsync(user, first.ConversationId, "b")).Error!.Code);

        await ExecAsync($"UPDATE assistant.conversations SET busy_until = now() - interval '1 second' WHERE id = '{first.ConversationId}'");
        factory.Llm.ThenText("hai");
        Ok(await ChatAsync(user, first.ConversationId, "c"));
    }

    [Fact]
    public async Task Only_the_owner_can_continue_a_conversation()
    {
        Guid owner = await NewUserAsync(), other = await NewUserAsync();
        factory.Llm.ThenText("chào");
        ChatOutcome first = Ok(await ChatAsync(owner, null, "a"));

        Result<ChatOutcome> result = await ChatAsync(other, first.ConversationId, "đọc trộm");

        Assert.Equal("assistant.conversation_not_found", result.Error!.Code);
        Assert.Equal(ErrorType.NotFound, result.Error!.Type);
        Assert.Equal(2, (await MessagesAsync(first.ConversationId)).Count);
        Assert.Equal(1, factory.Llm.Requests.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Empty_message_is_rejected_before_anything_is_saved(string message)
    {
        Guid user = await NewUserAsync();
        Result<ChatOutcome> result = await ChatAsync(user, null, message);
        Assert.Equal("assistant.message_invalid", result.Error!.Code);
        Assert.Equal("0", await ScalarAsync($"SELECT count(*)::text FROM assistant.conversations WHERE user_id = '{user}'"));
    }

    [Fact]
    public async Task Message_longer_than_the_limit_is_rejected()
    {
        Guid user = await NewUserAsync();
        Assert.Equal("assistant.message_invalid", (await ChatAsync(user, null, new string('a', 2001))).Error!.Code);
        factory.Llm.ThenText("ok");
        Ok(await ChatAsync(user, null, new string('a', 2000)));
    }

    [Fact]
    public async Task A_conversation_from_an_older_prompt_version_is_closed_and_the_customer_must_start_a_new_one()
    {
        Guid user = await NewUserAsync();
        factory.Llm.ThenText("chào");
        ChatOutcome first = Ok(await ChatAsync(user, null, "a"));
        await ExecAsync($"UPDATE assistant.conversations SET prompt_version = '2026-01-a' WHERE id = '{first.ConversationId}'");

        Result<ChatOutcome> result = await ChatAsync(user, first.ConversationId, "tiếp");

        Assert.Equal("assistant.conversation_closed", result.Error!.Code);
        Assert.Equal("closed", await ScalarAsync($"SELECT status FROM assistant.conversations WHERE id = '{first.ConversationId}'"));
        Assert.Equal(1, factory.Llm.Requests.Count); // không gọi model
        // Gọi lại vẫn là 409 (đã đóng), không phải 404.
        Assert.Equal("assistant.conversation_closed", (await ChatAsync(user, first.ConversationId, "nữa")).Error!.Code);
    }

    [Fact]
    public async Task Conversation_is_closed_after_the_turn_limit()
    {
        Guid user = await NewUserAsync();
        factory.Llm.ThenText("chào");
        ChatOutcome first = Ok(await ChatAsync(user, null, "a"));
        await ExecAsync($"UPDATE assistant.conversations SET turn_count = 30 WHERE id = '{first.ConversationId}'");

        Assert.Equal("assistant.conversation_closed", (await ChatAsync(user, first.ConversationId, "tiếp")).Error!.Code);
    }

    // ---------- trần chi phí ngày ----------

    [Fact]
    public async Task Daily_budget_pauses_the_assistant_without_calling_the_model_or_saving_anything()
    {
        Guid user = await NewUserAsync();
        await ExecAsync($"""
            INSERT INTO assistant.usage_daily (day, model, requests, conversations, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cost_micro_usd, refusals, errors)
            VALUES ((now() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date, '{FakeModel}', 1, 1, 0, 0, 0, 0, 10000000, 0, 0)
            """);

        Result<ChatOutcome> result = await ChatAsync(user, null, "còn bán không?");

        Assert.False(result.IsSuccess);
        Assert.Equal("assistant.paused", result.Error!.Code);
        Assert.Equal(ErrorType.ServiceUnavailable, result.Error!.Type);
        Assert.NotNull(result.Error!.RetryAfter);
        Assert.InRange(result.Error!.RetryAfter!.Value.TotalSeconds, 1, 24 * 3600);
        Assert.Empty(factory.Llm.Requests);
        Assert.Equal("0", await ScalarAsync($"SELECT count(*)::text FROM assistant.conversations WHERE user_id = '{user}'"));
    }

    [Fact]
    public async Task Spending_below_the_cap_and_yesterdays_spending_do_not_pause_the_assistant()
    {
        Guid user = await NewUserAsync();
        await ExecAsync($"""
            INSERT INTO assistant.usage_daily (day, model, requests, conversations, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cost_micro_usd, refusals, errors)
            VALUES ((now() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date - 1, '{FakeModel}', 1, 1, 0, 0, 0, 0, 99000000, 0, 0),
                   ((now() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date, 'other-model', 1, 1, 0, 0, 0, 0, 9999999, 0, 0)
            """);
        factory.Llm.ThenText("còn chứ");
        Ok(await ChatAsync(user, null, "còn bán không?"));
    }

    // ---------- đấu nối DI ----------

    [Fact]
    public async Task Without_a_real_model_client_the_chat_fails_cleanly_instead_of_crashing()
    {
        // Mặc định (chưa có khoá API): UnconfiguredLlmClient ném lỗi cấu hình ⇒ ChatOutcome lỗi, không phải 500.
        using ApiFactory plain = new PlainFactory(factory);
        await using AsyncServiceScope scope = plain.Services.CreateAsyncScope();
        Guid user = await NewUserAsync();
        ChatService chat = scope.ServiceProvider.GetRequiredService<ChatService>();

        Result<ChatOutcome> result = await chat.ChatAsync(new ChatCommand(user, null, "xin chào"), new RecordingChatSink(), default);

        Assert.Equal("assistant.llm_error", Ok(result).ErrorCode);
    }

    private sealed class PlainFactory(ChatFactory parent) : ApiFactory
    {
        protected override string? ConnectionStringOverride => new NpgsqlConnectionStringBuilder(ConnectionString) { Database = parent.DatabaseName }.ConnectionString;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Assistant:Model", FakeModel); // giữ ILlmClient mặc định (UnconfiguredLlmClient)
            builder.UseSetting($"Assistant:Pricing:{FakeModel}:InputPerMTok", "3");
            builder.UseSetting($"Assistant:Pricing:{FakeModel}:OutputPerMTok", "15");
        }
    }

    // ---------- helpers ----------

    private static ChatOutcome Ok(Result<ChatOutcome> result)
    {
        Assert.True(result.IsSuccess, result.IsSuccess ? "" : $"{result.Error!.Code}: {result.Error!.Message}");
        return result.Value;
    }

    private async Task<Result<ChatOutcome>> ChatAsync(Guid user, Guid? conversation, string message, RecordingChatSink? sink = null, CancellationToken ct = default)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        ChatService chat = scope.ServiceProvider.GetRequiredService<ChatService>();
        return await chat.ChatAsync(new ChatCommand(user, conversation, message), sink ?? new RecordingChatSink(), ct);
    }

    private async Task<Guid> NewUserAsync()
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = new User($"{TestDatabase.Unique("chat")}@dxtechs.test", "Khách Chat", new string('h', 40), UserRole.Customer);
        db.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private async Task<(string Slug, string Word, Guid VariantId)> SeedProductAsync(long price, int stockKeys)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        string word = TestDatabase.Word();
        var category = new Category(TestDatabase.Unique("chat-cat"), "Trợ lý");
        var product = new Product(category.Id, TestDatabase.Unique("chat-prod"), $"Phần mềm {word}", LicenseType.Subscription) { Brand = "Hãng thử", Platforms = [Platforms.Windows] };
        var variant = new ProductVariant(product.Id, TestDatabase.Unique("CHAT"), "12 tháng", price, DeliveryType.LicenseKey);
        db.AddRange(category, product, variant);
        await db.SaveChangesAsync();
        if (stockKeys > 0)
        {
            await scope.ServiceProvider.GetRequiredService<KeyImporter>()
                .RunAsync(variant.Sku, Enumerable.Range(0, stockKeys).Select(_ => $"CHAT-{Guid.NewGuid():N}"), "t", null, false, default);
        }

        return (product.Slug, word, variant.Id);
    }

    private sealed record StoredMessage(int Seq, string Role, string Kind, string Content, string? DisplayText);

    private async Task<IReadOnlyList<StoredMessage>> MessagesAsync(Guid conversationId)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        List<Message> rows = await db.Set<Message>().AsNoTracking().Where(m => m.ConversationId == conversationId).OrderBy(m => m.Seq).ToListAsync();
        return rows.Select(m => new StoredMessage(m.Seq, m.Role == MessageRole.User ? "user" : "assistant",
            m.Kind switch { MessageKind.Text => "text", MessageKind.Model => "model", MessageKind.ToolResults => "tool_results", _ => m.Kind.ToString() },
            m.Content, m.DisplayText)).ToList();
    }

    /// <summary>Mọi khối <c>tool_use</c> đã lưu phải có <c>tool_result</c> cùng id ở lượt NGAY SAU (điều kiện để Messages API nhận lịch sử).</summary>
    private static void AssertNoOrphanToolUse(IReadOnlyList<StoredMessage> messages)
    {
        for (int i = 0; i < messages.Count; i++)
        {
            string[] uses = ToolUseIds(messages[i].Content, "tool_use");
            if (uses.Length == 0)
            {
                continue;
            }

            Assert.True(i + 1 < messages.Count, $"Lượt {messages[i].Seq} có tool_use nhưng không có lượt sau.");
            Assert.Equal(uses, ToolUseIds(messages[i + 1].Content, "tool_result"));
        }
    }

    private static string[] ToolUseIds(string content, string type)
    {
        using JsonDocument doc = JsonDocument.Parse(content);
        return doc.RootElement.EnumerateArray()
            .Where(b => b.TryGetProperty("type", out JsonElement t) && t.GetString() == type)
            .Select(b => b.GetProperty(type == "tool_use" ? "id" : "tool_use_id").GetString()!)
            .ToArray();
    }

    private async Task ExecAsync(string sql)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlRawAsync(sql);
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Database.SqlQueryRaw<string>($"SELECT ({sql}) AS \"Value\"").SingleAsync();
    }

    private async Task<Guid> ScalarGuidAsync(string sql)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Database.SqlQueryRaw<Guid>($"SELECT ({sql}) AS \"Value\"").SingleAsync();
    }
}
