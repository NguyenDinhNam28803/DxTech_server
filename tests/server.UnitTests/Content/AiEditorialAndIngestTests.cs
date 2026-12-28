using System.Text.RegularExpressions;
using server.Modules.Content.Domain;
using server.Modules.Content.Features.Ai;
using server.Modules.Content.Persistence;
using server.Shared.Results;

namespace server.UnitTests.Content;

/// <summary>
/// Kiểm thử tiêu chuẩn số chữ tiếng Việt, bộ chuyển Markdown → Blocks, trình biên dịch JSON của Gemini
/// và xử lý ảnh Base64 của API tích hợp ngoài.
/// </summary>
public class AiEditorialAndIngestTests
{
    [Fact]
    public void Vietnamese_word_counter_ignores_standalone_punctuation_and_counts_syllables_accurately()
    {
        Assert.Equal(0, EditorialStandardValidator.CountWords(null));
        Assert.Equal(0, EditorialStandardValidator.CountWords("   — | •   "));
        Assert.Equal(9, EditorialStandardValidator.CountWords("Hệ thống ERP cho doanh nghiệp vừa và nhỏ"));
        Assert.Equal(5, EditorialStandardValidator.CountWords("Giải pháp ERP | DXTechs 2026"));
    }

    [Fact]
    public void Markdown_parser_produces_whitelist_compliant_blocks_for_external_ingest_api()
    {
        const string markdown = """
            > [!INFO] Tóm tắt nhanh: **Hệ thống ERP** giúp đồng bộ kho vận và [giải pháp sản xuất](/giai-phap) theo thời gian thực.

            ## Hệ thống ERP giải quyết bài toán gì cho doanh nghiệp?

            Nhiều doanh nghiệp gặp tình trạng rời rạc dữ liệu giữa *kinh doanh*, *kho vận* và *kế toán*.

            - Đồng bộ tồn kho tức thì
            - Kiểm soát định mức nguyên vật liệu

            1. Khảo sát quy trình cốt lõi
            2. Triển khai thí điểm trong 6 tuần

            Q: Doanh nghiệp vừa có nên triển khai cuốn chiếu không?
            A: Có, triển khai từng phân hệ giúp tối ưu chi phí và dễ đào tạo nhân sự.
            """;

        string json = MarkdownBlocksParser.ToBlocksJson(markdown);
        BlocksCheck check = ContentBlocks.Validate(json);

        Assert.True(check.IsValid, string.Join("; ", check.Errors));
        Assert.Contains("\"type\":\"callout\"", json);
        Assert.Contains("\"type\":\"heading\"", json);
        Assert.Contains("\"type\":\"list\"", json);
        Assert.Contains("\"type\":\"faq\"", json);
        Assert.Contains("\"/giai-phap\"", json);
    }

