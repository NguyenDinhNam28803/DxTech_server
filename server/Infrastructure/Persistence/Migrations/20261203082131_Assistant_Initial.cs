using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace server.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// AI-0c (ADR-016): schema <c>assistant</c> — conversations, messages (content kiểu <c>json</c> giữ nguyên văn), tool_calls,
    /// feedback, usage_daily — và thu hồi quyền thừa của <c>dxtechs_app</c> (roles.sql mục 5e lặp lại mỗi lần deploy). SQL thu
    /// hồi chép nguyên văn từ <c>AssistantPrivileges.Sql</c> tại thời điểm tạo — migration đã chạy không đổi theo code sau này;
    /// test so sánh.
    /// </summary>
    public partial class Assistant_Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "assistant");

            migrationBuilder.CreateTable(
                name: "conversations",
                schema: "assistant",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    prompt_version = table.Column<string>(type: "text", nullable: false),
                    model = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    turn_count = table.Column<int>(type: "integer", nullable: false),
                    busy_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cost_micro_usd = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_message_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_conversations", x => x.id);
                    table.CheckConstraint("ck_conversations_cost", "cost_micro_usd >= 0");
                    table.CheckConstraint("ck_conversations_model", "char_length(model) BETWEEN 1 AND 100");
                    table.CheckConstraint("ck_conversations_prompt_version", "char_length(prompt_version) BETWEEN 1 AND 40");
                    table.CheckConstraint("ck_conversations_status", "status IN ('open', 'closed', 'handed_off')");
                    table.CheckConstraint("ck_conversations_turn_count", "turn_count >= 0");
                    table.ForeignKey(
                        name: "fk_conversations_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "usage_daily",
                schema: "assistant",
                columns: table => new
                {
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    model = table.Column<string>(type: "text", nullable: false),
                    requests = table.Column<int>(type: "integer", nullable: false),
                    conversations = table.Column<int>(type: "integer", nullable: false),
                    input_tokens = table.Column<long>(type: "bigint", nullable: false),
                    output_tokens = table.Column<long>(type: "bigint", nullable: false),
                    cache_read_tokens = table.Column<long>(type: "bigint", nullable: false),
                    cache_write_tokens = table.Column<long>(type: "bigint", nullable: false),
                    cost_micro_usd = table.Column<long>(type: "bigint", nullable: false),
                    refusals = table.Column<int>(type: "integer", nullable: false),
                    errors = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_usage_daily", x => new { x.day, x.model });
                    table.CheckConstraint("ck_usage_daily_model", "char_length(model) BETWEEN 1 AND 100");
                    table.CheckConstraint("ck_usage_daily_non_negative", "requests >= 0 AND conversations >= 0 AND input_tokens >= 0 AND output_tokens >= 0 AND cache_read_tokens >= 0 AND cache_write_tokens >= 0 AND cost_micro_usd >= 0 AND refusals >= 0 AND errors >= 0");
                });

            migrationBuilder.CreateTable(
                name: "messages",
                schema: "assistant",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    conversation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    seq = table.Column<int>(type: "integer", nullable: false),
                    role = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<string>(type: "json", nullable: false),
                    display_text = table.Column<string>(type: "text", nullable: true),
                    model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    stop_reason = table.Column<string>(type: "text", nullable: true),
                    input_tokens = table.Column<int>(type: "integer", nullable: true),
                    output_tokens = table.Column<int>(type: "integer", nullable: true),
                    cache_read_tokens = table.Column<int>(type: "integer", nullable: true),
                    cache_write_tokens = table.Column<int>(type: "integer", nullable: true),
                    first_token_ms = table.Column<int>(type: "integer", nullable: true),
                    duration_ms = table.Column<int>(type: "integer", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_messages", x => x.id);
                    table.CheckConstraint("ck_messages_content", "json_typeof(content) = 'array'");
                    table.CheckConstraint("ck_messages_display_text", "display_text IS NULL OR char_length(display_text) <= 8000");
                    table.CheckConstraint("ck_messages_kind", "kind IN ('text', 'model', 'tool_results')");
                    table.CheckConstraint("ck_messages_role", "role IN ('user', 'assistant')");
                    table.CheckConstraint("ck_messages_role_kind", "(role = 'user' AND kind IN ('text', 'tool_results')) OR (role = 'assistant' AND kind = 'model')");
                    table.CheckConstraint("ck_messages_seq", "seq >= 1");
                    table.CheckConstraint("ck_messages_stop_reason", "stop_reason IS NULL OR char_length(stop_reason) BETWEEN 1 AND 40");
                    table.CheckConstraint("ck_messages_tokens", "COALESCE(input_tokens, 0) >= 0 AND COALESCE(output_tokens, 0) >= 0 AND COALESCE(cache_read_tokens, 0) >= 0 AND COALESCE(cache_write_tokens, 0) >= 0");
                    table.ForeignKey(
                        name: "fk_messages_conversations_conversation_id",
                        column: x => x.conversation_id,
                        principalSchema: "assistant",
                        principalTable: "conversations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "feedback",
                schema: "assistant",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    conversation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    message_id = table.Column<Guid>(type: "uuid", nullable: false),
                    rating = table.Column<short>(type: "smallint", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_feedback", x => x.id);
                    table.CheckConstraint("ck_feedback_rating", "rating IN (-1, 1)");
                    table.CheckConstraint("ck_feedback_reason", "reason IS NULL OR char_length(reason) BETWEEN 1 AND 500");
                    table.ForeignKey(
                        name: "fk_feedback_conversations_conversation_id",
                        column: x => x.conversation_id,
                        principalSchema: "assistant",
                        principalTable: "conversations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_feedback_messages_message_id",
                        column: x => x.message_id,
                        principalSchema: "assistant",
                        principalTable: "messages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "tool_calls",
                schema: "assistant",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    conversation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    message_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tool_use_id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    input = table.Column<string>(type: "jsonb", nullable: false),
                    result_summary = table.Column<string>(type: "jsonb", nullable: true),
                    is_error = table.Column<bool>(type: "boolean", nullable: false),
                    duration_ms = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tool_calls", x => x.id);
                    table.CheckConstraint("ck_tool_calls_duration", "duration_ms >= 0");
                    table.CheckConstraint("ck_tool_calls_input", "jsonb_typeof(input) = 'object'");
                    table.CheckConstraint("ck_tool_calls_name", "name ~ '^[a-z][a-z0-9_]{0,63}$'");
                    table.CheckConstraint("ck_tool_calls_tool_use_id", "char_length(tool_use_id) BETWEEN 1 AND 100");
                    table.ForeignKey(
                        name: "fk_tool_calls_conversations_conversation_id",
                        column: x => x.conversation_id,
                        principalSchema: "assistant",
                        principalTable: "conversations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_tool_calls_messages_message_id",
                        column: x => x.message_id,
                        principalSchema: "assistant",
                        principalTable: "messages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_conversations_last_message_at",
                schema: "assistant",
                table: "conversations",
                column: "last_message_at");

            migrationBuilder.CreateIndex(
                name: "ix_conversations_user_recent",
                schema: "assistant",
                table: "conversations",
                columns: new[] { "user_id", "last_message_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_feedback_conversation",
                schema: "assistant",
                table: "feedback",
                column: "conversation_id");

            migrationBuilder.CreateIndex(
                name: "ux_feedback_message",
                schema: "assistant",
                table: "feedback",
                column: "message_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_messages_conversation_seq",
                schema: "assistant",
                table: "messages",
                columns: new[] { "conversation_id", "seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_tool_calls_conversation",
                schema: "assistant",
                table: "tool_calls",
                column: "conversation_id");

            migrationBuilder.CreateIndex(
                name: "ix_tool_calls_message",
                schema: "assistant",
                table: "tool_calls",
                column: "message_id");

            migrationBuilder.CreateIndex(
                name: "ix_tool_calls_name_created",
                schema: "assistant",
                table: "tool_calls",
                columns: new[] { "name", "created_at" });

            migrationBuilder.Sql("""
                DO $assistant$
                BEGIN
                  IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dxtechs_app') THEN
                    REVOKE UPDATE, DELETE, TRUNCATE ON assistant.messages, assistant.tool_calls FROM dxtechs_app;
                    REVOKE DELETE, TRUNCATE ON assistant.feedback, assistant.usage_daily FROM dxtechs_app;
                    REVOKE TRUNCATE ON assistant.conversations FROM dxtechs_app;
                  END IF;
                END
                $assistant$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "feedback",
                schema: "assistant");

            migrationBuilder.DropTable(
                name: "tool_calls",
                schema: "assistant");

            migrationBuilder.DropTable(
                name: "usage_daily",
                schema: "assistant");

            migrationBuilder.DropTable(
                name: "messages",
                schema: "assistant");

            migrationBuilder.DropTable(
                name: "conversations",
                schema: "assistant");
        }
    }
}
