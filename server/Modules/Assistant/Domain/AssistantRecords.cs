using server.Shared.Ids;

namespace server.Modules.Assistant.Domain;

/// <summary>
/// Một lần gọi tool — bảng <c>assistant.tool_calls</c>, chỉ thêm. Dùng để phân tích và chấm eval (tool nào hay lỗi, model có
/// gọi tool trước khi nêu giá không); nguồn dựng lại request vẫn là <see cref="Message.Content"/>.
/// </summary>
internal sealed class ToolCall
{
    public const int ToolUseIdMaxLength = 100;
    public const int NameMaxLength = 64;

    private ToolCall()
    {
        ToolUseId = null!;
        Name = null!;
        Input = null!;
    }

    public ToolCall(Guid conversationId, Guid messageId, string toolUseId, string name, string inputJson,
        string? resultSummaryJson, bool isError, int durationMs, DateTimeOffset createdAt)
    {
        Id = UuidV7.NewGuid(createdAt);
        ConversationId = conversationId;
        MessageId = messageId;
        ToolUseId = toolUseId;
        Name = name;
        Input = inputJson;
        ResultSummary = resultSummaryJson;
        IsError = isError;
        DurationMs = durationMs;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public Guid ConversationId { get; private set; }

    /// <summary>Lượt model chứa khối <c>tool_use</c>.</summary>
    public Guid MessageId { get; private set; }

    public string ToolUseId { get; private set; }

    public string Name { get; private set; }

    /// <summary>Tham số model gửi (jsonb).</summary>
    public string Input { get; private set; }

    /// <summary>Kết quả đã rút gọn, không chứa dữ liệu cá nhân (jsonb).</summary>
    public string? ResultSummary { get; private set; }

    public bool IsError { get; private set; }

    public int DurationMs { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}

/// <summary>👍/👎 của khách cho một câu trả lời — bảng <c>assistant.feedback</c>. Mỗi câu trả lời một đánh giá; đổi ý thì sửa.</summary>
internal sealed class Feedback
{
    public const int ReasonMaxLength = 500;

    private Feedback()
    {
    }

    public Feedback(Guid conversationId, Guid messageId, short rating, string? reason, DateTimeOffset now)
    {
        Id = UuidV7.NewGuid(now);
        ConversationId = conversationId;
        MessageId = messageId;
        Rating = rating;
        Reason = reason;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public Guid Id { get; private set; }

    public Guid ConversationId { get; private set; }

    public Guid MessageId { get; private set; }

    /// <summary>1 = hữu ích, -1 = không.</summary>
    public short Rating { get; set; }

    public string? Reason { get; set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Tổng hợp sử dụng theo ngày (giờ Việt Nam) và model — bảng <c>assistant.usage_daily</c>. Cộng dồn bằng một câu
/// <c>INSERT … ON CONFLICT DO UPDATE</c> (không cần khoá); dùng cho trần chi phí ngày và đối chiếu hoá đơn. Không có dữ liệu
/// cá nhân nên không xoá theo hạn 90 ngày.
/// </summary>
internal sealed class UsageDaily
{
    private UsageDaily()
    {
        Model = null!;
    }

    public UsageDaily(DateOnly day, string model)
    {
        Day = day;
        Model = model;
    }

    public DateOnly Day { get; private set; }

    public string Model { get; private set; }

    public int Requests { get; set; }

    public int Conversations { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public long CacheReadTokens { get; set; }

    public long CacheWriteTokens { get; set; }

    /// <summary>Chi phí ƯỚC TÍNH từ bảng giá cấu hình (micro-USD); số thật đối chiếu Console hàng tháng.</summary>
    public long CostMicroUsd { get; set; }

    public int Refusals { get; set; }

    public int Errors { get; set; }
}
