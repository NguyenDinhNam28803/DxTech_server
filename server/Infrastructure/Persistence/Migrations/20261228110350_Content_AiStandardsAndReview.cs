using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace server.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Content_AiStandardsAndReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_posts_status",
                schema: "content",
                table: "posts");

            migrationBuilder.AddColumn<string>(
                name: "quality_report",
                schema: "content",
                table: "posts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "quality_score",
                schema: "content",
                table: "posts",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source",
                schema: "content",
                table: "posts",
                type: "text",
                nullable: false,
                defaultValue: "manual");

            migrationBuilder.AddColumn<string>(
                name: "target_keyword",
                schema: "content",
                table: "posts",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ai_topic_queue",
                schema: "content",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    keyword = table.Column<string>(type: "text", nullable: false),
                    prompt_hint = table.Column<string>(type: "text", nullable: true),
                    post_type = table.Column<string>(type: "text", nullable: false, defaultValue: "news"),
                    topic_id = table.Column<Guid>(type: "uuid", nullable: true),
                    priority = table.Column<int>(type: "integer", nullable: false),
                    scheduled_for = table.Column<DateOnly>(type: "date", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false, defaultValue: "queued"),
                    generated_post_id = table.Column<Guid>(type: "uuid", nullable: true),
                    last_error = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ai_topic_queue", x => x.id);
                    table.CheckConstraint("ck_ai_topic_queue_error", "last_error IS NULL OR char_length(last_error) <= 1000");
                    table.CheckConstraint("ck_ai_topic_queue_hint", "prompt_hint IS NULL OR char_length(prompt_hint) <= 1000");
                    table.CheckConstraint("ck_ai_topic_queue_keyword", "char_length(keyword) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_ai_topic_queue_post_type", "post_type IN ('news', 'solution', 'training', 'resource', 'glossary', 'page')");
                    table.CheckConstraint("ck_ai_topic_queue_status", "status IN ('queued', 'generating', 'completed', 'failed')");
                    table.ForeignKey(
                        name: "fk_ai_topic_queue_posts_generated_post_id",
                        column: x => x.generated_post_id,
                        principalSchema: "content",
                        principalTable: "posts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_ai_topic_queue_topics_topic_id",
                        column: x => x.topic_id,
                        principalSchema: "content",
                        principalTable: "topics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "editorial_standards",
                schema: "content",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    title_min_words = table.Column<int>(type: "integer", nullable: false),
                    title_max_words = table.Column<int>(type: "integer", nullable: false),
                    title_max_chars = table.Column<int>(type: "integer", nullable: false),
                    seo_title_min_words = table.Column<int>(type: "integer", nullable: false),
                    seo_title_max_words = table.Column<int>(type: "integer", nullable: false),
                    seo_title_min_chars = table.Column<int>(type: "integer", nullable: false),
                    seo_title_max_chars = table.Column<int>(type: "integer", nullable: false),
                    seo_desc_min_words = table.Column<int>(type: "integer", nullable: false),
                    seo_desc_max_words = table.Column<int>(type: "integer", nullable: false),
                    seo_desc_min_chars = table.Column<int>(type: "integer", nullable: false),
                    seo_desc_max_chars = table.Column<int>(type: "integer", nullable: false),
                    excerpt_min_words = table.Column<int>(type: "integer", nullable: false),
                    excerpt_max_words = table.Column<int>(type: "integer", nullable: false),
                    body_min_words = table.Column<int>(type: "integer", nullable: false),
                    body_max_words = table.Column<int>(type: "integer", nullable: false),
                    max_paragraph_words = table.Column<int>(type: "integer", nullable: false),
                    min_h2_count = table.Column<int>(type: "integer", nullable: false),
                    require_question_h2 = table.Column<bool>(type: "boolean", nullable: false),
                    min_faq_count = table.Column<int>(type: "integer", nullable: false),
                    min_key_points = table.Column<int>(type: "integer", nullable: false),
                    require_callout = table.Column<bool>(type: "boolean", nullable: false),
                    require_internal_link_or_cta = table.Column<bool>(type: "boolean", nullable: false),
                    require_cover_image = table.Column<bool>(type: "boolean", nullable: false),
                    forbidden_words = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    brand_guidelines = table.Column<string>(type: "text", nullable: true),
                    daily_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    daily_hour_vn = table.Column<int>(type: "integer", nullable: false),
                    daily_quota = table.Column<int>(type: "integer", nullable: false),
                    auto_suggest_topic_when_queue_empty = table.Column<bool>(type: "boolean", nullable: false),
                    default_post_type = table.Column<string>(type: "text", nullable: false, defaultValue: "news"),
                    default_topic_id = table.Column<Guid>(type: "uuid", nullable: true),
                    ai_model = table.Column<string>(type: "text", nullable: false, defaultValue: "gemini-2.5-flash"),
                    last_daily_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_editorial_standards", x => x.id);
                    table.CheckConstraint("ck_editorial_standards_body", "body_min_words BETWEEN 30 AND 10000 AND body_max_words >= body_min_words AND body_max_words <= 20000 AND max_paragraph_words BETWEEN 20 AND 500");
                    table.CheckConstraint("ck_editorial_standards_daily", "daily_hour_vn BETWEEN 0 AND 23 AND daily_quota BETWEEN 1 AND 10 AND default_post_type IN ('news', 'solution', 'training', 'resource', 'glossary', 'page') AND char_length(ai_model) BETWEEN 1 AND 80");
                    table.CheckConstraint("ck_editorial_standards_excerpt", "excerpt_min_words BETWEEN 0 AND 120 AND excerpt_max_words >= excerpt_min_words AND excerpt_max_words <= 150");
                    table.CheckConstraint("ck_editorial_standards_forbidden", "jsonb_typeof(forbidden_words) = 'array' AND jsonb_array_length(forbidden_words) <= 100");
                    table.CheckConstraint("ck_editorial_standards_guidelines", "brand_guidelines IS NULL OR char_length(brand_guidelines) <= 3000");
                    table.CheckConstraint("ck_editorial_standards_id", "char_length(id) BETWEEN 1 AND 32");
                    table.CheckConstraint("ck_editorial_standards_seo_desc", "seo_desc_min_words BETWEEN 1 AND 80 AND seo_desc_max_words >= seo_desc_min_words AND seo_desc_max_words <= 100 AND seo_desc_min_chars BETWEEN 30 AND 160 AND seo_desc_max_chars >= seo_desc_min_chars AND seo_desc_max_chars <= 160");
                    table.CheckConstraint("ck_editorial_standards_seo_title", "seo_title_min_words BETWEEN 1 AND 50 AND seo_title_max_words >= seo_title_min_words AND seo_title_max_words <= 60 AND seo_title_min_chars BETWEEN 10 AND 70 AND seo_title_max_chars >= seo_title_min_chars AND seo_title_max_chars <= 70");
                    table.CheckConstraint("ck_editorial_standards_structure", "min_h2_count BETWEEN 0 AND 20 AND min_faq_count BETWEEN 0 AND 20 AND min_key_points BETWEEN 0 AND 10");
                    table.CheckConstraint("ck_editorial_standards_title", "title_min_words BETWEEN 1 AND 60 AND title_max_words >= title_min_words AND title_max_words <= 80 AND title_max_chars BETWEEN 20 AND 200");
                    table.ForeignKey(
                        name: "fk_editorial_standards_topics_default_topic_id",
                        column: x => x.default_topic_id,
                        principalSchema: "content",
                        principalTable: "topics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_editorial_standards_users_updated_by",
                        column: x => x.updated_by,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "ix_posts_status_updated_at",
                schema: "content",
                table: "posts",
                columns: new[] { "status", "updated_at" },
                descending: new[] { false, true },
                filter: "deleted_at IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_posts_quality_report",
                schema: "content",
                table: "posts",
                sql: "quality_report IS NULL OR jsonb_typeof(quality_report) = 'object'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_posts_quality_score",
                schema: "content",
                table: "posts",
                sql: "quality_score IS NULL OR quality_score BETWEEN 0 AND 100");

            migrationBuilder.AddCheckConstraint(
                name: "ck_posts_source",
                schema: "content",
                table: "posts",
                sql: "source IN ('manual', 'ai_daily', 'ai_api')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_posts_status",
                schema: "content",
                table: "posts",
                sql: "status IN ('draft', 'pending_review', 'published', 'archived')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_posts_target_keyword",
                schema: "content",
                table: "posts",
                sql: "target_keyword IS NULL OR char_length(target_keyword) <= 150");

            migrationBuilder.CreateIndex(
                name: "ix_ai_topic_queue_dispatch",
                schema: "content",
                table: "ai_topic_queue",
                columns: new[] { "status", "priority", "created_at" },
                descending: new[] { false, true, false });

            migrationBuilder.CreateIndex(
                name: "ix_ai_topic_queue_generated_post_id",
                schema: "content",
                table: "ai_topic_queue",
                column: "generated_post_id");

            migrationBuilder.CreateIndex(
                name: "ix_ai_topic_queue_topic_id",
                schema: "content",
                table: "ai_topic_queue",
                column: "topic_id");

            migrationBuilder.CreateIndex(
                name: "ix_editorial_standards_default_topic_id",
                schema: "content",
                table: "editorial_standards",
                column: "default_topic_id");

            migrationBuilder.CreateIndex(
                name: "ix_editorial_standards_updated_by",
                schema: "content",
                table: "editorial_standards",
                column: "updated_by");

            migrationBuilder.Sql("""
                DO $content_ai$
                BEGIN
                  IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dxtechs_app') THEN
                    REVOKE DELETE, TRUNCATE ON content.editorial_standards FROM dxtechs_app;
                    REVOKE TRUNCATE ON content.ai_topic_queue FROM dxtechs_app;
                  END IF;
                END
                $content_ai$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ai_topic_queue",
                schema: "content");

            migrationBuilder.DropTable(
                name: "editorial_standards",
                schema: "content");

            migrationBuilder.DropIndex(
                name: "ix_posts_status_updated_at",
                schema: "content",
                table: "posts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_posts_quality_report",
                schema: "content",
                table: "posts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_posts_quality_score",
                schema: "content",
                table: "posts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_posts_source",
                schema: "content",
                table: "posts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_posts_status",
                schema: "content",
                table: "posts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_posts_target_keyword",
                schema: "content",
                table: "posts");

            migrationBuilder.DropColumn(
                name: "quality_report",
                schema: "content",
                table: "posts");

            migrationBuilder.DropColumn(
                name: "quality_score",
                schema: "content",
                table: "posts");

            migrationBuilder.DropColumn(
                name: "source",
                schema: "content",
                table: "posts");

            migrationBuilder.DropColumn(
                name: "target_keyword",
                schema: "content",
                table: "posts");

            migrationBuilder.AddCheckConstraint(
                name: "ck_posts_status",
                schema: "content",
                table: "posts",
                sql: "status IN ('draft', 'published', 'archived')");
        }
    }
}
