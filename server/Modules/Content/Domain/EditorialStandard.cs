using server.Shared.Abstractions;
using server.Shared.Ids;

namespace server.Modules.Content.Domain;

/// <summary>
/// Cấu hình tiêu chuẩn biên tập (số chữ Tiêu đề, SEO, Tóm tắt, Nội dung thân bài, cấu trúc GEO/SEO AI)
/// và lịch chạy Gemini tự động lên bài chờ duyệt hằng ngày. Bảng singleton (<c>id = 'default'</c>).
/// </summary>
internal sealed class EditorialStandard
{
    public const string DefaultId = "default";
    public const int BrandGuidelinesMaxLength = 3000;
    public const int AiModelMaxLength = 80;
    public const int MaxForbiddenWords = 100;

    public string Id { get; private set; } = DefaultId;

    // ---------- Tiêu chuẩn số chữ & ký tự: Tiêu đề ----------
    public int TitleMinWords { get; set; } = 6;
    public int TitleMaxWords { get; set; } = 18;
    public int TitleMaxChars { get; set; } = 75;

    // ---------- Tiêu chuẩn số chữ & ký tự: SEO ----------
    public int SeoTitleMinWords { get; set; } = 5;
    public int SeoTitleMaxWords { get; set; } = 15;
    public int SeoTitleMinChars { get; set; } = 30;
    public int SeoTitleMaxChars { get; set; } = 65;

    public int SeoDescMinWords { get; set; } = 16;
    public int SeoDescMaxWords { get; set; } = 38;
    public int SeoDescMinChars { get; set; } = 100;
    public int SeoDescMaxChars { get; set; } = 155;

    // ---------- Tiêu chuẩn số chữ: Tóm tắt (Excerpt) ----------
    public int ExcerptMinWords { get; set; } = 15;
    public int ExcerptMaxWords { get; set; } = 45;

    // ---------- Tiêu chuẩn số chữ: Nội dung thân bài ----------
    public int BodyMinWords { get; set; } = 600;
    public int BodyMaxWords { get; set; } = 1600;
    public int MaxParagraphWords { get; set; } = 110;

    // ---------- Cấu trúc bài & GEO / AI Search ----------
    public int MinH2Count { get; set; } = 3;
    public bool RequireQuestionH2 { get; set; } = true;
    public int MinFaqCount { get; set; } = 2;
    public int MinKeyPoints { get; set; } = 3;
    public bool RequireCallout { get; set; } = true;
    public bool RequireInternalLinkOrCta { get; set; } = true;
    public bool RequireCoverImage { get; set; }

    public List<string> ForbiddenWords { get; set; } = [];
    public string? BrandGuidelines { get; set; }

    // ---------- Lịch Gemini tự động viết bài hằng ngày ----------
    public bool DailyEnabled { get; set; }
    public int DailyHourVn { get; set; } = 7;
    public int DailyQuota { get; set; } = 1;
    public bool AutoSuggestTopicWhenQueueEmpty { get; set; } = true;
    public PostType DefaultPostType { get; set; } = PostType.News;
    public Guid? DefaultTopicId { get; set; }
    public string AiModel { get; set; } = "gemini-2.5-flash";
    public DateTimeOffset? LastDailyRunAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
}

/// <summary>
/// Hàng đợi chủ đề / từ khoá để AI Gemini tự động viết bài theo lịch hằng ngày (hoặc bấm sinh ngay trên console).
/// </summary>
internal sealed class AiTopicItem : IAuditable
{
    public const int KeywordMaxLength = 200;
    public const int PromptHintMaxLength = 1000;
    public const int ErrorMaxLength = 1000;

    private AiTopicItem() => Keyword = null!;

    public AiTopicItem(string keyword, PostType postType = PostType.News, Guid? id = null)
    {
        Id = id ?? UuidV7.NewGuid();
        Keyword = keyword;
        PostType = postType;
    }

    public Guid Id { get; private set; }

    public string Keyword { get; set; }

    public string? PromptHint { get; set; }

    public PostType PostType { get; set; } = PostType.News;

    public Guid? TopicId { get; set; }

    public int Priority { get; set; }

    public DateOnly? ScheduledFor { get; set; }

    public AiTopicStatus Status { get; set; } = AiTopicStatus.Queued;

    public Guid? GeneratedPostId { get; set; }

    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
