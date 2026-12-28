using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Modules.Content.Domain;
using server.Modules.Content.Features.Admin;
using server.Modules.Content.Features.Public;
using server.Modules.Identity.Contracts;
using server.Shared.Results;

namespace server.Modules.Content.Features.Ai;

public sealed record ExternalBase64ImageRequest(string? Base64, string? Alt);

public sealed record ExternalAiDraftRequest(
    string? Type,
    string? Slug,
    string? Title,
    string? TargetKeyword,
    string? Excerpt,
    string? Label,
    string? SeoTitle,
    string? SeoDescription,
    List<string>? KeyPoints,
    Guid? TopicId,
    string? TopicSlug,
    JsonElement? Blocks,
    string? Markdown,
    Guid? CoverMediaId,
    string? CoverImageBase64,
    string? CoverImageAlt);

public sealed record ExternalAiDraftResponse(
    Guid Id,
    string Type,
    string Slug,
    string Status,
    string Source,
    short QualityScore,
    bool PassedStandards,
    Guid? CoverMediaId,
    string? CoverImageUrl,
    JsonElement QualityReport);

/// <summary>
/// Xử lý API tích hợp ngoài (<c>POST /api/integrations/content/ai-drafts</c> và <c>/media</c>) xác thực bằng <c>X-Content-Api-Key</c>.
/// Cho phép n8n, Make.com, script AI tự động đẩy bài viết (Markdown hoặc JSON blocks) và ảnh thô &gt; 2 MB vào hệ thống:
/// server tự động giải mã &amp; nén ảnh xuống WebP ≤ 2 MB, chấm điểm tiêu chuẩn số chữ, và xếp bài vào hàng chờ <c>pending_review</c>.
/// </summary>
public sealed class AiContentIngestHandler
{
    public const string ApiKeyHeader = "X-Content-Api-Key";

    private static readonly JsonSerializerOptions JsonWeb = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _db;
    private readonly AdminPostsHandler _posts;
    private readonly AdminMediaHandler _media;
    private readonly IUserProfiles _users;
    private readonly ContentOptions _options;

    internal AiContentIngestHandler(
        AppDbContext db,
        AdminPostsHandler posts,
        AdminMediaHandler media,
        IUserProfiles users,
        IOptions<ContentOptions> options)
    {
        _db = db;
        _posts = posts;
        _media = media;
        _users = users;
        _options = options.Value;
    }

