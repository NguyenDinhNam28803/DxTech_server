using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Content.Domain;
using server.Modules.Content.Features.Public;
using server.Shared.Results;

namespace server.Modules.Content.Features.Admin;

public sealed record EditorialStandardsView(
    int TitleMinWords,
    int TitleMaxWords,
    int TitleMaxChars,
    int SeoTitleMinWords,
    int SeoTitleMaxWords,
    int SeoTitleMinChars,
    int SeoTitleMaxChars,
    int SeoDescMinWords,
    int SeoDescMaxWords,
    int SeoDescMinChars,
    int SeoDescMaxChars,
    int ExcerptMinWords,
    int ExcerptMaxWords,
    int BodyMinWords,
    int BodyMaxWords,
    int MaxParagraphWords,
    int MinH2Count,
    bool RequireQuestionH2,
    int MinFaqCount,
    int MinKeyPoints,
    bool RequireCallout,
    bool RequireInternalLinkOrCta,
    bool RequireCoverImage,
    IReadOnlyList<string> ForbiddenWords,
    string? BrandGuidelines,
    bool DailyEnabled,
    int DailyHourVn,
    int DailyQuota,
    bool AutoSuggestTopicWhenQueueEmpty,
    string DefaultPostType,
    Guid? DefaultTopicId,
    string AiModel,
    DateTimeOffset? LastDailyRunAt,
    DateTimeOffset UpdatedAt,
    bool GeminiConfigured,
    bool IngestApiKeyConfigured);

public sealed record EditorialStandardsInput(
    int TitleMinWords,
    int TitleMaxWords,
    int TitleMaxChars,
    int SeoTitleMinWords,
    int SeoTitleMaxWords,
    int SeoTitleMinChars,
    int SeoTitleMaxChars,
    int SeoDescMinWords,
    int SeoDescMaxWords,
    int SeoDescMinChars,
    int SeoDescMaxChars,
    int ExcerptMinWords,
    int ExcerptMaxWords,
    int BodyMinWords,
    int BodyMaxWords,
    int MaxParagraphWords,
    int MinH2Count,
    bool RequireQuestionH2,
    int MinFaqCount,
    int MinKeyPoints,
    bool RequireCallout,
    bool RequireInternalLinkOrCta,
    bool RequireCoverImage,
    List<string>? ForbiddenWords,
    string? BrandGuidelines,
    bool DailyEnabled,
    int DailyHourVn,
    int DailyQuota,
    bool AutoSuggestTopicWhenQueueEmpty,
    string? DefaultPostType,
    Guid? DefaultTopicId,
    string? AiModel);

