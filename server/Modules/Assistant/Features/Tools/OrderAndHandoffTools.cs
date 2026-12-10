using System.Globalization;
using System.Text.RegularExpressions;
using server.Modules.Sales.Contracts;

namespace server.Modules.Assistant.Features.Tools;

/// <summary>
/// Đơn gần đây của CHÍNH khách đang chat (AI-2). Không có tham số user: <see cref="ToolContext.UserId"/> lấy từ JWT của request.
/// Không trả license key, số tiền, thông tin thanh toán — khách xem các thứ đó ở trang đơn hàng sau khi đăng nhập.
/// Định nghĩa tool này nằm trong tiền tố cache từ lượt đầu của mọi hội thoại (ADR-016 §5); đổi ⇒ tăng <c>PromptBuilder.Version</c>.
/// </summary>
internal sealed class GetMyOrdersTool(IOrderLookup orders) : IAssistantTool
{
    public const string ToolName = "get_my_orders";
    public const int DefaultLimit = 3;

    public static readonly ToolDefinition Spec = new(
        ToolName,
        "List the signed-in customer's most recent orders (order code, status, date, items). Never accepts a user id: " +
        "the server always uses the current customer. Never shows license keys or amounts. Status meanings: " +
        "pending_payment = waiting for the bank transfer; paid = payment received, being prepared; fulfilled = delivered " +
        "(the customer finds the key on the order page); cancelled; refunded. For any problem with an order " +
        "(refund, wrong key, payment not recognised) offer handoff_to_human instead of guessing.",
        [
            new ToolParam("limit", ToolParamKind.Integer, $"How many recent orders to return (default {DefaultLimit}).", Min: 1, Max: 5),
        ]);

    public ToolDefinition Definition => Spec;

    public async Task<ToolOutcome> ExecuteAsync(ValidatedInput input, ToolContext context, CancellationToken ct)
    {
        int limit = (int)(input.Long("limit") ?? DefaultLimit);
        IReadOnlyList<OrderBrief> recent = await orders.RecentForUserAsync(context.UserId, limit, ct);

        if (recent.Count == 0)
        {
            return new ToolOutcome(
                ToolJson.Serialize(new { orders = Array.Empty<object>(), note = "The customer has no orders yet." }),
                IsError: false,
                SummaryJson: ToolJson.Serialize(new { count = 0 }));
        }

        var result = recent.Select(o => new
        {
            order_code = o.Code,
            o.Status,
            // Ngày theo giờ Việt Nam, đúng định dạng khách đọc — model không phải đổi múi giờ.
            created_at = o.CreatedAt.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture),
            items = o.Items.Select(i => new { product_name = i.ProductName, variant_name = i.VariantName, quantity = i.Quantity }),
        });

        // Bản lưu ở tool_calls chỉ có số lượng và trạng thái — không mã đơn, không tên sản phẩm (dữ liệu của khách, tồn tại 90 ngày).
        return new ToolOutcome(
            ToolJson.Serialize(new { orders = result }),
            IsError: false,
            SummaryJson: ToolJson.Serialize(new { count = recent.Count, statuses = recent.Select(o => o.Status) }));
    }
}

/// <summary>
/// Mời khách gặp nhân viên (AI-2). KHÔNG ghi database và KHÔNG nhận thông tin liên hệ: server phát sự kiện SSE <c>handoff</c>, widget mở form
/// liên hệ có sẵn (có ô đồng ý NĐ 13) và điền sẵn ô lời nhắn bằng bản tóm tắt. Khách tự nhập họ tên/số điện thoại — chúng không đi qua model.
/// </summary>
internal sealed partial class HandoffToHumanTool : IAssistantTool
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
    {
        string summary = MaskPersonalData(input.String("summary")!.Trim());
        if (summary.Length == 0)
        {
            return Task.FromResult(ToolOutcome.Error("Bản tóm tắt đang trống. Hãy tóm tắt nhu cầu của khách trong một hai câu."));
        }

        return Task.FromResult(new ToolOutcome(
            // Dặn model: form đã mở, đừng xin số điện thoại, đừng hứa thời gian phản hồi (cửa hàng chưa cam kết SLA).
            ToolJson.Serialize(new { ok = true, note = "The contact form is now shown to the customer. Tell them to fill it in; do not ask for their phone or email and do not promise a response time." }),
            IsError: false,
            SummaryJson: ToolJson.Serialize(new { ok = true }),
            HandoffSummary: summary));
    }

    /// <summary>
    /// Lớp phòng thủ thứ hai (lớp thứ nhất là mô tả tool): bản tóm tắt sẽ được điền vào ô lời nhắn của form và gửi cho nhân viên, nên che email
    /// và dãy số dài (số điện thoại, CCCD, thẻ) nếu model lỡ chép từ lời khách. Chỉ che bản gửi ra widget; đầu vào thô vẫn nằm trong
    /// <c>tool_calls.input</c> và hết hạn theo <c>RetentionDays</c> như mọi tin nhắn khác.
    /// </summary>
    internal static string MaskPersonalData(string text)
    {
        text = EmailPattern().Replace(text, "[email]");
        return LongNumberPattern().Replace(text, "[số]");
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailPattern();

    // 8+ chữ số, cho phép khoảng trắng/chấm/gạch/dấu + xen giữa ("0912 345 678", "+84.912.345.678").
    [GeneratedRegex(@"\+?\d(?:[ .\-]?\d){7,}")]
    private static partial Regex LongNumberPattern();
}
