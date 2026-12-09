using server.Modules.Assistant.Features.Tools;

namespace server.Modules.Assistant.Features.Chat;

/// <summary>
/// Nơi nhận các sự kiện của một lượt chat để chuyển tiếp cho khách. AI-1b cài đặt bằng SSE (<c>delta</c>, <c>status</c>, <c>card</c>…);
/// test cài đặt bằng danh sách ghi lại. <c>done</c> và <c>error</c> KHÔNG nằm ở đây — chúng là kết quả của <see cref="ChatService"/>.
/// </summary>
internal interface IChatSink
{
    /// <summary>Sự kiện <c>meta</c>: gọi một lần, ngay sau khi tin khách đã được lưu.</summary>
    Task StartedAsync(Guid conversationId, Guid userMessageId, CancellationToken ct);

    Task StatusAsync(string text, CancellationToken ct);

    Task DeltaAsync(string text, CancellationToken ct);

    Task CardAsync(ProductCard card, CancellationToken ct);

    Task HandoffAsync(string summary, CancellationToken ct);

    Task NoticeAsync(string code, string text, CancellationToken ct);
}

internal sealed record ChatCommand(Guid UserId, Guid? ConversationId, string Message);

/// <summary>Lý do kết thúc một lượt chat (ngoài các <c>stop_reason</c> của model như <c>end_turn</c>).</summary>
internal static class ChatStop
{
    public const string Refusal = "refusal";
    public const string MaxTokens = "max_tokens";
    public const string ToolUse = "tool_use";

    /// <summary>Hết số vòng gọi model mà model vẫn đòi gọi tool.</summary>
    public const string ToolLimit = "tool_limit";

    /// <summary>Lỗi sau khi đã mở stream (xem <see cref="ChatOutcome.ErrorCode"/>).</summary>
    public const string Error = "error";
}

/// <param name="AssistantMessageId">Lượt model cuối cùng đã lưu; null nếu chưa lưu được lượt nào.</param>
/// <param name="ErrorCode">Khác null khi lỗi xảy ra SAU khi đã mở stream (lỗi trước đó là <c>Error</c> của Result).</param>
internal sealed record ChatOutcome(
    Guid ConversationId,
    Guid UserMessageId,
    Guid? AssistantMessageId,
    string StopReason,
    int Rounds,
    long CostMicroUsd,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    int? RetryAfterSeconds = null)
{
    public bool Failed => ErrorCode is not null;
}
