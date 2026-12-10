using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using server.Infrastructure.Persistence;
using server.IntegrationTests.Infrastructure;
using server.Modules.Assistant.Domain;
using server.Modules.Assistant.Features;
using server.Modules.Assistant.Jobs;
using server.Modules.Identity.Domain;

namespace server.IntegrationTests.Assistant;

/// <summary>AI-0c (ADR-016): schema <c>assistant</c> trên PostgreSQL thật — lưu nguyên văn, CHECK, xoá theo hạn.</summary>
public class AssistantSchemaTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    public Task InitializeAsync() => TestDatabase.EnsureMigratedAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// Khối model trả về có thứ tự khoá, khoảng trắng, ký tự unicode riêng. Đọc lại phải ra ĐÚNG từng byte — đây là lý do cột
    /// là <c>json</c> (jsonb sẽ sắp lại khoá và bỏ khoảng trắng).
    /// </summary>
    [Fact]
    public async Task Message_content_round_trips_byte_for_byte()
    {
        const string raw = "[{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"c2lnIQ==\"},  " +
                           "{\"type\": \"text\", \"text\": \"Gói 12 tháng: 1.090.000 ₫ \\u2014 còn hàng\", \"citations\": null}]";
        (Guid conversationId, _) = await NewConversationAsync();
        Guid messageId;
        await using (AppDbContext db = TestDatabase.CreateContext())
        {
            var message = new Message(conversationId, 1, MessageRole.Assistant, MessageKind.Model, raw, "Gói 12 tháng", DateTimeOffset.UtcNow)
            {
                Model = "model-under-test",
                StopReason = "end_turn",
                InputTokens = 1200,
                OutputTokens = 80,
                CacheReadTokens = 1000,
            };
            db.Add(message);
            await db.SaveChangesAsync();
            messageId = message.Id;
        }

        await using (AppDbContext db = TestDatabase.CreateContext())
        {
            string stored = await db.Set<Message>().Where(m => m.Id == messageId).Select(m => m.Content).SingleAsync();
            Assert.Equal(raw, stored);
        }

        Assert.Equal(raw, await ScalarAsync($"SELECT content::text FROM assistant.messages WHERE id = '{messageId}'"));
    }

    [Theory]
    [InlineData("assistant", "text")]          // model không gửi lượt 'text' của khách
    [InlineData("assistant", "tool_results")]
    [InlineData("user", "model")]
    public async Task Database_rejects_invalid_role_kind_pairs(string role, string kind)
    {
        (Guid conversationId, _) = await NewConversationAsync();
        var ex = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync($"""
            INSERT INTO assistant.messages (id, conversation_id, seq, role, kind, content, created_at)
            VALUES (gen_random_uuid(), '{conversationId}', 1, '{role}', '{kind}', '[]', now())
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, ex.SqlState);
    }

    [Fact]
    public async Task Database_rejects_non_array_content_and_duplicate_seq()
    {
        (Guid conversationId, _) = await NewConversationAsync();
        var notArray = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync($$"""
            INSERT INTO assistant.messages (id, conversation_id, seq, role, kind, content, created_at)
            VALUES (gen_random_uuid(), '{{conversationId}}', 1, 'user', 'text', '{"type":"text"}', now())
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, notArray.SqlState);

        string insert = $"""
            INSERT INTO assistant.messages (id, conversation_id, seq, role, kind, content, created_at)
            VALUES (gen_random_uuid(), '{conversationId}', 1, 'user', 'text', '[]', now())
            """;
        await ExecAsync(insert);
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(insert));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
    }

    /// <summary>
    /// Job xoá theo hạn: hội thoại cũ bị xoá kèm messages/tool_calls/feedback (CASCADE); hội thoại còn mới giữ nguyên;
    /// usage_daily (số tổng hợp) không bị đụng tới.
    /// </summary>
    [Fact]
    public async Task Retention_deletes_old_conversations_with_their_children_and_keeps_recent_ones()
    {
        (Guid oldId, _) = await NewConversationAsync();
        (Guid recentId, _) = await NewConversationAsync();
        await SeedChildrenAsync(oldId);
        await SeedChildrenAsync(recentId);
        string model = TestDatabase.Unique("usage-model");
        await ExecAsync($"INSERT INTO assistant.usage_daily (day, model, requests, conversations, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cost_micro_usd, refusals, errors) VALUES ('2026-01-01', '{model}', 3, 1, 10, 10, 0, 0, 42, 0, 0)");
        await ExecAsync($"UPDATE assistant.conversations SET last_message_at = now() - interval '91 days' WHERE id = '{oldId}'");
        await ExecAsync($"UPDATE assistant.conversations SET last_message_at = now() - interval '89 days' WHERE id = '{recentId}'");

        int deleted = await factory.Services.GetRequiredService<AssistantRetention>().RunOnceAsync(CancellationToken.None);

        Assert.True(deleted >= 1);
        foreach (string table in new[] { "conversations", "messages", "tool_calls", "feedback" })
        {
            string column = table == "conversations" ? "id" : "conversation_id";
            Assert.Equal("0", await ScalarAsync($"SELECT count(*)::text FROM assistant.{table} WHERE {column} = '{oldId}'"));
            Assert.Equal(table is "messages" ? "2" : "1",
                await ScalarAsync($"SELECT count(*)::text FROM assistant.{table} WHERE {column} = '{recentId}'"));
        }

        Assert.Equal("42", await ScalarAsync($"SELECT cost_micro_usd::text FROM assistant.usage_daily WHERE model = '{model}'"));
    }

    /// <summary>Hội thoại là dữ liệu cá nhân: tài khoản bị xoá cứng thì hội thoại đi theo, không chặn việc xoá.</summary>
    [Fact]
    public async Task Deleting_the_user_deletes_their_conversations()
    {
        (Guid conversationId, Guid userId) = await NewConversationAsync();
        await SeedChildrenAsync(conversationId);

        await ExecAsync($"DELETE FROM identity.users WHERE id = '{userId}'");

        Assert.Equal("0", await ScalarAsync($"SELECT count(*)::text FROM assistant.messages WHERE conversation_id = '{conversationId}'"));
    }

    /// <summary>
    /// Tài khoản <c>disabled</c> (ẩn danh hoá, NĐ 13) không bị xoá cứng nên CASCADE không chạy — job phải xoá hội thoại của họ dù
    /// còn rất mới, kèm messages/tool_calls/feedback; hội thoại của tài khoản <c>active</c> và <c>locked</c> (admin khoá, chưa xoá
    /// dữ liệu) giữ nguyên. Lô = 2 để ép đi qua nhiều trang keyset (5 chủ hội thoại bị xoá + 3 người khác xen kẽ trong DB dùng chung).
    /// </summary>
    [Fact]
    public async Task Retention_deletes_conversations_of_disabled_accounts_only_and_pages_through_owners()
    {
        var disabled = new List<(Guid ConversationId, Guid UserId)>();
        for (int i = 0; i < 5; i++)
        {
            (Guid c, Guid u) = await NewConversationAsync();
            await SeedChildrenAsync(c);
            await ExecAsync($"UPDATE identity.users SET status = 'disabled' WHERE id = '{u}'");
            disabled.Add((c, u));
        }

        (Guid activeId, _) = await NewConversationAsync();
        (Guid lockedId, Guid lockedUser) = await NewConversationAsync();
        (Guid activeId2, _) = await NewConversationAsync();
        await SeedChildrenAsync(activeId);
        await SeedChildrenAsync(lockedId);
        await ExecAsync($"UPDATE identity.users SET status = 'locked' WHERE id = '{lockedUser}'");

        // Cùng một chủ có hai hội thoại: cả hai phải bị xoá.
        Guid extraForFirst;
        await using (AppDbContext db = TestDatabase.CreateContext())
        {
            var extra = new Conversation(disabled[0].UserId, "test-v1", "model-under-test", DateTimeOffset.UtcNow);
            db.Add(extra);
            await db.SaveChangesAsync();
            extraForFirst = extra.Id;
        }

        var job = new AssistantRetention(
            factory.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            factory.Services.GetRequiredService<IOptions<AssistantOptions>>(), NullLogger<AssistantRetention>.Instance)
        {
            BatchSize = 2,
        };
        await job.RunOnceAsync(CancellationToken.None);

        foreach ((Guid c, _) in disabled)
        {
            Assert.Equal("0", await ScalarAsync($"SELECT count(*)::text FROM assistant.conversations WHERE id = '{c}'"));
            Assert.Equal("0", await ScalarAsync($"SELECT count(*)::text FROM assistant.messages WHERE conversation_id = '{c}'"));
            Assert.Equal("0", await ScalarAsync($"SELECT count(*)::text FROM assistant.tool_calls WHERE conversation_id = '{c}'"));
            Assert.Equal("0", await ScalarAsync($"SELECT count(*)::text FROM assistant.feedback WHERE conversation_id = '{c}'"));
        }

        Assert.Equal("0", await ScalarAsync($"SELECT count(*)::text FROM assistant.conversations WHERE id = '{extraForFirst}'"));
        foreach (Guid keep in new[] { activeId, lockedId, activeId2 })
        {
            Assert.Equal("1", await ScalarAsync($"SELECT count(*)::text FROM assistant.conversations WHERE id = '{keep}'"));
        }

        Assert.Equal("2", await ScalarAsync($"SELECT count(*)::text FROM assistant.messages WHERE conversation_id = '{activeId}'"));
    }

    // ---------- helpers ----------

    private static async Task<(Guid ConversationId, Guid UserId)> NewConversationAsync()
    {
        await using AppDbContext db = TestDatabase.CreateContext();
        var user = new User($"{TestDatabase.Unique("assistant")}@dxtechs.test", "Khách Thử", new string('h', 40), UserRole.Customer);
        var conversation = new Conversation(user.Id, "test-v1", "model-under-test", DateTimeOffset.UtcNow);
        db.Add(user);
        db.Add(conversation);
        await db.SaveChangesAsync();
        return (conversation.Id, user.Id);
    }

    /// <summary>Một lượt khách, một lượt model có tool_use, một tool_call, một feedback.</summary>
    private static async Task SeedChildrenAsync(Guid conversationId)
    {
        await using AppDbContext db = TestDatabase.CreateContext();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var ask = new Message(conversationId, 1, MessageRole.User, MessageKind.Text, "[{\"type\":\"text\",\"text\":\"Cần diệt virus\"}]", "Cần diệt virus", now);
        var answer = new Message(conversationId, 2, MessageRole.Assistant, MessageKind.Model,
            "[{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"search_products\",\"input\":{\"query\":\"diet virus\"}}]", null, now)
        {
            Model = "model-under-test",
            StopReason = "tool_use",
        };
        db.AddRange(ask, answer);
        db.Add(new ToolCall(conversationId, answer.Id, "toolu_1", "search_products", "{\"query\":\"diet virus\"}", "{\"hits\":2}", false, 12, now));
        db.Add(new Feedback(conversationId, answer.Id, 1, null, now));
        await db.SaveChangesAsync();
    }

    private static async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ApiFactory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ApiFactory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }
}
