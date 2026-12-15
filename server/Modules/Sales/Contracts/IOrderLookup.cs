namespace server.Modules.Sales.Contracts;

/// <summary>
/// Tra cứu đơn hàng gần đây của chính người dùng đã đăng nhập (ADR-016, AI-2: tool <c>get_my_orders</c>).
/// Chỉ trả thông tin tối thiểu (mã đơn, trạng thái, ngày tạo, tên sản phẩm/gói) — KHÔNG trả email, tên hay license key.
/// </summary>
public interface IOrderLookup
{
    Task<IReadOnlyList<OrderBrief>> RecentForUserAsync(Guid userId, int limit, CancellationToken ct);
}

public sealed record OrderBriefItem(string ProductName, string VariantName, int Quantity);

public sealed record OrderBrief(
    string OrderCode,
    string Status,
    DateTimeOffset CreatedAt,
    IReadOnlyList<OrderBriefItem> Items);