    public Result ValidateApiKey(string? providedKey)
    {
        string configured = (_options.Ai.IngestApiKey ?? "").Trim();
        if (string.IsNullOrEmpty(configured))
        {
            return Error.BusinessRule("content.ai_ingest_unconfigured",
                "API tích hợp ngoài chưa được bật (thiếu cấu hình CONTENT_AI_INGEST_KEY hoặc Content:Ai:IngestApiKey).");
        }

        if (string.IsNullOrWhiteSpace(providedKey))
        {
            return Error.Unauthorized("content.ai_ingest_unauthorized",
                $"Thiếu hoặc sai khoá xác thực ({ApiKeyHeader}).");
        }

        byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
        byte[] actualHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedKey.Trim()));
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
        {
            return Error.Unauthorized("content.ai_ingest_unauthorized",
                $"Khoá xác thực {ApiKeyHeader} không hợp lệ.");
        }

        return Result.Success();
    }

    public async Task<Result<MediaView>> UploadExternalMediaAsync(Stream stream, long? length, string? alt, CancellationToken ct)
    {
        Result<Guid> author = await ResolveSystemAuthorAsync(ct);
        if (author.IsFailure)
        {
            return author.Error;
        }

        return await _media.UploadAsync(stream, length, alt, author.Value, ct);
    }

    public async Task<Result<MediaView>> UploadBase64MediaAsync(string? base64Input, string? alt, CancellationToken ct)
    {
        Result<byte[]> decoded = DecodeBase64Image(base64Input);
        if (decoded.IsFailure)
        {
            return decoded.Error;
        }

        using var ms = new MemoryStream(decoded.Value, writable: false);
        return await UploadExternalMediaAsync(ms, decoded.Value.Length, alt, ct);
    }

    public async Task<Result<ExternalAiDraftResponse>> IngestDraftAsync(ExternalAiDraftRequest req, CancellationToken ct)
    {
        Result<Guid> authorResult = await ResolveSystemAuthorAsync(ct);
        if (authorResult.IsFailure)
        {
            return authorResult.Error;
        }

        Guid authorId = authorResult.Value;
        EditorialStandard std = await _db.Set<EditorialStandard>().AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == EditorialStandard.DefaultId, ct) ?? new EditorialStandard();

        PostType postType = std.DefaultPostType;
        if (!string.IsNullOrWhiteSpace(req.Type) && !PublicContentHandler.TryParseType(req.Type.Trim(), out postType))
        {
            return Error.Validation("content.invalid_type", "Loại bài viết không hợp lệ (news, solution, training, resource, glossary, page).");
        }

        string title = (req.Title ?? "").Trim();
        if (title.Length is < 1 or > Post.TitleMaxLength)
        {
            return Error.Validation("content.invalid_post", $"Tiêu đề bắt buộc, từ 1 đến {Post.TitleMaxLength} ký tự.");
        }

        string blocksJson;
        if (req.Blocks is { ValueKind: JsonValueKind.Array } arr && arr.GetArrayLength() > 0)
        {
            blocksJson = arr.GetRawText();
        }
        else if (!string.IsNullOrWhiteSpace(req.Markdown))
        {
            blocksJson = MarkdownBlocksParser.ToBlocksJson(req.Markdown);
        }
        else
        {
            return Error.Validation("content.invalid_post", "Cần truyền nội dung bài viết qua trường 'markdown' hoặc mảng khối 'blocks'.");
        }

        BlocksCheck blockCheck = ContentBlocks.Validate(blocksJson);
        if (!blockCheck.IsValid)
        {
            return Error.Validation("content.invalid_blocks",
                $"Cấu trúc khối nội dung không hợp lệ: {string.Join("; ", blockCheck.Errors.Take(10))}");
        }

        if (blockCheck.MediaIds.Count > 0)
        {
            List<Guid> ids = [.. blockCheck.MediaIds];
            int found = await _db.Set<MediaFile>().CountAsync(m => ids.Contains(m.Id), ct);
            if (found != ids.Count)
            {
                return Error.Validation("content.invalid_blocks", "Có khối ảnh tham chiếu mediaId không tồn tại trong thư viện.");
            }
        }

        // Xử lý ảnh bìa: hỗ trợ truyền sẵn coverMediaId hoặc gửi thẳng coverImageBase64 (> 2 MB sẽ tự giải mã & nén xuống <= 2 MB).
        Guid? coverMediaId = req.CoverMediaId;
        string? coverUrl = null;
        if (!string.IsNullOrWhiteSpace(req.CoverImageBase64))
        {
            Result<MediaView> uploadedCover = await UploadBase64MediaAsync(req.CoverImageBase64, req.CoverImageAlt, ct);
            if (uploadedCover.IsFailure)
            {
                return uploadedCover.Error;
            }

            coverMediaId = uploadedCover.Value.Id;
            coverUrl = uploadedCover.Value.Url;
        }
        else if (coverMediaId is { } cid)
        {
            MediaFile? existingMedia = await _db.Set<MediaFile>().AsNoTracking().SingleOrDefaultAsync(m => m.Id == cid, ct);
            if (existingMedia is null)
            {
                return Error.Validation("content.invalid_media", "coverMediaId không tồn tại hoặc đã bị xoá.");
            }

            string baseUrl = _options.MediaBaseUrl.EndsWith('/') ? _options.MediaBaseUrl : _options.MediaBaseUrl + "/";
            coverUrl = baseUrl + existingMedia.RelativePath;
        }

        Guid? topicId = req.TopicId;
        if (topicId is null && !string.IsNullOrWhiteSpace(req.TopicSlug))
        {
            string tSlug = req.TopicSlug.Trim();
            topicId = await _db.Set<Topic>().AsNoTracking()
                .Where(t => t.PostType == postType && t.Slug == tSlug)
                .Select(t => (Guid?)t.Id)
                .FirstOrDefaultAsync(ct);
        }
        else if (topicId is { } tid && !await _db.Set<Topic>().AnyAsync(t => t.Id == tid && t.PostType == postType, ct))
        {
            return Error.Validation("content.invalid_topic", "topicId không tồn tại hoặc khác loại bài viết.");
        }

        topicId ??= postType == std.DefaultPostType ? std.DefaultTopicId : null;

        List<string> keyPoints = (req.KeyPoints ?? [])
            .Select(k => k?.Trim() ?? "")
            .Where(k => k.Length > 0)
            .Select(k => k.Length <= Post.KeyPointMaxLength ? k : k[..Post.KeyPointMaxLength])
            .Take(Post.MaxKeyPoints)
            .ToList();

        string? excerpt = TrimMax(req.Excerpt, Post.ExcerptMaxLength);
        string? label = TrimMax(req.Label, Post.LabelMaxLength);
        string? seoTitle = TrimMax(req.SeoTitle, Post.SeoTitleMaxLength);
        string? seoDesc = TrimMax(req.SeoDescription, Post.SeoDescriptionMaxLength);
        string? targetKw = TrimMax(req.TargetKeyword, Post.TargetKeywordMaxLength);
        string? coverAlt = TrimMax(req.CoverImageAlt, 200);

        EditorialEvaluation eval = EditorialStandardValidator.Evaluate(
            std, title, excerpt, seoTitle, seoDesc, keyPoints, blocksJson, targetKw, hasCover: coverMediaId is not null);
        string reportJson = JsonSerializer.Serialize(eval, JsonWeb);

        string slugSeed = !string.IsNullOrWhiteSpace(req.Slug) ? req.Slug.Trim() : title;
        string uniqueSlug = await _posts.EnsureUniqueSlugAsync(postType, slugSeed, ct);

        var post = new Post(postType, uniqueSlug, title, authorId)
        {
            TopicId = topicId,
            Excerpt = excerpt,
            Label = label,
            Blocks = blocksJson,
            KeyPoints = keyPoints,
            CoverMediaId = coverMediaId,
            CoverImageAlt = coverAlt,
            SeoTitle = seoTitle,
            SeoDescription = seoDesc,
            TargetKeyword = targetKw,
            Status = PostStatus.PendingReview,
            Source = PostSource.AiApi,
            ReadingMinutes = blockCheck.PlainText.Length > 0 ? ContentBlocks.ReadingMinutes(blockCheck.PlainText) : null,
            QualityScore = eval.Score,
            QualityReport = reportJson,
        };

        _db.Add(post);
        _db.Add(new PostRevision(post, authorId));
        await _db.SaveChangesAsync(ct);

        using JsonDocument reportDoc = JsonDocument.Parse(reportJson);
        return new ExternalAiDraftResponse(
            post.Id,
            AdminPostsHandler.TypeName(post.PostType),
            post.Slug,
            AdminPostsHandler.StatusName(post.Status),
            AdminPostsHandler.SourceName(post.Source),
            eval.Score,
            eval.Passed,
            coverMediaId,
            coverUrl,
            reportDoc.RootElement.Clone());
    }

    private async Task<Result<Guid>> ResolveSystemAuthorAsync(CancellationToken ct)
    {
        UserProfileRef? admin = await _users.GetOldestActiveAdminAsync(ct);
        return admin is not null
            ? admin.Id
            : Error.BusinessRule("content.no_admin_author", "Chưa có tài khoản quản trị viên hoạt động để gán tác giả.");
    }

    internal static Result<byte[]> DecodeBase64Image(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return Error.Validation("content.invalid_media", "Dữ liệu ảnh base64 trống.");
        }

        string clean = input.Trim();
        int comma = clean.IndexOf(',');
        if (clean.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
        {
            clean = clean[(comma + 1)..].Trim();
        }

        // Ước lượng nhanh trước khi cấp phát bộ nhớ: 20 MB nhị phân ~ 27.96 MB chuỗi base64.
        if (clean.Length > (MediaFile.MaxUploadInputBytes * 4 / 3) + 1024)
        {
            return Error.Validation("content.invalid_media",
                $"Ảnh gốc vượt quá giới hạn {MediaFile.MaxUploadInputBytes / 1024 / 1024} MB.");
        }

        try
        {
            byte[] bytes = Convert.FromBase64String(clean);
            if (bytes.Length == 0 || bytes.Length > MediaFile.MaxUploadInputBytes)
            {
                return Error.Validation("content.invalid_media",
                    $"Ảnh gốc tối đa {MediaFile.MaxUploadInputBytes / 1024 / 1024} MB.");
            }

            return bytes;
        }
        catch (FormatException)
        {
            return Error.Validation("content.invalid_media", "Chuỗi base64 của ảnh không hợp lệ.");
        }
    }

    private static string? TrimMax(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return null;
        }

        string t = s.Trim();
        return t.Length <= max ? t : t[..max].TrimEnd();
    }
}
