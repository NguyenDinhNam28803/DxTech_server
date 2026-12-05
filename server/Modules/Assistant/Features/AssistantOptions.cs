using System.ComponentModel.DataAnnotations;

namespace server.Modules.Assistant.Features;

/// <summary>
/// Cấu hình module Assistant (<c>Assistant:*</c>). AI-0c mới có phần lưu trữ; model, effort, trần chi phí… thêm ở AI-1a
/// (thiết kế mục 10). Mặc định TẮT: chưa có endpoint nào, chỉ có schema và job dọn dữ liệu.
/// </summary>
public sealed class AssistantOptions
{
    public const string SectionName = "Assistant";

    /// <summary>Bật trợ lý (AI-1b trở đi). Job xoá dữ liệu cũ chạy cả khi tắt — dữ liệu đã có vẫn phải hết hạn đúng hẹn.</summary>
    public bool Enabled { get; set; }

    /// <summary>Hội thoại không có tin mới quá số ngày này thì bị xoá (ADR-016 §10, NĐ 13/2023).</summary>
    [Range(1, 365)]
    public int RetentionDays { get; set; } = 90;
}
