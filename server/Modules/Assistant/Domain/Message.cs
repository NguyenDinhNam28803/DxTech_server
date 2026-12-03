using server.Shared.Ids;

namespace server.Modules.Assistant.Domain;

/// <summary>
/// Một lượt trong hội thoại — bảng <c>assistant.messages</c>, **chỉ thêm** (role <c>dxtechs_app</c> không có UPDATE/DELETE).
/// <see cref="Content"/> là mảng content blocks NGUYÊN VĂN (cột kiểu <c>json</c>, không phải <c>jsonb</c>): lịch sử gửi lại
/// cho model phải giữ đúng các khối model đã trả, kể cả khối thinking có chữ ký (ADR-016 §5 — preserved thinking).
/// </summary>
internal sealed class Message
{
    public const int DisplayTextMaxLength = 8000;
    public const int StopReasonMaxLength = 40;

    /// <summary>Cho EF Core khi đọc từ database.</summary>
    private Message()
    {
        Content = null!;
    }

    public Message(Guid conversationId, int seq, MessageRole role, MessageKind kind, string contentJson,
        string? displayText, DateTimeOffset createdAt)
    {
        Id = UuidV7.NewGuid(createdAt);
        ConversationId = conversationId;
        Seq = seq;
        Role = role;
        Kind = kind;
        Content = contentJson;
        DisplayText = displayText;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public Guid ConversationId { get; private set; }

    /// <summary>Thứ tự trong hội thoại, bắt đầu từ 1; UNIQUE (conversation_id, seq).</summary>
    public int Seq { get; private set; }

    public MessageRole Role { get; private set; }

    public MessageKind Kind { get; private set; }

    /// <summary>JSON nguyên văn (mảng content blocks). Nguồn DUY NHẤT để dựng lại request.</summary>
    public string Content { get; private set; }

    /// <summary>Chữ hiển thị lại cho khách / admin (tin khách, hoặc nối các khối text của model).</summary>
    public string? DisplayText { get; private set; }

    /// <summary>Model thực tế đã trả lời (có thể là model dự phòng khi fallback). Chỉ có ở lượt <c>model</c>.</summary>
    public string? Model { get; init; }

    public string? StopReason { get; init; }

    public int? InputTokens { get; init; }

    public int? OutputTokens { get; init; }

    public int? CacheReadTokens { get; init; }

    public int? CacheWriteTokens { get; init; }

    public int? FirstTokenMs { get; init; }

    public int? DurationMs { get; init; }

    public DateTimeOffset CreatedAt { get; private set; }
}
