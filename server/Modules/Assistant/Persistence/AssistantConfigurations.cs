using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Assistant.Domain;
using server.Modules.Identity.Domain;

namespace server.Modules.Assistant.Persistence;

internal sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> builder)
    {
        builder.ToTable("conversations", AssistantModule.Schema, table =>
        {
            table.HasCheckConstraint("ck_conversations_status", SnakeCaseEnumConverter<ConversationStatus>.CheckSql("status"));
            table.HasCheckConstraint("ck_conversations_prompt_version",
                $"char_length(prompt_version) BETWEEN 1 AND {Conversation.PromptVersionMaxLength}");
            table.HasCheckConstraint("ck_conversations_model", $"char_length(model) BETWEEN 1 AND {Conversation.ModelMaxLength}");
            table.HasCheckConstraint("ck_conversations_turn_count", "turn_count >= 0");
            table.HasCheckConstraint("ck_conversations_cost", "cost_micro_usd >= 0");
        });

        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Status).HasConversion(new SnakeCaseEnumConverter<ConversationStatus>());

        // Cascade (khác audit): hội thoại là dữ liệu cá nhân của chính tài khoản — nếu tài khoản bị xoá cứng (yêu cầu xoá dữ
        // liệu, thao tác tay của DBA) thì hội thoại phải đi theo, không được chặn việc xoá. Code hiện không xoá cứng tài khoản.
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);

        // "Hội thoại gần đây của tôi" + job xoá theo hạn.
        builder.HasIndex(c => new { c.UserId, c.LastMessageAt }).IsDescending(false, true)
            .HasDatabaseName("ix_conversations_user_recent");
        builder.HasIndex(c => c.LastMessageAt).HasDatabaseName("ix_conversations_last_message_at");
    }
}

internal sealed class MessageConfiguration : IEntityTypeConfiguration<Message>
{
    public void Configure(EntityTypeBuilder<Message> builder)
    {
        builder.ToTable("messages", AssistantModule.Schema, table =>
        {
            table.HasCheckConstraint("ck_messages_role", SnakeCaseEnumConverter<MessageRole>.CheckSql("role"));
            table.HasCheckConstraint("ck_messages_kind", SnakeCaseEnumConverter<MessageKind>.CheckSql("kind"));
            // Cặp hợp lệ: khách gõ (user/text), model trả (assistant/model), gửi kết quả tool (user/tool_results).
            table.HasCheckConstraint("ck_messages_role_kind",
                "(role = 'user' AND kind IN ('text', 'tool_results')) OR (role = 'assistant' AND kind = 'model')");
            table.HasCheckConstraint("ck_messages_seq", "seq >= 1");
            table.HasCheckConstraint("ck_messages_content", "json_typeof(content) = 'array'");
            table.HasCheckConstraint("ck_messages_display_text",
                $"display_text IS NULL OR char_length(display_text) <= {Message.DisplayTextMaxLength}");
            table.HasCheckConstraint("ck_messages_stop_reason",
                $"stop_reason IS NULL OR char_length(stop_reason) BETWEEN 1 AND {Message.StopReasonMaxLength}");
            table.HasCheckConstraint("ck_messages_tokens",
                "COALESCE(input_tokens, 0) >= 0 AND COALESCE(output_tokens, 0) >= 0 " +
                "AND COALESCE(cache_read_tokens, 0) >= 0 AND COALESCE(cache_write_tokens, 0) >= 0");
        });

        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).ValueGeneratedNever();
        builder.Property(m => m.Role).HasConversion(new SnakeCaseEnumConverter<MessageRole>());
        builder.Property(m => m.Kind).HasConversion(new SnakeCaseEnumConverter<MessageKind>());
        // json (KHÔNG jsonb): giữ nguyên văn bản — thứ tự khoá, khoảng trắng — của khối model trả (ADR-016 §5).
        builder.Property(m => m.Content).HasColumnType("json");
        builder.Property(m => m.Model).HasMaxLength(Conversation.ModelMaxLength);

        builder.HasOne<Conversation>().WithMany().HasForeignKey(m => m.ConversationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(m => new { m.ConversationId, m.Seq }).IsUnique().HasDatabaseName("ux_messages_conversation_seq");
    }
}

internal sealed class ToolCallConfiguration : IEntityTypeConfiguration<ToolCall>
{
    public void Configure(EntityTypeBuilder<ToolCall> builder)
    {
        builder.ToTable("tool_calls", AssistantModule.Schema, table =>
        {
            table.HasCheckConstraint("ck_tool_calls_name", $"name ~ '^[a-z][a-z0-9_]{{0,{ToolCall.NameMaxLength - 1}}}$'");
            table.HasCheckConstraint("ck_tool_calls_tool_use_id",
                $"char_length(tool_use_id) BETWEEN 1 AND {ToolCall.ToolUseIdMaxLength}");
            table.HasCheckConstraint("ck_tool_calls_input", "jsonb_typeof(input) = 'object'");
            table.HasCheckConstraint("ck_tool_calls_duration", "duration_ms >= 0");
        });

        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.Input).HasColumnType("jsonb");
        builder.Property(t => t.ResultSummary).HasColumnType("jsonb");

        builder.HasOne<Conversation>().WithMany().HasForeignKey(t => t.ConversationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Message>().WithMany().HasForeignKey(t => t.MessageId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(t => t.ConversationId).HasDatabaseName("ix_tool_calls_conversation");
        builder.HasIndex(t => t.MessageId).HasDatabaseName("ix_tool_calls_message");
        builder.HasIndex(t => new { t.Name, t.CreatedAt }).HasDatabaseName("ix_tool_calls_name_created");
    }
}

internal sealed class FeedbackConfiguration : IEntityTypeConfiguration<Feedback>
{
    public void Configure(EntityTypeBuilder<Feedback> builder)
    {
        builder.ToTable("feedback", AssistantModule.Schema, table =>
        {
            table.HasCheckConstraint("ck_feedback_rating", "rating IN (-1, 1)");
            table.HasCheckConstraint("ck_feedback_reason",
                $"reason IS NULL OR char_length(reason) BETWEEN 1 AND {Feedback.ReasonMaxLength}");
        });

        builder.HasKey(f => f.Id);
        builder.Property(f => f.Id).ValueGeneratedNever();

        builder.HasOne<Conversation>().WithMany().HasForeignKey(f => f.ConversationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Message>().WithMany().HasForeignKey(f => f.MessageId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(f => f.MessageId).IsUnique().HasDatabaseName("ux_feedback_message");
        builder.HasIndex(f => f.ConversationId).HasDatabaseName("ix_feedback_conversation");
    }
}

internal sealed class UsageDailyConfiguration : IEntityTypeConfiguration<UsageDaily>
{
    public void Configure(EntityTypeBuilder<UsageDaily> builder)
    {
        builder.ToTable("usage_daily", AssistantModule.Schema, table =>
        {
            table.HasCheckConstraint("ck_usage_daily_model", $"char_length(model) BETWEEN 1 AND {Conversation.ModelMaxLength}");
            table.HasCheckConstraint("ck_usage_daily_non_negative",
                "requests >= 0 AND conversations >= 0 AND input_tokens >= 0 AND output_tokens >= 0 " +
                "AND cache_read_tokens >= 0 AND cache_write_tokens >= 0 AND cost_micro_usd >= 0 AND refusals >= 0 AND errors >= 0");
        });

        builder.HasKey(u => new { u.Day, u.Model });
    }
}
