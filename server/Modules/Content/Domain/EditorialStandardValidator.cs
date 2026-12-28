using System.Text;
using System.Text.Json;

namespace server.Modules.Content.Domain;

internal sealed record EditorialWordMetrics(
    int TitleWords,
    int TitleChars,
    int SeoTitleWords,
    int SeoTitleChars,
    int SeoDescWords,
    int SeoDescChars,
    int ExcerptWords,
    int ExcerptChars,
    int BodyWords,
    int MaxParagraphWords,
    int H2Count,
    int FaqCount,
    int KeyPointCount);

internal sealed record EditorialCheckItem(
    string Id,
    string Category,
    string Label,
    bool Passed,
    string Actual,
    string Target,
    int Weight);

internal sealed record EditorialEvaluation(
    short Score,
    bool Passed,
    EditorialWordMetrics Metrics,
    IReadOnlyList<EditorialCheckItem> Checks,
    IReadOnlyList<string> MatchedForbiddenWords);

/// <summary>
/// Bộ chấm điểm &amp; kiểm tra tiêu chuẩn bài viết (số chữ tiếng Việt cho Tiêu đề, Tiêu đề SEO, Mô tả SEO, Tóm tắt, Nội dung thân bài,
/// cấu trúc H2/FAQ/Callout/CTA và từ cấm). Dùng đồng nhất cho:
/// (1) vòng tự hiệu chỉnh khi Gemini sinh bài, (2) API tích hợp ngoài đẩy bài vào, và (3) màn hình kiểm duyệt của Admin.
/// </summary>
internal static class EditorialStandardValidator
{
    private static readonly string[] QuestionMarkers =
        ["?", "là gì", "như thế nào", "vì sao", "tại sao", "bao nhiêu", "khi nào", "ở đâu", "cách nào", "làm sao", "ai nên"];

