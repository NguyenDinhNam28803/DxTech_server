using System.Text.Json;
using server.Modules.Assistant.Llm;

namespace server.Modules.Assistant.Features.Tools;

/// <summary>
/// Danh mục cố định cả 6 tool của trợ lý (ADR-016 §5, §6).
/// Thứ tự tool luôn cố định để tiền tố prompt (tools → system → messages) giữ nguyên cache.
/// </summary>
internal sealed class ToolRegistry
{
    private readonly IReadOnlyList<IAssistantTool> ordered;
    private readonly Dictionary<string, IAssistantTool> byName;

    public ToolRegistry(IEnumerable<IAssistantTool> tools)
    {
        ordered = tools.ToList();
        byName = ordered.ToDictionary(t => t.Name, StringComparer.Ordinal);
        Definitions = ordered.Select(t => t.Definition).ToList();
    }

    public IReadOnlyList<LlmToolDefinition> Definitions { get; }

    public IAssistantTool? Find(string name) => byName.GetValueOrDefault(name);

    public string GetStatusLabel(string name)
        => byName.TryGetValue(name, out IAssistantTool? tool) ? tool.StatusLabel : "Đang tra cứu thông tin…";
}

/// <summary>
/// Tool 6: <c>handoff_to_human</c> — không ghi DB, chỉ phát sự kiện SSE <c>handoff</c> để widget mở form liên hệ
/// của module Content (<c>content.leads</c>, có ô đồng ý NĐ 13). Thông tin cá nhân không đi qua model (ADR-016 §6).
/// </summary>
internal sealed class HandoffToHumanTool : IAssistantTool
{
    public string Name => "handoff_to_human";

    public string StatusLabel => "Đang chuẩn bị kết nối nhân viên tư vấn…";

    public LlmToolDefinition Definition { get; } = new(
        "handoff_to_human",
        "Suggest handing off the customer to a human consultant when they need custom enterprise quotes, invoicing, support outside catalog, or explicitly ask for staff. Does not collect personal contact info.",
        ToolSchemaHelper.ParseSchema("""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "summary": { "type": "string", "description": "Short Vietnamese summary of customer needs (<= 500 chars, no personal contact details)." }
          },
          "required": ["summary"]
        }
        """));

    public Task<ToolExecutionResult> ExecuteAsync(
        JsonElement input,
        ToolExecutionContext context,
        IServiceProvider scopedServices,
        CancellationToken ct)
    {
        if (!ToolInputValidator.TryGetRequiredString(input, "summary", 1, 500, out string summary, out string? err))
        {
            return Task.FromResult(ToolExecutionResult.Error(err!));
        }

        string okJson = JsonSerializer.Serialize(new { ok = true });
        string logSummary = JsonSerializer.Serialize(new { handed_off = true, summary_length = summary.Length });
        return Task.FromResult(new ToolExecutionResult(okJson, logSummary, IsError: false, Cards: [], HandoffSummary: summary));
    }
}