public sealed record AiTopicView(
    Guid Id,
    string Keyword,
    string? PromptHint,
    string PostType,
    Guid? TopicId,
    int Priority,
    DateOnly? ScheduledFor,
    string Status,
    Guid? GeneratedPostId,
    string? GeneratedPostTitle,
    string? GeneratedPostSlug,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AddAiTopicsCommand(
    List<string>? Keywords,
    string? Keyword,
    string? PromptHint,
    string? PostType,
    Guid? TopicId,
    int Priority = 0,
    DateOnly? ScheduledFor = null);

/// <summary>
/// Quản trị tiêu chuẩn biên tập (số chữ Tiêu đề, SEO, Nội dung bài viết, cấu trúc GEO/SEO) và hàng đợi chủ đề AI hằng ngày.
/// </summary>
public sealed class AdminAiContentHandler
{
    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;
    private readonly ContentOptions _options;

    internal AdminAiContentHandler(AppDbContext db, TimeProvider clock, IOptions<ContentOptions> options)
    {
        _db = db;
        _clock = clock;
        _options = options.Value;
    }

    internal async Task<EditorialStandard> GetOrCreateEntityAsync(CancellationToken ct)
    {
        EditorialStandard? s = await _db.Set<EditorialStandard>()
            .SingleOrDefaultAsync(x => x.Id == EditorialStandard.DefaultId, ct);
        if (s is not null)
        {
            return s;
        }

        s = new EditorialStandard
        {
            AiModel = _options.Ai.DefaultModel,
            UpdatedAt = _clock.GetUtcNow(),
        };
        _db.Add(s);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            s = await _db.Set<EditorialStandard>().SingleAsync(x => x.Id == EditorialStandard.DefaultId, ct);
        }

        return s;
    }

    public async Task<EditorialStandardsView> GetStandardsAsync(CancellationToken ct)
    {
        EditorialStandard s = await _db.Set<EditorialStandard>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == EditorialStandard.DefaultId, ct)
            ?? new EditorialStandard { AiModel = _options.Ai.DefaultModel, UpdatedAt = _clock.GetUtcNow() };
        return ToView(s);
    }

    public async Task<Result<EditorialStandardsView>> UpdateStandardsAsync(EditorialStandardsInput input, Guid userId, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();

        CheckRange(errors, "titleWords", input.TitleMinWords, input.TitleMaxWords, 1, 80, "Số chữ tiêu đề");
        if (input.TitleMaxChars is < 20 or > Post.TitleMaxLength)
        {
            errors["titleMaxChars"] = [$"Giới hạn ký tự tiêu đề trong khoảng 20–{Post.TitleMaxLength}."];
        }

        CheckRange(errors, "seoTitleWords", input.SeoTitleMinWords, input.SeoTitleMaxWords, 1, 60, "Số chữ tiêu đề SEO");
        CheckRange(errors, "seoTitleChars", input.SeoTitleMinChars, input.SeoTitleMaxChars, 10, Post.SeoTitleMaxLength, "Số ký tự tiêu đề SEO");
        CheckRange(errors, "seoDescWords", input.SeoDescMinWords, input.SeoDescMaxWords, 1, 100, "Số chữ mô tả SEO");
        CheckRange(errors, "seoDescChars", input.SeoDescMinChars, input.SeoDescMaxChars, 30, Post.SeoDescriptionMaxLength, "Số ký tự mô tả SEO");
        CheckRange(errors, "excerptWords", input.ExcerptMinWords, input.ExcerptMaxWords, 0, 150, "Số chữ đoạn tóm tắt");
        CheckRange(errors, "bodyWords", input.BodyMinWords, input.BodyMaxWords, 30, 20000, "Số chữ nội dung bài viết");

        if (input.MaxParagraphWords is < 20 or > 500)
        {
            errors["maxParagraphWords"] = ["Số chữ tối đa mỗi đoạn văn trong khoảng 20–500."];
        }

        if (input.MinH2Count is < 0 or > 20 || input.MinFaqCount is < 0 or > 20 || input.MinKeyPoints is < 0 or > Post.MaxKeyPoints)
        {
            errors["structure"] = [$"H2 (0–20), FAQ (0–20), Ý chính (0–{Post.MaxKeyPoints})."];
        }

        if (input.DailyHourVn is < 0 or > 23)
        {
            errors["dailyHourVn"] = ["Giờ chạy tự động (giờ Việt Nam) phải từ 0 đến 23."];
        }

        if (input.DailyQuota is < 1 or > 10)
        {
            errors["dailyQuota"] = ["Số bài AI tự động mỗi ngày trong khoảng 1–10."];
        }

        PostType postType = PostType.News;
        if (!string.IsNullOrWhiteSpace(input.DefaultPostType)
            && !PublicContentHandler.TryParseType(input.DefaultPostType.Trim(), out postType))
        {
            errors["defaultPostType"] = ["Loại bài mặc định không hợp lệ."];
        }

        if (input.DefaultTopicId is { } tid
            && !await _db.Set<Topic>().AnyAsync(t => t.Id == tid && t.PostType == postType, ct))
        {
            errors["defaultTopicId"] = ["Chủ đề mặc định không tồn tại hoặc không thuộc loại bài đã chọn."];
        }

        List<string> forbidden = (input.ForbiddenWords ?? [])
            .Select(w => w?.Trim() ?? "")
            .Where(w => w.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(EditorialStandard.MaxForbiddenWords)
            .ToList();

        string? guidelines = string.IsNullOrWhiteSpace(input.BrandGuidelines) ? null : input.BrandGuidelines.Trim();
        if (guidelines is { Length: > EditorialStandard.BrandGuidelinesMaxLength })
        {
            errors["brandGuidelines"] = [$"Hướng dẫn giọng văn thương hiệu tối đa {EditorialStandard.BrandGuidelinesMaxLength} ký tự."];
        }

        string aiModel = string.IsNullOrWhiteSpace(input.AiModel) ? _options.Ai.DefaultModel : input.AiModel.Trim();
        if (aiModel.Length > EditorialStandard.AiModelMaxLength)
        {
            errors["aiModel"] = [$"Tên model tối đa {EditorialStandard.AiModelMaxLength} ký tự."];
        }

        if (errors.Count > 0)
        {
            return Error.Validation("content.invalid_standards", "Cấu hình tiêu chuẩn bài viết chưa hợp lệ.", errors);
        }

        EditorialStandard s = await GetOrCreateEntityAsync(ct);
        s.TitleMinWords = input.TitleMinWords;
        s.TitleMaxWords = input.TitleMaxWords;
        s.TitleMaxChars = input.TitleMaxChars;
        s.SeoTitleMinWords = input.SeoTitleMinWords;
        s.SeoTitleMaxWords = input.SeoTitleMaxWords;
        s.SeoTitleMinChars = input.SeoTitleMinChars;
        s.SeoTitleMaxChars = input.SeoTitleMaxChars;
        s.SeoDescMinWords = input.SeoDescMinWords;
        s.SeoDescMaxWords = input.SeoDescMaxWords;
        s.SeoDescMinChars = input.SeoDescMinChars;
        s.SeoDescMaxChars = input.SeoDescMaxChars;
        s.ExcerptMinWords = input.ExcerptMinWords;
        s.ExcerptMaxWords = input.ExcerptMaxWords;
        s.BodyMinWords = input.BodyMinWords;
        s.BodyMaxWords = input.BodyMaxWords;
        s.MaxParagraphWords = input.MaxParagraphWords;
        s.MinH2Count = input.MinH2Count;
        s.RequireQuestionH2 = input.RequireQuestionH2;
        s.MinFaqCount = input.MinFaqCount;
        s.MinKeyPoints = input.MinKeyPoints;
        s.RequireCallout = input.RequireCallout;
        s.RequireInternalLinkOrCta = input.RequireInternalLinkOrCta;
        s.RequireCoverImage = input.RequireCoverImage;
        s.ForbiddenWords = forbidden;
        s.BrandGuidelines = guidelines;
        s.DailyEnabled = input.DailyEnabled;
        s.DailyHourVn = input.DailyHourVn;
        s.DailyQuota = input.DailyQuota;
        s.AutoSuggestTopicWhenQueueEmpty = input.AutoSuggestTopicWhenQueueEmpty;
        s.DefaultPostType = postType;
        s.DefaultTopicId = input.DefaultTopicId;
        s.AiModel = aiModel;
        s.UpdatedAt = _clock.GetUtcNow();
        s.UpdatedBy = userId;

        await _db.SaveChangesAsync(ct);
        return ToView(s);
    }

    // ---------- Hàng đợi chủ đề AI ----------

    public async Task<Result<IReadOnlyList<AiTopicView>>> ListTopicsAsync(string? status, int limit, CancellationToken ct)
    {
        IQueryable<AiTopicItem> q = _db.Set<AiTopicItem>().AsNoTracking();
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!SnakeCaseEnumConverter<AiTopicStatus>.TryFromProvider(status.Trim(), out AiTopicStatus st))
            {
                return Error.Validation("content.invalid_status", "Trạng thái hàng đợi: queued, generating, completed hoặc failed.");
            }

            q = q.Where(x => x.Status == st);
        }

        limit = Math.Clamp(limit, 1, 200);
        List<AiTopicItem> items = await q
            .OrderBy(x => x.Status == AiTopicStatus.Queued ? 0 : x.Status == AiTopicStatus.Generating ? 1 : x.Status == AiTopicStatus.Failed ? 2 : 3)
            .ThenByDescending(x => x.Priority)
            .ThenByDescending(x => x.CreatedAt)
            .Take(limit)
            .ToListAsync(ct);

        List<Guid> postIds = items.Where(x => x.GeneratedPostId != null).Select(x => x.GeneratedPostId!.Value).Distinct().ToList();
        var postLookup = postIds.Count == 0
            ? new Dictionary<Guid, (string Title, string Slug)>()
            : (await _db.Set<Post>().IgnoreQueryFilters().AsNoTracking()
                .Where(p => postIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Title, p.Slug })
                .ToListAsync(ct))
                .ToDictionary(p => p.Id, p => (p.Title, p.Slug));

        return items.Select(x =>
        {
            (string Title, string Slug)? p = x.GeneratedPostId is { } pid && postLookup.TryGetValue(pid, out var found) ? found : null;
            return MapTopic(x, p?.Title, p?.Slug);
        }).ToList();
    }

    public async Task<Result<IReadOnlyList<AiTopicView>>> AddTopicsAsync(AddAiTopicsCommand cmd, CancellationToken ct)
    {
        var rawList = new List<string>();
        if (!string.IsNullOrWhiteSpace(cmd.Keyword))
        {
            rawList.Add(cmd.Keyword);
        }

        if (cmd.Keywords is not null)
        {
            rawList.AddRange(cmd.Keywords);
        }

        List<string> keywords = rawList
            .SelectMany(k => (k ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Select(k => k.Trim())
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (keywords.Count == 0)
        {
            return Error.Validation("content.invalid_ai_topic", "Nhập ít nhất một từ khoá hoặc chủ đề cho AI.");
        }

        if (keywords.Count > 50 || keywords.Any(k => k.Length > AiTopicItem.KeywordMaxLength))
        {
            return Error.Validation("content.invalid_ai_topic", $"Tối đa 50 chủ đề mỗi lần thêm, mỗi chủ đề ≤ {AiTopicItem.KeywordMaxLength} ký tự.");
        }

        EditorialStandard std = await GetOrCreateEntityAsync(ct);
        PostType type = std.DefaultPostType;
        if (!string.IsNullOrWhiteSpace(cmd.PostType) && !PublicContentHandler.TryParseType(cmd.PostType.Trim(), out type))
        {
            return Error.Validation("content.invalid_type", "Loại nội dung không hợp lệ.");
        }

        Guid? topicId = cmd.TopicId ?? (type == std.DefaultPostType ? std.DefaultTopicId : null);
        if (topicId is { } tid && !await _db.Set<Topic>().AnyAsync(t => t.Id == tid && t.PostType == type, ct))
        {
            return Error.Validation("content.invalid_topic", "Chủ đề không tồn tại hoặc khác loại nội dung.");
        }

        string? hint = string.IsNullOrWhiteSpace(cmd.PromptHint) ? null : cmd.PromptHint.Trim();
        if (hint is { Length: > AiTopicItem.PromptHintMaxLength })
        {
            return Error.Validation("content.invalid_ai_topic", $"Gợi ý triển khai tối đa {AiTopicItem.PromptHintMaxLength} ký tự.");
        }

        var created = new List<AiTopicItem>(keywords.Count);
        foreach (string kw in keywords)
        {
            var item = new AiTopicItem(kw, type)
            {
                PromptHint = hint,
                TopicId = topicId,
                Priority = cmd.Priority,
                ScheduledFor = cmd.ScheduledFor,
            };
            _db.Add(item);
            created.Add(item);
        }

        await _db.SaveChangesAsync(ct);
        return created.Select(x => MapTopic(x, null, null)).ToList();
    }

    public async Task<Result<AiTopicView>> RetryTopicAsync(Guid id, CancellationToken ct)
    {
        AiTopicItem? item = await _db.Set<AiTopicItem>().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return Error.NotFound("content.ai_topic_not_found", "Không tìm thấy mục chủ đề AI.");
        }

        item.Status = AiTopicStatus.Queued;
        item.LastError = null;
        await _db.SaveChangesAsync(ct);
        return MapTopic(item, null, null);
    }

    public async Task<Result> DeleteTopicAsync(Guid id, CancellationToken ct)
    {
        AiTopicItem? item = await _db.Set<AiTopicItem>().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return Error.NotFound("content.ai_topic_not_found", "Không tìm thấy mục chủ đề AI.");
        }

        _db.Remove(item);
        await _db.SaveChangesAsync(ct);
        return Result.Success();
    }

    private EditorialStandardsView ToView(EditorialStandard s)
        => new(
            s.TitleMinWords, s.TitleMaxWords, s.TitleMaxChars,
            s.SeoTitleMinWords, s.SeoTitleMaxWords, s.SeoTitleMinChars, s.SeoTitleMaxChars,
            s.SeoDescMinWords, s.SeoDescMaxWords, s.SeoDescMinChars, s.SeoDescMaxChars,
            s.ExcerptMinWords, s.ExcerptMaxWords,
            s.BodyMinWords, s.BodyMaxWords, s.MaxParagraphWords,
            s.MinH2Count, s.RequireQuestionH2, s.MinFaqCount, s.MinKeyPoints,
            s.RequireCallout, s.RequireInternalLinkOrCta, s.RequireCoverImage,
            s.ForbiddenWords, s.BrandGuidelines,
            s.DailyEnabled, s.DailyHourVn, s.DailyQuota, s.AutoSuggestTopicWhenQueueEmpty,
            AdminPostsHandler.TypeName(s.DefaultPostType), s.DefaultTopicId, s.AiModel,
            s.LastDailyRunAt, s.UpdatedAt,
            GeminiConfigured: !string.IsNullOrWhiteSpace(_options.Ai.ApiKey),
            IngestApiKeyConfigured: !string.IsNullOrWhiteSpace(_options.Ai.IngestApiKey));

    private static AiTopicView MapTopic(AiTopicItem x, string? postTitle, string? postSlug)
        => new(
            x.Id, x.Keyword, x.PromptHint,
            AdminPostsHandler.TypeName(x.PostType), x.TopicId, x.Priority, x.ScheduledFor,
            SnakeCaseEnumConverter<AiTopicStatus>.ToProvider(x.Status),
            x.GeneratedPostId, postTitle, postSlug, x.LastError,
            x.CreatedAt, x.UpdatedAt);

    private static void CheckRange(Dictionary<string, string[]> errors, string field, int min, int max, int floor, int ceiling, string label)
    {
        if (min < floor || max > ceiling || min > max)
        {
            errors[field] = [$"{label} phải nằm trong khoảng {floor}–{ceiling} và tối thiểu ≤ tối đa."];
        }
    }
}
