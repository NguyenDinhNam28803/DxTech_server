using System.Text.Json;

namespace server.Modules.Assistant.Llm;

/// <summary>
/// Interface nội bộ bọc Messages API (ADR-016 §3, thiết kế mục 4).
/// Test dùng <c>FakeLlmClient</c> theo kịch bản — không tốn phí, chạy được trong CI.
/// </summary>
internal interface ILlmClient
{
    IAsyncEnumerable<LlmEvent> StreamAsync(LlmRequest request, CancellationToken ct);
}

internal enum LlmThinkingMode
{
    Adaptive,
    BetweenTools,
}

internal sealed record LlmToolDefinition(
    string Name,
    string Description,
    JsonElement InputSchema,
    bool Strict = true);

/// <summary>Một lượt lịch sử đọc từ <c>assistant.messages</c>: <see cref="RawContentJson"/> là mảng JSON nguyên văn.</summary>
internal sealed record StoredTurn(string Role, string RawContentJson);

internal sealed record LlmRequest(
    string Model,
    string SystemInstructions,
    string CatalogSummary,
    IReadOnlyList<LlmToolDefinition> Tools,
    IReadOnlyList<StoredTurn> History,
    string Effort,
    LlmThinkingMode Thinking,
    int MaxTokens,
    bool UseServerFallback);

internal sealed record LlmUsage(
    int InputTokens,
    int OutputTokens,
    int CacheReadTokens,
    int CacheWriteTokens);

internal sealed record LlmToolUseCall(
    string ToolUseId,
    string Name,
    string InputJson);

internal abstract record LlmEvent;

internal sealed record TextDelta(string Text) : LlmEvent;

internal sealed record ToolUseStarted(string ToolUseId, string Name) : LlmEvent;

/// <summary>
/// Kết thúc một lượt gọi model. <see cref="RawContentJson"/> là mảng content blocks nguyên văn (gồm cả
/// <c>thinking</c> có <c>signature</c>, <c>text</c>, <c>tool_use</c>) để lưu thẳng vào cột <c>json</c>
/// của <c>assistant.messages</c> (ADR-016 §5 — preserved thinking).
/// </summary>
internal sealed record TurnCompleted(
    string RawContentJson,
    string DisplayText,
    string StopReason,
    string Model,
    LlmUsage Usage,
    int FirstTokenMs,
    int DurationMs,
    IReadOnlyList<LlmToolUseCall> ToolUses) : LlmEvent;

/// <summary>Lỗi từ nhà cung cấp LLM (429 / 5xx / lỗi mạng / lỗi giao thức) sau khi đã hết retry.</summary>
internal sealed class LlmProviderException(
    string code,
    string message,
    int? statusCode = null,
    int? retryAfterSeconds = null,
    Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;

    public int? StatusCode { get; } = statusCode;

    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}
