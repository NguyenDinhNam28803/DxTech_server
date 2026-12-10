using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace server.Modules.Assistant.Features;

/// <summary>
/// Cấu hình module Assistant (<c>Assistant:*</c>, thiết kế mục 10). Mặc định TẮT. Model, effort, trần chi phí… là cấu hình,
/// không viết cứng trong code (ADR-016 §4): model được chọn bằng eval (B21).
/// </summary>
public sealed class AssistantOptions
{
    public const string SectionName = "Assistant";

    /// <summary>Bật trợ lý (AI-1b trở đi). Job xoá dữ liệu cũ chạy cả khi tắt — dữ liệu đã có vẫn phải hết hạn đúng hẹn.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Vai trò được dùng trợ lý (so với claim <c>role</c> của access token). Mặc định chỉ nhân viên (<c>admin</c>, <c>editor</c>) cho tới khi
    /// qua eval và AI-P (thiết kế mục 10); <b>rỗng = mọi tài khoản đã đăng nhập</b>. Vai trò không được phép thấy 404 như thể tính năng không tồn tại.
    /// Claim có thể cũ tới 15 phút (tuổi thọ access token) — chi phí vẫn bị chặn bởi giới hạn tốc độ và trần ngày.
    /// </summary>
    public string[] AllowedRoles { get; set; } = ["admin", "editor"];

    /// <summary>Chu kỳ gửi dòng <c>: ping</c> khi stream đang im lặng (giây) — giữ kết nối qua Nginx/proxy trong lúc chờ model hoặc tool.</summary>
    [Range(1, 60)]
    public int SsePingSeconds { get; set; } = 15;

    /// <summary>Hội thoại không có tin mới quá số ngày này thì bị xoá (ADR-016 §10, NĐ 13/2023).</summary>
    [Range(1, 365)]
    public int RetentionDays { get; set; } = 90;

    /// <summary>Mã model gọi tới. Đặt trong <c>.env</c> trên VPS sau khi chọn bằng eval; rỗng khi chưa chọn.</summary>
    public string Model { get; set; } = "";

    /// <summary><c>low</c> | <c>medium</c> | <c>high</c>. Đặt rõ, không dựa vào mặc định của API; cố định theo cấu hình (đổi theo lượt làm hỏng cache).</summary>
    public string Effort { get; set; } = "low";

    /// <summary><c>adaptive</c> | <c>between_tools</c> (chỉ hợp lệ với hạng Sonnet — ADR-016 §4).</summary>
    public string Thinking { get; set; } = "adaptive";

    /// <summary>Tính cả thinking. Bắt đầu 8192, đo lại bằng eval.</summary>
    [Range(1024, 64000)]
    public int MaxTokens { get; set; } = 8192;

    /// <summary><c>false</c> với model hạng Haiku (không có fallbacks phía server).</summary>
    public bool UseServerFallback { get; set; } = true;

    /// <summary>Số lần gọi model tối đa cho MỘT tin của khách (mỗi vòng có thể gọi nhiều tool song song).</summary>
    [Range(1, 10)]
    public int MaxToolRounds { get; set; } = 5;

    /// <summary>Số tin khách tối đa trong một hội thoại; quá thì mời mở hội thoại mới (không nén lịch sử).</summary>
    [Range(1, 200)]
    public int MaxTurnsPerConversation { get; set; } = 30;

    [Range(100, 10000)]
    public int MaxMessageChars { get; set; } = 2000;

    /// <summary>Trần chi phí ước tính mỗi ngày (giờ Việt Nam). Chốt 03/12/2026 (B22); chỉnh khi có ngân sách tháng (B10).</summary>
    [Range(0.01, 100000)]
    public decimal DailyBudgetUsd { get; set; } = 10m;

    /// <summary>Tin nhắn / phút / tài khoản.</summary>
    [Range(1, 1000)]
    public int MessagesPerMinute { get; set; } = 10;

    /// <summary>Tin nhắn / giờ / tài khoản.</summary>
    [Range(1, 10000)]
    public int MessagesPerHour { get; set; } = 60;

    /// <summary>Tối đa thời gian xử lý một tin (giây) — thấp hơn <c>proxy_read_timeout</c> 120 giây của Nginx.</summary>
    [Range(5, 110)]
    public int RequestTimeoutSeconds { get; set; } = 90;

    /// <summary>Thời gian chờ tối đa của MỘT tool (giây).</summary>
    [Range(1, 30)]
    public int ToolTimeoutSeconds { get; set; } = 5;

    /// <summary>Bảng giá để TÍNH ƯỚC chi phí, khoá theo mã model. Số thật đối chiếu với Console hằng tháng.</summary>
    public Dictionary<string, ModelPricing> Pricing { get; set; } = [];
}

/// <summary>Đơn giá USD cho 1 triệu token. Kiểm tra lại trên trang giá chính thức trước khi chốt ngân sách (B10).</summary>
public sealed class ModelPricing
{
    [Range(0, 10000)]
    public decimal InputPerMTok { get; set; }

    [Range(0, 10000)]
    public decimal OutputPerMTok { get; set; }

    [Range(0, 10000)]
    public decimal CacheReadPerMTok { get; set; }

    [Range(0, 10000)]
    public decimal CacheWritePerMTok { get; set; }
}

/// <summary>
/// Khi <c>Assistant:Enabled = true</c> mà thiếu model hoặc giá → không khởi động (fail fast, giống cấu hình thanh toán):
/// thà biết ngay lúc deploy còn hơn bot chạy mà không tính được chi phí, nên trần ngày vô tác dụng.
/// </summary>
internal sealed class AssistantOptionsValidator : IValidateOptions<AssistantOptions>
{
    public static readonly string[] Efforts = ["low", "medium", "high"];
    public static readonly string[] ThinkingModes = ["adaptive", "between_tools"];

    public ValidateOptionsResult Validate(string? name, AssistantOptions o)
    {
        var errors = new List<string>();
        if (!Efforts.Contains(o.Effort))
        {
            errors.Add($"Assistant:Effort phải là một trong: {string.Join(", ", Efforts)}.");
        }

        if (!ThinkingModes.Contains(o.Thinking))
        {
            errors.Add($"Assistant:Thinking phải là một trong: {string.Join(", ", ThinkingModes)}.");
        }

        string[] known = ["customer", "editor", "admin"];
        foreach (string role in o.AllowedRoles ?? [])
        {
            if (!known.Contains(role))
            {
                errors.Add($"Assistant:AllowedRoles chứa vai trò lạ \"{role}\" (hợp lệ: {string.Join(", ", known)}; để rỗng nếu muốn mở cho mọi tài khoản đã đăng nhập).");
            }
        }

        if (o.MessagesPerMinute > o.MessagesPerHour)
        {
            errors.Add("Assistant:MessagesPerMinute không được lớn hơn Assistant:MessagesPerHour.");
        }

        if (o.Enabled)
        {
            if (string.IsNullOrWhiteSpace(o.Model))
            {
                errors.Add("Assistant:Enabled = true nhưng Assistant:Model đang rỗng.");
            }
            else if (!o.Pricing.TryGetValue(o.Model, out ModelPricing? price) || price.InputPerMTok <= 0 || price.OutputPerMTok <= 0)
            {
                errors.Add($"Assistant:Enabled = true nhưng thiếu bảng giá hợp lệ Assistant:Pricing:{o.Model} (không tính được chi phí thì trần ngày vô tác dụng).");
            }
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
