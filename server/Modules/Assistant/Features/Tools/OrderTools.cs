using System.Text.Json;
using server.Modules.Assistant.Llm;
using server.Modules.Sales.Contracts;

namespace server.Modules.Assistant.Features.Tools;

/// <summary>
/// Tool 5: <c>get_my_orders</c> (ADR-016, AI-2) — tra cứu đơn hàng gần đây của chính tài khoản đang đăng nhập.
/// <c>userId</c> lấy tuyệt đối từ JWT ở server (<see cref="ToolExecutionContext.UserId"/>), không nhận từ model.
/// Không trả email, SĐT hay license key.
/// </summary>
internal sealed class GetMyOrdersTool : IAssistantTool
{
    public string Name => "get_my_orders";

    public string StatusLabel => "Đang tra cứu đơn hàng của bạn…";

    public LlmToolDefinition Definition { get; } = new(
        "get_my_orders",
        "Get the most recent orders belonging to the currently logged-in customer (order code, status, created date, product/variant names). Never returns email or license keys.",
        ToolSchemaHelper.ParseSchema("""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "limit": { "type": "integer", "description": "Number of recent orders to return (1-5)." }
          },
          "required": ["limit"]
        }
        """));

    public async Task<ToolExecutionResult> ExecuteAsync(
        JsonElement input,
        ToolExecutionContext context,
        IServiceProvider scopedServices,
        CancellationToken ct)
    {
        if (!ToolInputValidator.TryGetBoundedInt(input, "limit", 1, 5, 5, out int limit, out string? err))
        {
            return ToolExecutionResult.Error(err!);
        }

        IOrderLookup orders = scopedServices.GetRequiredService<IOrderLookup>();
        IReadOnlyList<OrderBrief> recent = await orders.RecentForUserAsync(context.UserId, limit, ct);

        var payload = recent.Select(o => new
        {
            order_code = o.OrderCode,
            status = o.Status,
            created_at = o.CreatedAt.ToString("yyyy-MM-dd"),
            items = o.Items.Select(i => new
            {
                product_name = i.ProductName,
                variant_name = i.VariantName,
                quantity = i.Quantity,
            }),
        }).ToList();

        string json = JsonSerializer.Serialize(new { orders = payload });
        string summary = JsonSerializer.Serialize(new { count = payload.Count });
        return new ToolExecutionResult(json, summary, IsError: false, Cards: []);
    }
}
