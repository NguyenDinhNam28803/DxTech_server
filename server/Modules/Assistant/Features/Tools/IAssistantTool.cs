using System.Text.Json;
using server.Modules.Assistant.Llm;

namespace server.Modules.Assistant.Features.Tools;

/// <summary>Ngữ cảnh thực thi tool (chỉ truyền <c>UserId</c> lấy từ JWT phía server — model không bao giờ tự truyền).</summary>
internal sealed record ToolExecutionContext(Guid UserId, Guid ConversationId);

/// <summary>Thẻ sản phẩm do SERVER dựng trực tiếp từ kết quả DB — giá không bao giờ lấy từ chữ model viết (ADR-016 §9).</summary>
public sealed record AssistantProductCard(
    string Slug,
    string Name,
    string? VariantName,
    long PriceVnd,
    long? CompareAtPriceVnd,
    bool InStock,
    string Url);

/// <summary>Kết quả thực thi một tool để gửi lại model dưới dạng <c>tool_result</c> và đẩy sự kiện SSE nếu có.</summary>
internal sealed record ToolExecutionResult(
    string ContentJson,
    string SummaryJson,
    bool IsError,
    IReadOnlyList<AssistantProductCard> Cards,
    string? HandoffSummary = null)
{
    public static ToolExecutionResult Error(string message)
    {
        string json = JsonSerializer.Serialize(new { error = message });
        return new ToolExecutionResult(json, json, IsError: true, Cards: []);
    }
}

/// <summary>Một tool đọc dữ liệu mà trợ lý có thể gọi (ADR-016 §6 — không có tool nào ghi dữ liệu nghiệp vụ).</summary>
internal interface IAssistantTool
{
    string Name { get; }

    /// <summary>Nhãn tiếng Việt gửi qua SSE <c>status</c> khi model bắt đầu gọi tool.</summary>
    string StatusLabel { get; }

    LlmToolDefinition Definition { get; }

    Task<ToolExecutionResult> ExecuteAsync(
        JsonElement input,
        ToolExecutionContext context,
        IServiceProvider scopedServices,
        CancellationToken ct);
}