    /// <summary>Đếm số chữ (tiếng) tiếng Việt / tiếng Anh — bỏ qua các dấu câu đứng rời như "|", "-", "•".</summary>
    public static int CountWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        int count = 0;
        foreach (string token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (char ch in token)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    count++;
                    break;
                }
            }
        }

        return count;
    }

    public static EditorialEvaluation Evaluate(
        EditorialStandard std,
        string? title,
        string? excerpt,
        string? seoTitle,
        string? seoDescription,
        IReadOnlyList<string>? keyPoints,
        string blocksJson,
        string? targetKeyword = null,
        bool hasCover = false)
    {
        string cleanTitle = (title ?? "").Trim();
        string cleanExcerpt = (excerpt ?? "").Trim();
        string effectiveSeoTitle = string.IsNullOrWhiteSpace(seoTitle) ? cleanTitle : seoTitle.Trim();
        string effectiveSeoDesc = string.IsNullOrWhiteSpace(seoDescription) ? cleanExcerpt : seoDescription.Trim();
        IReadOnlyList<string> points = keyPoints ?? [];

        BlockInspect body = InspectBlocks(blocksJson);

        int titleWords = CountWords(cleanTitle);
        int seoTitleWords = CountWords(effectiveSeoTitle);
        int seoDescWords = CountWords(effectiveSeoDesc);
        int excerptWords = CountWords(cleanExcerpt);

        var metrics = new EditorialWordMetrics(
            TitleWords: titleWords,
            TitleChars: cleanTitle.Length,
            SeoTitleWords: seoTitleWords,
            SeoTitleChars: effectiveSeoTitle.Length,
            SeoDescWords: seoDescWords,
            SeoDescChars: effectiveSeoDesc.Length,
            ExcerptWords: excerptWords,
            ExcerptChars: cleanExcerpt.Length,
            BodyWords: body.TotalWords,
            MaxParagraphWords: body.MaxParagraphWords,
            H2Count: body.H2Count,
            FaqCount: body.FaqCount,
            KeyPointCount: points.Count);

        var checks = new List<EditorialCheckItem>(16);

        // 1. Tiêu đề bài viết (số chữ + số ký tự)
        bool titleWordsOk = titleWords >= std.TitleMinWords && titleWords <= std.TitleMaxWords;
        bool titleCharsOk = cleanTitle.Length > 0 && cleanTitle.Length <= std.TitleMaxChars;
        checks.Add(new EditorialCheckItem(
            "title_words", "title", "Số chữ tiêu đề chính",
            titleWordsOk && titleCharsOk,
            $"{titleWords} chữ · {cleanTitle.Length} ký tự",
            $"{std.TitleMinWords}–{std.TitleMaxWords} chữ (≤ {std.TitleMaxChars} ký tự)",
            12));

        // 2. Tiêu đề SEO
        bool seoTitleWordsOk = seoTitleWords >= std.SeoTitleMinWords && seoTitleWords <= std.SeoTitleMaxWords;
        bool seoTitleCharsOk = effectiveSeoTitle.Length >= std.SeoTitleMinChars && effectiveSeoTitle.Length <= std.SeoTitleMaxChars;
        checks.Add(new EditorialCheckItem(
            "seo_title", "seo", "Tiêu đề SEO (số chữ & ký tự)",
            seoTitleWordsOk && seoTitleCharsOk,
            $"{seoTitleWords} chữ · {effectiveSeoTitle.Length} ký tự",
            $"{std.SeoTitleMinWords}–{std.SeoTitleMaxWords} chữ ({std.SeoTitleMinChars}–{std.SeoTitleMaxChars} ký tự)",
            10));

        // 3. Mô tả SEO
        bool seoDescWordsOk = seoDescWords >= std.SeoDescMinWords && seoDescWords <= std.SeoDescMaxWords;
        bool seoDescCharsOk = effectiveSeoDesc.Length >= std.SeoDescMinChars && effectiveSeoDesc.Length <= std.SeoDescMaxChars;
        checks.Add(new EditorialCheckItem(
            "seo_desc", "seo", "Mô tả SEO Meta Description",
            seoDescWordsOk && seoDescCharsOk,
            $"{seoDescWords} chữ · {effectiveSeoDesc.Length} ký tự",
            $"{std.SeoDescMinWords}–{std.SeoDescMaxWords} chữ ({std.SeoDescMinChars}–{std.SeoDescMaxChars} ký tự)",
            10));

        // 4. Tóm tắt bài viết (Excerpt)
        bool excerptOk = std.ExcerptMinWords == 0
            ? excerptWords <= std.ExcerptMaxWords
            : excerptWords >= std.ExcerptMinWords && excerptWords <= std.ExcerptMaxWords;
        checks.Add(new EditorialCheckItem(
            "excerpt_words", "summary", "Đoạn tóm tắt mở đầu (Excerpt)",
            excerptOk,
            $"{excerptWords} chữ",
            $"{std.ExcerptMinWords}–{std.ExcerptMaxWords} chữ",
            8));

        // 5. Tổng số chữ nội dung thân bài
        bool bodyWordsOk = body.TotalWords >= std.BodyMinWords && body.TotalWords <= std.BodyMaxWords;
        checks.Add(new EditorialCheckItem(
            "body_words", "body", "Số chữ nội dung bài viết",
            bodyWordsOk,
            $"{body.TotalWords} chữ",
            $"{std.BodyMinWords}–{std.BodyMaxWords} chữ",
            20));

        // 6. Độ dài tối đa mỗi đoạn văn
        bool paraOk = body.ParagraphCount > 0 && body.MaxParagraphWords <= std.MaxParagraphWords;
        checks.Add(new EditorialCheckItem(
            "paragraph_length", "body", "Độ dài mỗi đoạn văn dễ đọc",
            paraOk,
            body.ParagraphCount == 0 ? "0 đoạn" : $"Đoạn dài nhất {body.MaxParagraphWords} chữ",
            $"≤ {std.MaxParagraphWords} chữ/đoạn",
            6));

        // 7. Số mục lớn H2
        if (std.MinH2Count > 0)
        {
            checks.Add(new EditorialCheckItem(
                "h2_count", "structure", "Số mục lớn H2 chia bố cục",
                body.H2Count >= std.MinH2Count,
                $"{body.H2Count} H2",
                $"≥ {std.MinH2Count} H2",
                7));
        }

        // 8. H2 dạng câu hỏi tự nhiên (GEO / AI Overview)
        if (std.RequireQuestionH2)
        {
            checks.Add(new EditorialCheckItem(
                "question_h2", "geo", "Tiêu đề H2 dạng câu hỏi (AI Search)",
                body.HasQuestionH2,
                body.HasQuestionH2 ? "Đã có" : "Chưa có",
                "Ít nhất 1 H2 dạng câu hỏi",
                5));
        }

        // 9. Khối FAQ
        if (std.MinFaqCount > 0)
        {
            checks.Add(new EditorialCheckItem(
                "faq_count", "geo", "Khối Hỏi–Đáp (FAQ Schema)",
                body.FaqCount >= std.MinFaqCount,
                $"{body.FaqCount} câu FAQ",
                $"≥ {std.MinFaqCount} câu FAQ",
                7));
        }

        // 10. Ý chính tóm tắt (Key Points)
        if (std.MinKeyPoints > 0)
        {
            checks.Add(new EditorialCheckItem(
                "key_points", "geo", "Ý chính tóm tắt nhanh (Key Takeaways)",
                points.Count >= std.MinKeyPoints,
                $"{points.Count} ý",
                $"≥ {std.MinKeyPoints} ý",
                5));
        }

        // 11. Khối Callout ghi chú nổi bật
        if (std.RequireCallout)
        {
            checks.Add(new EditorialCheckItem(
                "callout", "structure", "Khối ghi chú nổi bật (Callout)",
                body.HasCallout,
                body.HasCallout ? "Đã có" : "Chưa có",
                "Có ít nhất 1 khối Callout",
                4));
        }

        // 12. Liên kết nội bộ hoặc nút CTA
        if (std.RequireInternalLinkOrCta)
        {
            checks.Add(new EditorialCheckItem(
                "internal_link_cta", "seo", "Liên kết nội bộ hoặc nút CTA chuyển đổi",
                body.HasInternalLinkOrCta,
                body.HasInternalLinkOrCta ? "Đã có" : "Chưa có",
                "Có link /... hoặc khối CTA",
                4));
        }

        // 13. Ảnh bìa (nếu tiêu chuẩn bật bắt buộc)
        if (std.RequireCoverImage)
        {
            checks.Add(new EditorialCheckItem(
                "cover_image", "media", "Ảnh bìa bài viết",
                hasCover,
                hasCover ? "Đã chọn" : "Thiếu ảnh bìa",
                "Có ảnh bìa",
                4));
        }

        // 14. Từ khoá mục tiêu xuất hiện tự nhiên ở tiêu đề & thân bài
        string kw = (targetKeyword ?? "").Trim();
        if (!string.IsNullOrEmpty(kw))
        {
            bool kwInTitle = cleanTitle.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || effectiveSeoTitle.Contains(kw, StringComparison.OrdinalIgnoreCase);
            bool kwInBody = body.FullText.Contains(kw, StringComparison.OrdinalIgnoreCase);
            checks.Add(new EditorialCheckItem(
                "target_keyword", "seo", "Từ khoá mục tiêu trong tiêu đề & nội dung",
                kwInTitle && kwInBody,
                kwInTitle && kwInBody ? $"Đã xuất hiện \"{kw}\"" : kwInTitle ? "Thiếu trong thân bài" : "Thiếu trong tiêu đề",
                $"Có \"{kw}\" ở tiêu đề & thân bài",
                6));
        }

        // 15. Kiểm từ ngữ cấm
        var matchedForbidden = new List<string>();
        if (std.ForbiddenWords.Count > 0)
        {
            string combined = $"{cleanTitle}\n{cleanExcerpt}\n{effectiveSeoTitle}\n{effectiveSeoDesc}\n{string.Join('\n', points)}\n{body.FullText}";
            foreach (string rawWord in std.ForbiddenWords)
            {
                string w = rawWord.Trim();
                if (w.Length > 0 && combined.Contains(w, StringComparison.OrdinalIgnoreCase))
                {
                    matchedForbidden.Add(w);
                }
            }

            checks.Add(new EditorialCheckItem(
                "forbidden_words", "policy", "Không chứa từ ngữ cấm",
                matchedForbidden.Count == 0,
                matchedForbidden.Count == 0 ? "Hợp lệ" : $"Phát hiện: {string.Join(", ", matchedForbidden)}",
                "0 từ cấm",
                10));
        }

        int totalWeight = checks.Sum(c => c.Weight);
        int earnedWeight = checks.Where(c => c.Passed).Sum(c => c.Weight);
        short score = totalWeight == 0 ? (short)100 : (short)Math.Clamp((int)Math.Round(earnedWeight * 100.0 / totalWeight), 0, 100);

        bool corePassed = titleWordsOk && titleCharsOk && bodyWordsOk && matchedForbidden.Count == 0;
        bool passed = corePassed && score >= 75;

        return new EditorialEvaluation(score, passed, metrics, checks, matchedForbidden);
    }

    /// <summary>Tạo chỉ dẫn hiệu chỉnh ngắn gọn để gửi lại Gemini khi bản sinh đầu tiên chưa khớp tiêu chuẩn số chữ/cấu trúc.</summary>
    public static string BuildCorrectionPrompt(EditorialEvaluation eval)
    {
        var sb = new StringBuilder();
        foreach (EditorialCheckItem c in eval.Checks.Where(x => !x.Passed))
        {
            sb.AppendLine($"- {c.Label}: hiện tại [{c.Actual}], BẮT BUỘC đạt [{c.Target}].");
        }

        return sb.ToString().Trim();
    }

    private sealed record BlockInspect(
        int TotalWords,
        int ParagraphCount,
        int MaxParagraphWords,
        int H2Count,
        bool HasQuestionH2,
        int FaqCount,
        bool HasCallout,
        bool HasInternalLinkOrCta,
        string FullText);

    private static BlockInspect InspectBlocks(string blocksJson)
    {
        int totalWords = 0;
        int paragraphCount = 0;
        int maxParagraphWords = 0;
        int h2Count = 0;
        bool hasQuestionH2 = false;
        int faqCount = 0;
        bool hasCallout = false;
        bool hasInternalLinkOrCta = false;
        var full = new StringBuilder();

        try
        {
            using JsonDocument doc = JsonDocument.Parse(blocksJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new BlockInspect(0, 0, 0, 0, false, 0, false, false, "");
            }

            foreach (JsonElement b in doc.RootElement.EnumerateArray())
            {
                if (b.ValueKind != JsonValueKind.Object || !b.TryGetProperty("type", out JsonElement typeEl))
                {
                    continue;
                }

                string? type = typeEl.GetString();
                switch (type)
                {
                    case "heading":
                    {
                        string text = GetStr(b, "text");
                        int lv = b.TryGetProperty("level", out JsonElement lvEl) && lvEl.TryGetInt32(out int n) ? n : 2;
                        if (lv == 2)
                        {
                            h2Count++;
                            if (QuestionMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)))
                            {
                                hasQuestionH2 = true;
                            }
                        }

                        totalWords += CountWords(text);
                        full.AppendLine(text);
                        break;
                    }
                    case "paragraph":
                    {
                        string text = ReadSpans(b, "spans", ref hasInternalLinkOrCta);
                        int w = CountWords(text);
                        paragraphCount++;
                        if (w > maxParagraphWords)
                        {
                            maxParagraphWords = w;
                        }

                        totalWords += w;
                        full.AppendLine(text);
                        break;
                    }
                    case "list":
                    {
                        if (b.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement item in items.EnumerateArray())
                            {
                                string itemText = ReadSpanArray(item, ref hasInternalLinkOrCta);
                                totalWords += CountWords(itemText);
                                full.AppendLine(itemText);
                            }
                        }

                        break;
                    }
                    case "callout":
                    {
                        hasCallout = true;
                        string text = ReadSpans(b, "spans", ref hasInternalLinkOrCta);
                        totalWords += CountWords(text);
                        full.AppendLine(text);
                        break;
                    }
                    case "quote":
                    {
                        string text = ReadSpans(b, "spans", ref hasInternalLinkOrCta);
                        string cite = GetStr(b, "cite");
                        totalWords += CountWords(text) + CountWords(cite);
                        full.AppendLine(text);
                        break;
                    }
                    case "cta":
                    {
                        string href = GetStr(b, "href");
                        if (href.StartsWith('/'))
                        {
                            hasInternalLinkOrCta = true;
                        }

                        string label = GetStr(b, "label");
                        totalWords += CountWords(label);
                        full.AppendLine(label);
                        break;
                    }
                    case "faq":
                    {
                        faqCount++;
                        string q = GetStr(b, "question");
                        string a = ReadSpans(b, "answer", ref hasInternalLinkOrCta);
                        totalWords += CountWords(q) + CountWords(a);
                        full.AppendLine(q).AppendLine(a);
                        break;
                    }
                    case "image":
                    {
                        string caption = GetStr(b, "caption");
                        totalWords += CountWords(caption);
                        break;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Khối hỏng sẽ bị ContentBlocks.Validate chặn riêng.
        }

        return new BlockInspect(
            totalWords, paragraphCount, maxParagraphWords, h2Count, hasQuestionH2, faqCount, hasCallout, hasInternalLinkOrCta, full.ToString());
    }

    private static string GetStr(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

    private static string ReadSpans(JsonElement obj, string prop, ref bool hasInternalLink)
        => obj.TryGetProperty(prop, out JsonElement spans) ? ReadSpanArray(spans, ref hasInternalLink) : "";

    private static string ReadSpanArray(JsonElement spans, ref bool hasInternalLink)
    {
        if (spans.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        var sb = new StringBuilder();
        foreach (JsonElement s in spans.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (s.TryGetProperty("href", out JsonElement hrefEl) && hrefEl.ValueKind == JsonValueKind.String)
            {
                string? href = hrefEl.GetString();
                if (href is not null && href.StartsWith('/') && !href.StartsWith("//"))
                {
                    hasInternalLink = true;
                }
            }

            sb.Append(GetStr(s, "text"));
        }

        return sb.ToString();
    }
}
