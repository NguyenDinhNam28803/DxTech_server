namespace server.Modules.Assistant.Features.Tools;

/// <summary>
/// Thẻ sản phẩm gửi cho widget (SSE <c>card</c>). Do SERVER dựng từ kết quả tool — giá trên thẻ là giá trong database,
/// không phải chữ model viết (chống "bot nói sai giá").
/// </summary>
internal sealed record ProductCard(
    string Slug,
    string Name,
    string? VariantName,
    long PriceVnd,
    long? CompareAtPriceVnd,
    bool InStock,
    string Url)
{
    public static string UrlFor(string slug) => $"/san-pham/{slug}";
}

/// <summary>
/// Kết quả một lần chạy tool. <paramref name="ResultJson"/> là chuỗi gửi lại cho model (trong <c>tool_result</c>);
/// <paramref name="SummaryJson"/> là bản rút gọn lưu ở <c>tool_calls.result_summary</c> — không chứa dữ liệu cá nhân.
/// </summary>
internal sealed record ToolOutcome(
    string ResultJson,
    bool IsError,
    string? SummaryJson = null,
    IReadOnlyList<ProductCard>? Cards = null,
    string? HandoffSummary = null)
{
    public IReadOnlyList<ProductCard> CardList => Cards ?? [];

    /// <summary>Lỗi để model đọc: một câu ngắn tiếng Việt (design mục 5). <paramref name="message"/> không được chứa chi tiết hệ thống.</summary>
    public static ToolOutcome Error(string message)
        => new(message, true, SummaryJson: null);
}

/// <summary>Bối cảnh chạy tool. <see cref="UserId"/> lấy từ JWT của request — KHÔNG bao giờ từ tham số model gửi (ADR-016 §6).</summary>
internal sealed record ToolContext(Guid UserId);

/// <summary>Một tool. Được tạo mới trong scope DI riêng cho mỗi lần gọi (DbContext không an toàn khi dùng song song).</summary>
internal interface IAssistantTool
{
    ToolDefinition Definition { get; }

    Task<ToolOutcome> ExecuteAsync(ValidatedInput input, ToolContext context, CancellationToken ct);
}
