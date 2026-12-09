namespace server.Modules.Assistant.Llm;

/// <summary>
/// Cổng duy nhất tới model (ADR-016 §3, thiết kế mục 4). Giao diện nhỏ, chỉ chứa thứ dự án dùng, để (1) đổi SDK ↔ HttpClient
/// mà không đụng vòng lặp tool, (2) test bằng model giả — không tốn tiền, chạy trong CI.
/// Không dùng <c>IChatClient</c> của Microsoft.Extensions.AI: nó không có chỗ cho <c>cache_control</c>, <c>effort</c>, <c>strict</c>
/// và không giữ nguyên khối <c>thinking</c> — đúng những thứ quyết định chi phí và tính hợp lệ của lịch sử.
/// </summary>
internal interface ILlmClient
{
    /// <summary>
    /// Gửi một request, trả dòng sự kiện. Sự kiện cuối cùng của một lần gọi thành công LUÔN là <see cref="TurnCompleted"/>.
    /// Lỗi tạm thời (429/5xx) đã được thử lại bên trong; hết thử lại thì ném <see cref="LlmException"/>.
    /// </summary>
    IAsyncEnumerable<LlmEvent> StreamAsync(LlmRequest request, CancellationToken ct);
}

internal enum LlmThinking
{
    /// <summary><c>adaptive</c> — hạng Opus không tắt được; hạng Sonnet/Haiku dùng ở effort thấp.</summary>
    Adaptive,

    /// <summary><c>between_tools</c> — chỉ hạng Sonnet (effort ≤ high).</summary>
    BetweenTools,
}

/// <summary>Một khối system. <paramref name="CacheBreakpoint"/>: đặt <c>cache_control</c> ở cuối khối này.</summary>
internal sealed record LlmSystemBlock(string Text, bool CacheBreakpoint);

/// <summary>Định nghĩa tool gửi cho model. <paramref name="InputSchemaJson"/> là JSON Schema đã dựng sẵn (strict).</summary>
internal sealed record LlmTool(string Name, string Description, string InputSchemaJson);

/// <summary>
/// Một lượt lịch sử đúng như đã lưu: <paramref name="ContentJson"/> là mảng content blocks NGUYÊN VĂN (preserved thinking —
/// ADR-016 §5). Client không được sửa, sắp lại hay rút gọn.
/// </summary>
internal sealed record StoredTurn(string Role, string ContentJson);

internal sealed record LlmRequest(
    string Model,
    IReadOnlyList<LlmSystemBlock> System,
    IReadOnlyList<LlmTool> Tools,
    IReadOnlyList<StoredTurn> History,
    string Effort,
    LlmThinking Thinking,
    int MaxTokens,
    bool UseServerFallback);

internal sealed record LlmUsage(int InputTokens, int OutputTokens, int CacheReadTokens, int CacheWriteTokens)
{
    public static readonly LlmUsage Zero = new(0, 0, 0, 0);
}

internal abstract record LlmEvent;

/// <summary>Một đoạn chữ model đang viết (để stream cho khách).</summary>
internal sealed record TextDelta(string Text) : LlmEvent;

/// <summary>Model bắt đầu một lệnh gọi tool — widget hiện "Đang tìm sản phẩm…" để lấp khoảng lặng.</summary>
internal sealed record ToolUseStarted(string ToolUseId, string Name) : LlmEvent;

/// <summary>Kết thúc một lượt. <paramref name="RawContentJson"/> được lưu thẳng vào <c>messages.content</c>.</summary>
internal sealed record TurnCompleted(
    string RawContentJson,
    string StopReason,
    string Model,
    LlmUsage Usage,
    int FirstTokenMs) : LlmEvent;

/// <summary>Lỗi khi gọi model sau khi đã hết thử lại.</summary>
internal sealed class LlmException(LlmErrorKind kind, string message, TimeSpan? retryAfter = null, Exception? inner = null)
    : Exception(message, inner)
{
    public LlmErrorKind Kind { get; } = kind;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}

internal enum LlmErrorKind
{
    /// <summary>429 — chạm hạn mức của nhà cung cấp.</summary>
    RateLimited,

    /// <summary>5xx hoặc mạng — thử lại sau.</summary>
    Unavailable,

    /// <summary>Yêu cầu không hợp lệ (400) hoặc xác thực sai — lỗi cấu hình/code, thử lại không giúp ích.</summary>
    Invalid,
}
