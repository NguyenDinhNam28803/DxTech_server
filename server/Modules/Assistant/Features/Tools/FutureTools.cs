namespace server.Modules.Assistant.Features.Tools;

/// <summary>
/// Hai tool của AI-2. KHAI BÁO từ lượt đầu của mọi hội thoại (ADR-016 §5): thêm tool giữa chừng làm mất hiệu lực khối thinking
/// cũ. Trước khi AI-2 xong, chạy tool chỉ trả lỗi "Tính năng chưa mở" — đổi hành vi tool KHÔNG đổi tiền tố vì định nghĩa y nguyên.
/// Định nghĩa đổi ⇒ tăng <c>PromptBuilder.Version</c>.
/// </summary>
internal sealed class GetMyOrdersTool : IAssistantTool
{
    public const string ToolName = "get_my_orders";

    public static readonly ToolDefinition Spec = new(
        ToolName,
        "List the signed-in customer's most recent orders (order code, status, date, items). Never accepts a user id: " +
        "the server always uses the current customer. Never shows license keys.",
        [
            new ToolParam("limit", ToolParamKind.Integer, "How many recent orders to return (default 3).", Min: 1, Max: 5),
        ]);

    public ToolDefinition Definition => Spec;

    public Task<ToolOutcome> ExecuteAsync(ValidatedInput input, ToolContext context, CancellationToken ct)
        => Task.FromResult(ToolOutcome.Error("Tính năng tra đơn hàng chưa mở. Hãy gợi ý khách liên hệ nhân viên."));
}

internal sealed class HandoffToHumanTool : IAssistantTool
{
    public const string ToolName = "handoff_to_human";
    public const int MaxSummaryChars = 500;

    public static readonly ToolDefinition Spec = new(
        ToolName,
        "Offer to connect the customer with a human sales agent. Pass a short summary of what the customer needs, without " +
        "personal data. The website then shows its contact form; never ask the customer for contact details yourself.",
        [
            new ToolParam("summary", ToolParamKind.String, "What the customer needs, in Vietnamese.", Required: true, Min: 1, Max: MaxSummaryChars),
        ]);

    public ToolDefinition Definition => Spec;

    public Task<ToolOutcome> ExecuteAsync(ValidatedInput input, ToolContext context, CancellationToken ct)
        => Task.FromResult(ToolOutcome.Error("Tính năng chuyển nhân viên chưa mở. Hãy mời khách để lại thông tin ở trang Liên hệ."));
}
