using System.ComponentModel.DataAnnotations;

namespace server.Modules.Assistant.Features;

/// <summary>
/// Cấu hình module Assistant (<c>Assistant:*</c>, ADR-016 §10).
/// Mặc định <see cref="Enabled"/> = false: endpoint trả 404, chỉ chạy job dọn dữ liệu quá hạn.
/// Khi <see cref="Enabled"/> = true mà thiếu API key, Model hoặc bảng giá ⇒ fail-fast lúc khởi động.
/// </summary>
public sealed class AssistantOptions : IValidatableObject
{
    public const string SectionName = "Assistant";

    public const string DefaultNotice =
        "Đây là trợ lý AI của DXTechs. Nội dung câu hỏi được gửi tới nhà cung cấp mô hình AI ở nước ngoài để xử lý — vui lòng không nhập mật khẩu, khóa bản quyền hay thông tin nhạy cảm.";

    /// <summary>Bật trợ lý. Job xoá dữ liệu cũ chạy cả khi tắt — dữ liệu đã có vẫn phải hết hạn đúng hẹn.</summary>
    public bool Enabled { get; set; }

    /// <summary>Danh sách role được phép dùng trợ lý (vd. ["admin", "editor"] ở AI-P). Rỗng = mọi tài khoản đã đăng nhập.</summary>
    public string[] AllowedRoles { get; set; } = [];

    /// <summary>Mã model Messages API (đặt qua biến môi trường, chọn sau eval).</summary>
    public string Model { get; set; } = "";

    /// <summary>Khóa API của Anthropic (đọc từ <c>Assistant:ApiKey</c> hoặc <c>ANTHROPIC_API_KEY</c>).</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>URL gốc của Messages API (cho phép đổi trong test/proxy).</summary>
    public string ApiBaseUrl { get; set; } = "https://api.anthropic.com";

    /// <summary>Mức effort cố định theo cấu hình: low | medium | high (không đổi theo lượt để giữ prompt cache).</summary>
    public string Effort { get; set; } = "low";

    /// <summary>Chế độ thinking: adaptive | between_tools (between_tools chỉ hợp lệ với hạng Sonnet).</summary>
    public string Thinking { get; set; } = "adaptive";

    [Range(256, 64000)]
    public int MaxTokens { get; set; } = 8192;

    /// <summary>Bật fallbacks phía server (Opus/Sonnet). Phải là false với hạng Haiku.</summary>
    public bool UseServerFallback { get; set; } = true;

    [Range(1, 10)]
    public int MaxToolRounds { get; set; } = 5;

    [Range(1, 100)]
    public int MaxTurnsPerConversation { get; set; } = 30;

    [Range(50, 8000)]
    public int MaxMessageChars { get; set; } = 2000;

    /// <summary>Trần chi phí ước tính mỗi ngày theo giờ Việt Nam (USD). Vượt trần ⇒ 503 assistant.paused.</summary>
    [Range(0.1, 10000)]
    public decimal DailyBudgetUsd { get; set; } = 10m;

    /// <summary>Hội thoại không có tin mới quá số ngày này thì bị xoá (ADR-016 §10, NĐ 13/2023).</summary>
    [Range(1, 365)]
    public int RetentionDays { get; set; } = 90;

    /// <summary>Thông báo pháp lý hiển thị trên widget (ADR-016 §10).</summary>
    public string Notice { get; set; } = DefaultNotice;

    /// <summary>Bảng giá USD / 1 triệu token theo mã model (dùng ước tính <c>cost_micro_usd</c>).</summary>
    public Dictionary<string, ModelPricingOptions> Pricing { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Effort is not ("low" or "medium" or "high"))
        {
            yield return new ValidationResult(
                "Assistant:Effort phải là 'low', 'medium' hoặc 'high'.",
                [nameof(Effort)]);
        }

        if (Thinking is not ("adaptive" or "between_tools"))
        {
            yield return new ValidationResult(
                "Assistant:Thinking phải là 'adaptive' hoặc 'between_tools'.",
                [nameof(Thinking)]);
        }

        if (!Enabled)
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(Model))
        {
            yield return new ValidationResult(
                "Assistant:Model bắt buộc phải đặt khi Assistant:Enabled = true.",
                [nameof(Model)]);
        }

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            yield return new ValidationResult(
                "Assistant:ApiKey (hoặc ANTHROPIC_API_KEY) bắt buộc phải đặt khi Assistant:Enabled = true.",
                [nameof(ApiKey)]);
        }

        if (!string.IsNullOrWhiteSpace(Model) && !Pricing.ContainsKey(Model))
        {
            yield return new ValidationResult(
                $"Assistant:Pricing thiếu bảng giá cho model '{Model}'.",
                [nameof(Pricing)]);
        }
    }
}

public sealed class ModelPricingOptions
{
    [Range(0, 1000)]
    public decimal InputPerMTok { get; set; }

    [Range(0, 1000)]
    public decimal OutputPerMTok { get; set; }

    [Range(0, 1000)]
    public decimal CacheReadPerMTok { get; set; }

    [Range(0, 1000)]
    public decimal CacheWritePerMTok { get; set; }
}