    [Fact]
    public void Editorial_validator_passes_compliant_article_and_flags_word_count_or_forbidden_word_violations()
    {
        var std = new EditorialStandard
        {
            TitleMinWords = 6,
            TitleMaxWords = 16,
            TitleMaxChars = 80,
            SeoTitleMinWords = 5,
            SeoTitleMaxWords = 14,
            SeoTitleMinChars = 25,
            SeoTitleMaxChars = 65,
            SeoDescMinWords = 12,
            SeoDescMaxWords = 35,
            SeoDescMinChars = 70,
            SeoDescMaxChars = 155,
            ExcerptMinWords = 10,
            ExcerptMaxWords = 35,
            BodyMinWords = 60,
            BodyMaxWords = 300,
            MaxParagraphWords = 60,
            MinH2Count = 2,
            RequireQuestionH2 = true,
            MinFaqCount = 2,
            MinKeyPoints = 3,
            RequireCallout = true,
            RequireInternalLinkOrCta = true,
            ForbiddenWords = ["cam kết 100%", "crack"],
        };

        string rawGeminiJson = """
            {
              "targetKeyword": "hệ thống ERP",
              "title": "Lộ trình triển khai hệ thống ERP tinh gọn cho doanh nghiệp",
              "slug": "lo-trinh-trien-khai-he-thong-erp",
              "label": "CHUYỂN ĐỔI SỐ",
              "excerpt": "Hướng dẫn chi tiết lộ trình triển khai hệ thống ERP từng bước giúp doanh nghiệp vừa tối ưu tồn kho và tài chính.",
              "seoTitle": "Lộ trình triển khai hệ thống ERP tinh gọn | DXTechs",
              "seoDescription": "Phân tích lộ trình triển khai hệ thống ERP thực tế giúp doanh nghiệp sản xuất đồng bộ kho vận, mua hàng và kế toán.",
              "keyPoints": ["Đồng bộ kho và kế toán", "Triển khai theo giai đoạn", "Kết nối mở với MES"],
              "callout": { "tone": "info", "text": "**Ghi chú:** Chuẩn hoá danh mục vật tư trước khi vận hành [hệ thống ERP](/giai-phap)." },
              "sections": [
                {
                  "heading": "Hệ thống ERP mang lại lợi ích gì cho nhà máy?",
                  "level": 2,
                  "paragraphs": ["Khi áp dụng hệ thống ERP bài bản, ban điều hành kiểm soát được chi phí sản xuất và tiến độ đơn hàng theo thời gian thực."],
                  "bullets": ["Giảm sai lệch số liệu tồn kho", "Tự động hoá đối chiếu công nợ"]
                },
                {
                  "heading": "Các bước chuẩn bị dữ liệu trước khi vận hành",
                  "level": 2,
                  "paragraphs": ["Đội ngũ dự án cần thống nhất mã vật tư, định mức BOM và phân quyền phê duyệt rõ ràng giữa các bộ phận."]
                }
              ],
              "faqs": [
                { "question": "Thời gian triển khai mất bao lâu?", "answer": "Khoảng 6 đến 12 tuần cho các phân hệ cốt lõi." },
                { "question": "Có tích hợp được phần mềm kế toán không?", "answer": "Có thể đồng bộ qua API chuẩn." }
              ],
              "cta": { "label": "Đăng ký tư vấn lộ trình ERP", "href": "/lien-he" }
            }
            """;

        Result<GeminiContentGenerator.CompiledDraft> compiled = GeminiContentGenerator.CompileGeminiJson(std, rawGeminiJson, "hệ thống ERP");
        Assert.True(compiled.IsSuccess);
        Assert.True(compiled.Value.Evaluation.Passed, EditorialStandardValidator.BuildCorrectionPrompt(compiled.Value.Evaluation));
        Assert.True(compiled.Value.Evaluation.Score >= 90);

        // Nếu bài quá ngắn và chứa từ cấm ⇒ Passed = false, báo rõ chỉ tiêu thiếu.
        EditorialEvaluation badEval = EditorialStandardValidator.Evaluate(
            std,
            title: "Bài ngắn crack",
            excerpt: "Ngắn",
            seoTitle: "Ngắn",
            seoDescription: "Ngắn",
            keyPoints: [],
            blocksJson: """[{"id":"b1","type":"paragraph","spans":[{"text":"Nội dung quá ngắn có từ crack."}]}]""",
            targetKeyword: "hệ thống ERP");

        Assert.False(badEval.Passed);
        Assert.Contains("crack", badEval.MatchedForbiddenWords);
        string correction = EditorialStandardValidator.BuildCorrectionPrompt(badEval);
        Assert.Contains("Số chữ tiêu đề chính", correction);
        Assert.Contains("Số chữ nội dung bài viết", correction);
    }

    [Fact]
    public void Slug_generator_converts_vietnamese_titles_cleanly()
    {
        Assert.Equal(
            "ung-dung-ai-chuyen-doi-so-doanh-nghiep-2026",
            SlugGenerator.FromText("Ứng dụng AI & Chuyển đổi số Doanh nghiệp 2026!"));
    }

    [Fact]
    public void Base64_decoder_accepts_data_uri_and_rejects_corrupted_strings()
    {
        Result<byte[]> ok = AiContentIngestHandler.DecodeBase64Image("data:image/png;base64,iVBORw0KGgo=");
        Assert.True(ok.IsSuccess);
        Assert.Equal(8, ok.Value.Length);

        Assert.True(AiContentIngestHandler.DecodeBase64Image("not-valid-base64!!!").IsFailure);
    }

    [Fact]
    public void Content_ai_privileges_match_roles_sql_and_new_migration()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "server.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Không tìm thấy thư mục gốc repo.");
        }

        static string Norm(string s) => Regex.Replace(s, @"\s+", " ").Trim();
        string rolesSql = File.ReadAllText(Path.Combine(root, "deploy", "postgres", "roles.sql"));
        string migration = File.ReadAllText(Directory.GetFiles(
            Path.Combine(root, "server", "Infrastructure", "Persistence", "Migrations"),
            "*_Content_AiStandardsAndReview.cs").Single());

        Assert.Contains(Norm(ContentAiPrivileges.Sql), Norm(rolesSql));
        Assert.Contains(Norm(ContentAiPrivileges.Sql), Norm(migration));
    }
}
