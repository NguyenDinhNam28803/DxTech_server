using System.Net.Http.Json;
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

public sealed record GenerateAiPostCommand(
    Guid? QueueItemId = null,
    string? Keyword = null,
    string? PromptHint = null,
    string? PostType = null,
    Guid? TopicId = null);

public sealed record GeneratedAiPostResult(
    AdminPostView Post,
    short QualityScore,
    bool PassedStandards,
    int SelfCorrectionRounds);

/// <summary>
/// Trình viết bài tự động qua Google Gemini API (<c>generateContent</c>, JSON output).
/// Áp chặt tiêu chuẩn số chữ (Tiêu đề, SEO Title, SEO Description, Tóm tắt, Nội dung thân bài) do Admin cấu hình,
/// tự động chạy 1 vòng hiệu chỉnh nếu bản nháp đầu tiên lệch chuẩn số chữ, và luôn đưa bài vào hàng chờ <c>pending_review</c>.
/// </summary>
public sealed class GeminiContentGenerator
{
    private static readonly JsonSerializerOptions JsonWeb = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly AppDbContext _db;
    private readonly AdminPostsHandler _posts;
    private readonly AdminAiContentHandler _aiAdmin;
    private readonly IUserProfiles _users;
    private readonly ContentOptions _options;
    private readonly ILogger<GeminiContentGenerator> _logger;

    internal GeminiContentGenerator(
        HttpClient http,
        AppDbContext db,
        AdminPostsHandler posts,
        AdminAiContentHandler aiAdmin,
        IUserProfiles users,
        IOptions<ContentOptions> options,
        ILogger<GeminiContentGenerator> logger)
    {
        _http = http;
        _db = db;
        _posts = posts;
        _aiAdmin = aiAdmin;
        _users = users;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<Result<GeneratedAiPostResult>> GenerateAsync(
        GenerateAiPostCommand cmd,
        Guid? triggeredByUserId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.Ai.ApiKey))
        {
            return Error.BusinessRule("content.gemini_unconfigured",
                "Chưa cấu hình GEMINI_API_KEY (hoặc Content:Ai:ApiKey) trên máy chủ.");
        }

        Guid authorId;
        if (triggeredByUserId is { } uid)
        {
            authorId = uid;
        }
        else
        {
            UserProfileRef? admin = await _users.GetOldestActiveAdminAsync(ct);
            if (admin is null)
            {
                return Error.BusinessRule("content.no_admin_author",
                    "Chưa có tài khoản quản trị viên hoạt động để gán tác giả cho bài viết AI.");
            }

            authorId = admin.Id;
        }

        EditorialStandard std = await _aiAdmin.GetOrCreateEntityAsync(ct);
        AiTopicItem? queueItem = null;
        if (cmd.QueueItemId is { } qid)
        {
            queueItem = await _db.Set<AiTopicItem>().SingleOrDefaultAsync(x => x.Id == qid, ct);
            if (queueItem is null)
            {
                return Error.NotFound("content.ai_topic_not_found", "Không tìm thấy chủ đề trong hàng đợi AI.");
            }

            queueItem.Status = AiTopicStatus.Generating;
            queueItem.LastError = null;
            await _db.SaveChangesAsync(ct);
        }

