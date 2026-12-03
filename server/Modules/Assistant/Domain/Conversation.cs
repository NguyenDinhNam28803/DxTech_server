using server.Shared.Ids;

namespace server.Modules.Assistant.Domain;

/// <summary>
/// Một hội thoại với trợ lý — bảng <c>assistant.conversations</c> (ADR-016, thiết kế mục 2.1). Bắt buộc đăng nhập (B22):
/// mỗi hội thoại thuộc đúng một tài khoản; không lưu IP. Xoá sau <c>Assistant:RetentionDays</c> ngày tính từ
/// tin cuối (job <c>AssistantRetention</c>), kéo theo messages / tool_calls / feedback.
/// </summary>
internal sealed class Conversation
{
    public const int PromptVersionMaxLength = 40;
    public const int ModelMaxLength = 100;

    /// <summary>Cho EF Core khi đọc từ database.</summary>
    private Conversation()
    {
        PromptVersion = null!;
        Model = null!;
    }

    public Conversation(Guid userId, string promptVersion, string model, DateTimeOffset now)
    {
        Id = UuidV7.NewGuid(now);
        UserId = userId;
        PromptVersion = promptVersion;
        Model = model;
        Status = ConversationStatus.Open;
        CreatedAt = now;
        LastMessageAt = now;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    /// <summary>Phiên bản system prompt + bộ tool lúc tạo. Khác phiên bản đang chạy ⇒ hội thoại bị đóng.</summary>
    public string PromptVersion { get; private set; }

    /// <summary>Model cấu hình lúc tạo. Model thực tế trả lời từng lượt nằm ở <see cref="Message.Model"/>.</summary>
    public string Model { get; private set; }

    public ConversationStatus Status { get; set; }

    /// <summary>Số lượt khách đã gửi; trần do cấu hình quy định.</summary>
    public int TurnCount { get; set; }

    /// <summary>
    /// Khoá "một request mỗi hội thoại": giành bằng <c>UPDATE … WHERE busy_until IS NULL OR busy_until &lt; now()</c>.
    /// Có hạn để process chết giữa chừng không khoá hội thoại mãi.
    /// </summary>
    public DateTimeOffset? BusyUntil { get; set; }

    /// <summary>Chi phí ước tính cộng dồn (micro-USD) — tìm hội thoại đắt bất thường.</summary>
    public long CostMicroUsd { get; set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset LastMessageAt { get; set; }
}
