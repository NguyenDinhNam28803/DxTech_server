using System.ComponentModel.DataAnnotations;

namespace server.Modules.Content.Features;

/// <summary>Cấu hình module Content (<c>Content:*</c>).</summary>
public sealed class ContentOptions
{
    public const string SectionName = "Content";

    /// <summary>Địa chỉ web công khai — dùng cho sitemap (URL tuyệt đối).</summary>
    [Required, Url]
    public string SiteUrl { get; set; } = "https://dxtechs.com";

    /// <summary>Tiền tố URL ảnh trong thư viện (Nginx phục vụ thư mục media, ADR-015 §5).</summary>
    [Required]
    public string MediaBaseUrl { get; set; } = "/media/";

    /// <summary>
    /// Thư mục lưu ảnh trong container (compose mount <c>/var/www/dxtechs/media</c> của VPS vào đây; Nginx phục vụ trực tiếp).
    /// Không ghi được ⇒ tải ảnh trả 422 <c>content.media_unavailable</c>, phần còn lại của API vẫn chạy.
    /// </summary>
    [Required]
    public string MediaRoot { get; set; } = "/var/lib/dxtechs/media";

    public LeadOptions Leads { get; set; } = new();

    public ContentAiOptions Ai { get; set; } = new();
}

public sealed class LeadOptions
{
    /// <summary>
    /// Phiên bản văn bản đồng ý xử lý dữ liệu (NĐ 13/2023) mà form đang hiển thị — lưu cùng mỗi lead.
    /// Trống ⇒ chưa nhận đăng ký (422 <c>content.leads_unavailable</c>) cho tới khi pháp chế duyệt văn bản.
    /// </summary>
    [MaxLength(40)]
    public string? ConsentVersion { get; set; }

    /// <summary>Gửi sớm hơn số giây này sau khi mở form ⇒ coi là bot (lọc rẻ, không thay rate limit).</summary>
    [Range(0, 60)]
    public int MinFillSeconds { get; set; } = 3;
}

/// <summary>
/// Cấu hình AI tự động lên bài (Google Gemini API) và khoá xác thực API tích hợp ngoài (<c>X-Content-Api-Key</c>).
/// Tự động fallback sang biến môi trường <c>GEMINI_API_KEY</c> và <c>CONTENT_AI_INGEST_KEY</c>.
/// </summary>
public sealed class ContentAiOptions
{
    /// <summary>Google Gemini API Key (<c>Content:Ai:ApiKey</c> hoặc biến môi trường <c>GEMINI_API_KEY</c>).</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Base URL của Gemini Generative Language API.</summary>
    [Required, Url]
    public string ApiBaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";

    /// <summary>Model Gemini mặc định nếu cấu hình trong DB để trống.</summary>
    [Required, MaxLength(80)]
    public string DefaultModel { get; set; } = "gemini-2.5-flash";

    /// <summary>Khoá bí mật cho API đẩy bài/ảnh từ bên ngoài (<c>X-Content-Api-Key</c> hoặc <c>CONTENT_AI_INGEST_KEY</c>).</summary>
    public string IngestApiKey { get; set; } = "";

    [Range(15, 300)]
    public int RequestTimeoutSeconds { get; set; } = 120;
}
