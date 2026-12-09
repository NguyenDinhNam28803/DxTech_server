using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using server.Modules.Assistant.Llm;

namespace server.Modules.Assistant.Features.Tools;

/// <summary>
/// Danh sách tool CỐ ĐỊNH và có thứ tự cố định — là phần đầu của tiền tố cache (tools → system → messages). Thêm/bớt/sửa/đổi thứ tự
/// ⇒ phải tăng <c>PromptBuilder.Version</c> (hội thoại đang mở bị đóng, ADR-016 §5).
/// </summary>
internal static class ToolRegistry
{
    public static readonly IReadOnlyList<ToolDefinition> Definitions =
    [
        SearchProductsTool.Spec,
        GetProductTool.Spec,
        CompareVariantsTool.Spec,
        CheckStockTool.Spec,
        GetMyOrdersTool.Spec,
        HandoffToHumanTool.Spec,
    ];

    public static IReadOnlyList<LlmTool> LlmTools { get; } = Definitions.Select(d => d.ToLlmTool()).ToList();

    public static ToolDefinition? Find(string name) => Definitions.FirstOrDefault(d => d.Name == name);
}

/// <summary>Kết quả chạy một tool kèm số liệu cho <c>tool_calls</c>.</summary>
internal sealed record ToolRun(string ToolUseId, string Name, string InputJson, ToolOutcome Outcome, int DurationMs);

/// <summary>
/// Chạy tool an toàn: kiểm tra tham số → scope DI riêng → hạn giờ → bắt mọi ngoại lệ. KHÔNG BAO GIỜ ném ra vòng lặp: mọi thất bại
/// trở thành <c>tool_result</c> có <c>is_error</c> để model tự xử lý (thiết kế mục 5).
/// </summary>
internal sealed class ToolExecutor(IServiceScopeFactory scopes, IOptions<AssistantOptions> options, ILogger<ToolExecutor> logger)
{
    /// <summary>Thông báo cho model khi tool hỏng ngoài ý muốn — không kèm chi tiết hệ thống.</summary>
    public const string SystemError = "Lỗi hệ thống khi tra cứu. Hãy xin lỗi khách và gợi ý liên hệ nhân viên.";

    public async Task<ToolRun> RunAsync(string toolUseId, string name, System.Text.Json.JsonElement input, ToolContext context, CancellationToken ct)
    {
        string inputJson = input.GetRawText();
        long start = Stopwatch.GetTimestamp();
        ToolOutcome outcome = await ExecuteAsync(toolUseId, name, input, context, ct);
        return new ToolRun(toolUseId, name, inputJson, outcome, (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    private async Task<ToolOutcome> ExecuteAsync(string toolUseId, string name, System.Text.Json.JsonElement input, ToolContext context, CancellationToken ct)
    {
        ToolDefinition? definition = ToolRegistry.Find(name);
        if (definition is null)
        {
            return ToolOutcome.Error($"Không có tool tên '{name}'.");
        }

        ToolInputResult validated = definition.Validate(input);
        if (!validated.IsValid)
        {
            return ToolOutcome.Error(string.Join(" ", validated.Errors));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.ToolTimeoutSeconds));
        try
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            IAssistantTool tool = scope.ServiceProvider.GetServices<IAssistantTool>().First(t => t.Definition.Name == name);
            return await tool.ExecuteAsync(validated.Input!, context, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // khách đóng tab — dừng cả request, không phải lỗi tool
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Tool {Tool} quá {Seconds}s (tool_use {ToolUseId})", name, options.Value.ToolTimeoutSeconds, toolUseId);
            return ToolOutcome.Error("Tra cứu quá lâu. Hãy thử lại với yêu cầu đơn giản hơn hoặc gợi ý khách liên hệ nhân viên.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Tool {Tool} lỗi (tool_use {ToolUseId})", name, toolUseId);
            return ToolOutcome.Error(SystemError);
        }
    }
}