        try
        {
            PostType postType = queueItem?.PostType ?? std.DefaultPostType;
            if (!string.IsNullOrWhiteSpace(cmd.PostType) && PublicContentHandler.TryParseType(cmd.PostType.Trim(), out PostType parsedType))
            {
                postType = parsedType;
            }

            Guid? topicId = cmd.TopicId ?? queueItem?.TopicId ?? (postType == std.DefaultPostType ? std.DefaultTopicId : null);
            if (topicId is { } tid && !await _db.Set<Topic>().AnyAsync(t => t.Id == tid && t.PostType == postType, ct))
            {
                topicId = null;
            }

            string? keyword = !string.IsNullOrWhiteSpace(cmd.Keyword)
                ? cmd.Keyword.Trim()
                : queueItem?.Keyword;
            string? hint = !string.IsNullOrWhiteSpace(cmd.PromptHint)
                ? cmd.PromptHint.Trim()
                : queueItem?.PromptHint;

            List<string> recentTitles = await _db.Set<Post>().AsNoTracking()
                .OrderByDescending(p => p.CreatedAt)
                .Take(25)
                .Select(p => p.Title)
                .ToListAsync(ct);

            string systemPrompt = BuildSystemInstruction(std);
            string userPrompt = BuildInitialUserPrompt(std, postType, keyword, hint, recentTitles);
            string model = string.IsNullOrWhiteSpace(std.AiModel) ? _options.Ai.DefaultModel : std.AiModel.Trim();

            Result<string> firstRaw = await CallGeminiJsonAsync(model, systemPrompt, userPrompt, ct);
            if (firstRaw.IsFailure)
            {
                await MarkQueueFailedAsync(queueItem, firstRaw.Error.Message, ct);
                return firstRaw.Error;
            }

            Result<CompiledDraft> firstAttempt = CompileGeminiJson(std, firstRaw.Value, keyword);
            if (firstAttempt.IsFailure)
            {
                await MarkQueueFailedAsync(queueItem, firstAttempt.Error.Message, ct);
                return firstAttempt.Error;
            }

            CompiledDraft best = firstAttempt.Value;
            int correctionRounds = 0;

            if (!best.Evaluation.Passed)
            {
                string deficits = EditorialStandardValidator.BuildCorrectionPrompt(best.Evaluation);
                if (!string.IsNullOrWhiteSpace(deficits))
                {
                    string revisionPrompt = $"""
                        Bản nháp JSON đầu tiên của bạn đạt {best.Evaluation.Score}/100 điểm nhưng CHƯA ĐẠT đủ các tiêu chuẩn bắt buộc sau của quản trị viên:
                        {deficits}

                        Dưới đây là bản JSON vừa viết:
                        {firstRaw.Value}

                        Hãy hiệu chỉnh lại toàn bộ bài viết (mở rộng hoặc rút gọn câu chữ tự nhiên, chính xác, không lặp ý) để ĐẠT 100% các thông số số chữ & cấu trúc trên. Chỉ trả về một JSON hợp lệ theo đúng schema ban đầu.
                        """;

                    Result<string> secondRaw = await CallGeminiJsonAsync(model, systemPrompt, revisionPrompt, ct);
                    if (secondRaw.IsSuccess)
                    {
                        Result<CompiledDraft> secondAttempt = CompileGeminiJson(std, secondRaw.Value, best.TargetKeyword);
                        if (secondAttempt.IsSuccess)
                        {
                            correctionRounds = 1;
                            if (secondAttempt.Value.Evaluation.Passed || secondAttempt.Value.Evaluation.Score >= best.Evaluation.Score)
                            {
                                best = secondAttempt.Value;
                            }
                        }
                    }
                }
            }

            string uniqueSlug = await _posts.EnsureUniqueSlugAsync(postType, best.SlugCandidate, ct);
            var post = new Post(postType, uniqueSlug, best.Title, authorId)
            {
                TopicId = topicId,
                Excerpt = best.Excerpt,
                Label = best.Label,
                Blocks = best.BlocksJson,
                KeyPoints = best.KeyPoints,
                SeoTitle = best.SeoTitle,
                SeoDescription = best.SeoDescription,
                TargetKeyword = best.TargetKeyword,
                Status = PostStatus.PendingReview,
                Source = PostSource.AiDaily,
                ReadingMinutes = ContentBlocks.ReadingMinutes(best.PlainText),
                QualityScore = best.Evaluation.Score,
                QualityReport = JsonSerializer.Serialize(best.Evaluation, JsonWeb),
            };

            _db.Add(post);
            _db.Add(new PostRevision(post, authorId));

            if (queueItem is not null)
            {
                queueItem.Status = AiTopicStatus.Completed;
                queueItem.GeneratedPostId = post.Id;
                queueItem.LastError = null;
            }

            await _db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Gemini generated pending_review post {PostId} ({Slug}) score={Score}/100 passed={Passed} rounds={Rounds}",
                post.Id, post.Slug, best.Evaluation.Score, best.Evaluation.Passed, correctionRounds);

