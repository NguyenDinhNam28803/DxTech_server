using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Content.Domain;
using server.Modules.Identity.Domain;

namespace server.Modules.Content.Persistence;

internal static class ContentAiPrivileges
{
    public const string Sql = """
        DO $content_ai$
        BEGIN
          IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dxtechs_app') THEN
            REVOKE DELETE, TRUNCATE ON content.editorial_standards FROM dxtechs_app;
            REVOKE TRUNCATE ON content.ai_topic_queue FROM dxtechs_app;
          END IF;
        END
        $content_ai$;
        """;
}

internal sealed class EditorialStandardConfiguration : IEntityTypeConfiguration<EditorialStandard>
{
    public void Configure(EntityTypeBuilder<EditorialStandard> builder)
    {
        builder.ToTable("editorial_standards", ContentModule.Schema, table =>
        {
            table.HasCheckConstraint("ck_editorial_standards_id", ContentSql.LengthCheck("id", 32));
            table.HasCheckConstraint("ck_editorial_standards_title",
                "title_min_words BETWEEN 1 AND 60 AND title_max_words >= title_min_words AND title_max_words <= 80 AND title_max_chars BETWEEN 20 AND 200");
            table.HasCheckConstraint("ck_editorial_standards_seo_title",
                "seo_title_min_words BETWEEN 1 AND 50 AND seo_title_max_words >= seo_title_min_words AND seo_title_max_words <= 60 " +
                "AND seo_title_min_chars BETWEEN 10 AND 70 AND seo_title_max_chars >= seo_title_min_chars AND seo_title_max_chars <= 70");
            table.HasCheckConstraint("ck_editorial_standards_seo_desc",
                "seo_desc_min_words BETWEEN 1 AND 80 AND seo_desc_max_words >= seo_desc_min_words AND seo_desc_max_words <= 100 " +
                "AND seo_desc_min_chars BETWEEN 30 AND 160 AND seo_desc_max_chars >= seo_desc_min_chars AND seo_desc_max_chars <= 160");
            table.HasCheckConstraint("ck_editorial_standards_excerpt",
                "excerpt_min_words BETWEEN 0 AND 120 AND excerpt_max_words >= excerpt_min_words AND excerpt_max_words <= 150");
            table.HasCheckConstraint("ck_editorial_standards_body",
                "body_min_words BETWEEN 30 AND 10000 AND body_max_words >= body_min_words AND body_max_words <= 20000 " +
                "AND max_paragraph_words BETWEEN 20 AND 500");
            table.HasCheckConstraint("ck_editorial_standards_structure",
                "min_h2_count BETWEEN 0 AND 20 AND min_faq_count BETWEEN 0 AND 20 AND min_key_points BETWEEN 0 AND 10");
            table.HasCheckConstraint("ck_editorial_standards_forbidden",
                $"jsonb_typeof(forbidden_words) = 'array' AND jsonb_array_length(forbidden_words) <= {EditorialStandard.MaxForbiddenWords}");
            table.HasCheckConstraint("ck_editorial_standards_guidelines",
                ContentSql.OptionalLength("brand_guidelines", EditorialStandard.BrandGuidelinesMaxLength));
            table.HasCheckConstraint("ck_editorial_standards_daily",
                $"daily_hour_vn BETWEEN 0 AND 23 AND daily_quota BETWEEN 1 AND 10 " +
                $"AND {SnakeCaseEnumConverter<PostType>.CheckSql("default_post_type")} " +
                $"AND {ContentSql.LengthCheck("ai_model", EditorialStandard.AiModelMaxLength)}");
        });

        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.ForbiddenWords)
            .HasColumnType("jsonb")
            .HasConversion(JsonListConverter.Converter, JsonListConverter.Comparer)
            .HasDefaultValueSql("'[]'::jsonb");
        builder.Property(s => s.DefaultPostType)
            .HasConversion(new SnakeCaseEnumConverter<PostType>())
            .HasDefaultValue(PostType.News)
            .HasSentinel(PostType.News);
        builder.Property(s => s.AiModel).HasDefaultValue("gemini-2.5-flash");
        builder.Property(s => s.UpdatedAt).HasDefaultValueSql("now()");

        builder.HasOne<Topic>().WithMany().HasForeignKey(s => s.DefaultTopicId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne<User>().WithMany().HasForeignKey(s => s.UpdatedBy).OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class AiTopicItemConfiguration : IEntityTypeConfiguration<AiTopicItem>
{
    public void Configure(EntityTypeBuilder<AiTopicItem> builder)
    {
        builder.ToTable("ai_topic_queue", ContentModule.Schema, table =>
        {
            table.HasCheckConstraint("ck_ai_topic_queue_keyword", ContentSql.LengthCheck("keyword", AiTopicItem.KeywordMaxLength));
            table.HasCheckConstraint("ck_ai_topic_queue_hint", ContentSql.OptionalLength("prompt_hint", AiTopicItem.PromptHintMaxLength));
            table.HasCheckConstraint("ck_ai_topic_queue_error", ContentSql.OptionalLength("last_error", AiTopicItem.ErrorMaxLength));
            table.HasCheckConstraint("ck_ai_topic_queue_post_type", SnakeCaseEnumConverter<PostType>.CheckSql("post_type"));
            table.HasCheckConstraint("ck_ai_topic_queue_status", SnakeCaseEnumConverter<AiTopicStatus>.CheckSql("status"));
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.PostType)
            .HasConversion(new SnakeCaseEnumConverter<PostType>())
            .HasDefaultValue(PostType.News)
            .HasSentinel(PostType.News);
        builder.Property(x => x.Status)
            .HasConversion(new SnakeCaseEnumConverter<AiTopicStatus>())
            .HasDefaultValue(AiTopicStatus.Queued)
            .HasSentinel(AiTopicStatus.Queued);
        builder.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        builder.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");

        builder.HasOne<Topic>().WithMany().HasForeignKey(x => x.TopicId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne<Post>().WithMany().HasForeignKey(x => x.GeneratedPostId).OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(x => new { x.Status, x.Priority, x.CreatedAt })
            .IsDescending(false, true, false)
            .HasDatabaseName("ix_ai_topic_queue_dispatch");
        builder.HasIndex(x => x.GeneratedPostId);
    }
}