            return new GeneratedAiPostResult(
                AdminPostsHandler.View(post),
                best.Evaluation.Score,
                best.Evaluation.Passed,
                correctionRounds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Gemini article generation failed");
            await MarkQueueFailedAsync(queueItem, ex.Message, ct);
            return Error.BusinessRule("content.gemini_failed", $"Sinh bài AI thất bại: {ex.Message}");
        }
    }

    private async Task MarkQueueFailedAsync(AiTopicItem? item, string reason, CancellationToken ct)
    {
        if (item is null)
        {
            return;
        }

        item.Status = AiTopicStatus.Failed;
        item.LastError = reason.Length <= AiTopicItem.ErrorMaxLength ? reason : reason[..AiTopicItem.ErrorMaxLength];
        await _db.SaveChangesAsync(ct);
    }

    internal static string BuildSystemInstruction(EditorialStandard std)
    {
        string forbiddenLine = std.ForbiddenWords.Count > 0
            ? $"TUYỆT ĐỐI KHÔNG dùng các từ/cụm từ cấm sau: {string.Join(", ", std.ForbiddenWords)}."
            : "Không dùng ngôn từ phóng đại, giật tít sai sự thật.";

        string brandLine = string.IsNullOrWhiteSpace(std.BrandGuidelines)
            ? "Giọng văn chuyên gia công nghệ B2B của DXTechs: thực chiến, rõ ràng, chuẩn thuật ngữ phần mềm bản quyền, chuyển đổi số, ERP/MES, hạ tầng & bảo mật doanh nghiệp Việt Nam."
            : std.BrandGuidelines!;

        return $$"""
            Bạn là Biên tập viên trưởng mảng Công nghệ & Chuyển đổi số của DXTechs (dxtechs.com).
            {{brandLine}}
            {{forbiddenLine}}

            TIÊU CHUẨN SỐ CHỮ VÀ CẤU TRÚC BẮT BUỘC (tính theo tiếng/chữ cách nhau bởi khoảng trắng):
            1. Tiêu đề chính (title): từ {{std.TitleMinWords}} đến {{std.TitleMaxWords}} chữ, tối đa {{std.TitleMaxChars}} ký tự.
            2. Tiêu đề SEO (seoTitle): từ {{std.SeoTitleMinWords}} đến {{std.SeoTitleMaxWords}} chữ, {{std.SeoTitleMinChars}}–{{std.SeoTitleMaxChars}} ký tự.
            3. Mô tả SEO (seoDescription): từ {{std.SeoDescMinWords}} đến {{std.SeoDescMaxWords}} chữ, {{std.SeoDescMinChars}}–{{std.SeoDescMaxChars}} ký tự.
            4. Tóm tắt mở đầu (excerpt): từ {{std.ExcerptMinWords}} đến {{std.ExcerptMaxWords}} chữ.
            5. Tổng nội dung thân bài (sections + callout + faqs): từ {{std.BodyMinWords}} đến {{std.BodyMaxWords}} chữ; mỗi đoạn văn (paragraph) KHÔNG vượt quá {{std.MaxParagraphWords}} chữ.
            6. Bố cục: tối thiểu {{Math.Max(1, std.MinH2Count)}} mục lớn H2{{(std.RequireQuestionH2 ? " (ít nhất 1 tiêu đề H2 đặt dạng câu hỏi tự nhiên có dấu ? hoặc 'là gì / như thế nào / vì sao')" : "")}}, tối thiểu {{std.MinKeyPoints}} ý chính (keyPoints), {{(std.RequireCallout ? "1 khối ghi chú callout, " : "")}}tối thiểu {{std.MinFaqCount}} câu Hỏi–Đáp (faqs){{(std.RequireInternalLinkOrCta ? ", kèm liên kết nội bộ (/giai-phap, /san-pham, /lien-he, /tin-tuc) và khối nút CTA" : "")}}.
            7. Định dạng chữ trong paragraphs/bullets/callout/faqs: chỉ dùng văn bản thuần kết hợp **in đậm**, *in nghiêng*, [văn bản neo](/duong-dan-noi-bo). KHÔNG dùng thẻ HTML.
            """;
    }

    internal static string BuildInitialUserPrompt(
        EditorialStandard std,
        PostType type,
        string? keyword,
        string? promptHint,
        IReadOnlyList<string> recentTitles)
    {
        string typeVi = type switch
        {
            PostType.Solution => "Bài phân tích giải pháp doanh nghiệp",
            PostType.Training => "Bài chuyên đề đào tạo năng lực số",
            PostType.Resource => "Tài liệu hướng dẫn chuyên môn",
            PostType.Glossary => "Bài giải thích thuật ngữ CNTT chuyên sâu",
            _ => "Bài tin tức & kiến thức công nghệ ứng dụng",
        };

        string topicDirective = string.IsNullOrWhiteSpace(keyword)
            ? "Hãy tự chọn 1 chủ đề/từ khoá trọng tâm mới mẻ, thiết thực cho doanh nghiệp Việt Nam về một trong các mảng: phần mềm bản quyền doanh nghiệp, triển khai ERP/MES, bảo mật dữ liệu & an toàn thông tin, tối ưu quy trình vận hành bằng AI hoặc hạ tầng Cloud — KHÔNG trùng lặp với danh sách bài gần đây."
            : $"Từ khoá / Chủ đề trọng tâm bắt buộc: \"{keyword}\". Đảm bảo cụm từ khoá xuất hiện tự nhiên trong Tiêu đề, SEO Title và nội dung thân bài.";

        string hintDirective = string.IsNullOrWhiteSpace(promptHint) ? "" : $"\nYêu cầu chi tiết thêm từ biên tập viên: {promptHint}";
        string recentBlock = recentTitles.Count == 0
            ? ""
            : "\nCác tiêu đề đã có gần đây (tránh lặp lại):\n- " + string.Join("\n- ", recentTitles.Take(15));

        return $$"""
            Loại bài: {{typeVi}}.
            {{topicDirective}}{{hintDirective}}{{recentBlock}}

            Trả về ĐÚNG MỘT đối tượng JSON theo cấu trúc sau (không bọc markdown):
            {
              "targetKeyword": "từ khoá chính của bài",
              "title": "Tiêu đề bài viết ({{std.TitleMinWords}}-{{std.TitleMaxWords}} chữ)",
              "slug": "slug-khong-dau-ngan-gon",
              "label": "NHÃN NGẮN IN HOA (VD: CHUYỂN ĐỔI SỐ, BẢO MẬT, HƯỚNG DẪN)",
              "excerpt": "Đoạn tóm tắt ({{std.ExcerptMinWords}}-{{std.ExcerptMaxWords}} chữ)",
              "seoTitle": "Tiêu đề SEO ({{std.SeoTitleMinWords}}-{{std.SeoTitleMaxWords}} chữ, {{std.SeoTitleMinChars}}-{{std.SeoTitleMaxChars}} ký tự)",
              "seoDescription": "Mô tả SEO ({{std.SeoDescMinWords}}-{{std.SeoDescMaxWords}} chữ, {{std.SeoDescMinChars}}-{{std.SeoDescMaxChars}} ký tự)",
              "keyPoints": ["Ý chính 1", "Ý chính 2", "Ý chính 3"],
              "callout": { "tone": "info", "text": "Ghi chú thực tế quan trọng hỗ trợ **in đậm** và [liên kết](/giai-phap)" },
              "sections": [
                {
                  "heading": "Tiêu đề mục H2",
                  "level": 2,
                  "paragraphs": ["Đoạn văn phân tích chi tiết (mỗi đoạn <= {{std.MaxParagraphWords}} chữ)..."],
                  "bullets": ["Điểm liệt kê cụ thể 1", "Điểm liệt kê cụ thể 2"]
                }
              ],
              "faqs": [
                { "question": "Câu hỏi thường gặp?", "answer": "Câu trả lời trực diện, rõ ràng." }
              ],
              "cta": { "label": "Đăng ký tư vấn giải pháp cùng DXTechs", "href": "/lien-he" }
            }
            """;
    }

    private async Task<Result<string>> CallGeminiJsonAsync(string model, string systemInstruction, string userPrompt, CancellationToken ct)
    {
        string baseUrl = _options.Ai.ApiBaseUrl.TrimEnd('/');
        string endpoint = $"{baseUrl}/models/{Uri.EscapeDataString(model)}:generateContent";

        var payload = new
        {
            systemInstruction = new
            {
                parts = new[] { new { text = systemInstruction } },
            },
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new[] { new { text = userPrompt } },
                },
            },
            generationConfig = new
            {
                temperature = 0.65,
                responseMimeType = "application/json",
            },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payload),
        };
        req.Headers.TryAddWithoutValidation("x-goog-api-key", _options.Ai.ApiKey.Trim());

        using HttpResponseMessage res = await _http.SendAsync(req, ct);
        string rawBody = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            _logger.LogWarning("Gemini API returned HTTP {Status}: {Body}", (int)res.StatusCode, Truncate(rawBody, 500));
            return Error.BusinessRule("content.gemini_http_error",
                $"Gemini API trả lỗi HTTP {(int)res.StatusCode} cho model '{model}'. Kiểm tra GEMINI_API_KEY và tên model.");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.TryGetProperty("candidates", out JsonElement candidates)
                && candidates.ValueKind == JsonValueKind.Array
                && candidates.GetArrayLength() > 0)
            {
                JsonElement first = candidates[0];
                if (first.TryGetProperty("content", out JsonElement content)
                    && content.TryGetProperty("parts", out JsonElement parts)
                    && parts.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder();
                    foreach (JsonElement part in parts.EnumerateArray())
                    {
                        if (part.TryGetProperty("text", out JsonElement t) && t.ValueKind == JsonValueKind.String)
                        {
                            sb.Append(t.GetString());
                        }
                    }

                    string text = StripCodeFence(sb.ToString());
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return text;
                    }
                }
            }

            return Error.BusinessRule("content.gemini_empty", "Gemini API không trả về nội dung văn bản (có thể bị bộ lọc an toàn chặn).");
        }
        catch (JsonException ex)
        {
            return Error.BusinessRule("content.gemini_bad_response", $"Không đọc được phản hồi từ Gemini API: {ex.Message}");
        }
    }

    internal static Result<CompiledDraft> CompileGeminiJson(EditorialStandard std, string rawJson, string? requestedKeyword)
    {
        GeminiArticleDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<GeminiArticleDto>(StripCodeFence(rawJson), JsonWeb);
        }
        catch (JsonException ex)
        {
            return Error.Validation("content.gemini_invalid_json", $"JSON do Gemini sinh không đúng định dạng: {ex.Message}");
        }

        if (dto is null || string.IsNullOrWhiteSpace(dto.Title))
        {
            return Error.Validation("content.gemini_missing_title", "Bài viết do Gemini sinh thiếu tiêu đề.");
        }

        string title = Truncate(dto.Title.Trim(), Post.TitleMaxLength);
        string? excerpt = CleanAndTruncate(dto.Excerpt, Post.ExcerptMaxLength);
        string? label = CleanAndTruncate(dto.Label, Post.LabelMaxLength);
        string? seoTitle = CleanAndTruncate(dto.SeoTitle, Post.SeoTitleMaxLength);
        string? seoDesc = CleanAndTruncate(dto.SeoDescription, Post.SeoDescriptionMaxLength);
        string? targetKw = CleanAndTruncate(!string.IsNullOrWhiteSpace(requestedKeyword) ? requestedKeyword : dto.TargetKeyword, Post.TargetKeywordMaxLength);

        List<string> keyPoints = (dto.KeyPoints ?? [])
            .Select(k => CleanAndTruncate(k, Post.KeyPointMaxLength))
            .Where(k => !string.IsNullOrEmpty(k))
            .Select(k => k!)
            .Take(Post.MaxKeyPoints)
            .ToList();

        var blocks = new List<object>();
        int nextId = 1;
        string NextId() => $"b{nextId++}";

        if (dto.Callout is { Text.Length: > 0 } callout && !string.IsNullOrWhiteSpace(callout.Text))
        {
            string tone = string.Equals(callout.Tone, "warn", StringComparison.OrdinalIgnoreCase) ? "warn" : "info";
            blocks.Add(new
            {
                id = NextId(),
                type = "callout",
                tone,
                spans = MarkdownBlocksParser.ParseSpans(Truncate(callout.Text.Trim(), 3500)),
            });
        }

        foreach (GeminiSectionDto sec in dto.Sections ?? [])
        {
            if (!string.IsNullOrWhiteSpace(sec.Heading))
            {
                int lv = sec.Level == 3 ? 3 : 2;
                blocks.Add(new
                {
                    id = NextId(),
                    type = "heading",
                    level = lv,
                    text = Truncate(sec.Heading.Replace("**", "").Replace("*", "").Trim(), 200),
                });
            }

            foreach (string para in sec.Paragraphs ?? [])
            {
                string pText = (para ?? "").Trim();
                if (pText.Length > 0)
                {
                    blocks.Add(new
                    {
                        id = NextId(),
                        type = "paragraph",
                        spans = MarkdownBlocksParser.ParseSpans(Truncate(pText, 4500)),
                    });
                }
            }

            List<IReadOnlyList<object>> bullets = (sec.Bullets ?? [])
                .Select(b => (b ?? "").Trim())
                .Where(b => b.Length > 0)
                .Take(ContentBlocks.MaxListItems)
                .Select(b => MarkdownBlocksParser.ParseSpans(Truncate(b, 1500)))
                .ToList();
            if (bullets.Count > 0)
            {
                blocks.Add(new
                {
                    id = NextId(),
                    type = "list",
                    ordered = sec.Ordered,
                    items = bullets,
                });
            }
        }

        foreach (GeminiFaqDto faq in dto.Faqs ?? [])
        {
            string q = (faq.Question ?? "").Replace("**", "").Trim();
            string a = (faq.Answer ?? "").Trim();
            if (q.Length > 0 && a.Length > 0)
            {
                blocks.Add(new
                {
                    id = NextId(),
                    type = "faq",
                    question = Truncate(q, 300),
                    answer = MarkdownBlocksParser.ParseSpans(Truncate(a, 3500)),
                });
            }
        }

        if (dto.Cta is { Label.Length: > 0 } cta && !string.IsNullOrWhiteSpace(cta.Label))
        {
            string href = !string.IsNullOrWhiteSpace(cta.Href) && ContentBlocks.IsSafeHref(cta.Href.Trim())
                ? cta.Href.Trim()
                : "/lien-he";
            blocks.Add(new
            {
                id = NextId(),
                type = "cta",
                label = Truncate(cta.Label.Trim(), 60),
                href,
            });
        }

        string blocksJson = JsonSerializer.Serialize(blocks);
        BlocksCheck check = ContentBlocks.Validate(blocksJson);
        if (!check.IsValid)
        {
            return Error.Validation("content.gemini_invalid_blocks",
                $"Khối nội dung Gemini sinh không hợp lệ: {string.Join("; ", check.Errors.Take(5))}");
        }

        EditorialEvaluation eval = EditorialStandardValidator.Evaluate(
            std, title, excerpt, seoTitle, seoDesc, keyPoints, blocksJson, targetKw, hasCover: false);

        string slugCandidate = SlugGenerator.FromText(!string.IsNullOrWhiteSpace(dto.Slug) ? dto.Slug : title);
        return new CompiledDraft(
            title, slugCandidate, excerpt, label, seoTitle, seoDesc, targetKw, keyPoints, blocksJson, check.PlainText, eval);
    }

    private static string StripCodeFence(string text)
    {
        string trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        int firstNewline = trimmed.IndexOf('\n');
        if (firstNewline > 0)
        {
            trimmed = trimmed[(firstNewline + 1)..];
        }

        if (trimmed.EndsWith("```", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^3];
        }

        return trimmed.Trim();
    }

    private static string? CleanAndTruncate(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return null;
        }

        return Truncate(s.Trim(), max);
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max].TrimEnd();

    internal sealed record CompiledDraft(
        string Title,
        string SlugCandidate,
        string? Excerpt,
        string? Label,
        string? SeoTitle,
        string? SeoDescription,
        string? TargetKeyword,
        List<string> KeyPoints,
        string BlocksJson,
        string PlainText,
        EditorialEvaluation Evaluation);

    private sealed class GeminiArticleDto
    {
        public string? TargetKeyword { get; set; }
        public string? Title { get; set; }
        public string? Slug { get; set; }
        public string? Label { get; set; }
        public string? Excerpt { get; set; }
        public string? SeoTitle { get; set; }
        public string? SeoDescription { get; set; }
        public List<string>? KeyPoints { get; set; }
        public GeminiCalloutDto? Callout { get; set; }
        public List<GeminiSectionDto>? Sections { get; set; }
        public List<GeminiFaqDto>? Faqs { get; set; }
        public GeminiCtaDto? Cta { get; set; }
    }

    private sealed class GeminiCalloutDto
    {
        public string? Tone { get; set; }
        public string? Text { get; set; }
    }

    private sealed class GeminiSectionDto
    {
        public string? Heading { get; set; }
        public int Level { get; set; } = 2;
        public List<string>? Paragraphs { get; set; }
        public List<string>? Bullets { get; set; }
        public bool Ordered { get; set; }
    }

    private sealed class GeminiFaqDto
    {
        public string? Question { get; set; }
        public string? Answer { get; set; }
    }

    private sealed class GeminiCtaDto
    {
        public string? Label { get; set; }
        public string? Href { get; set; }
    }
}
