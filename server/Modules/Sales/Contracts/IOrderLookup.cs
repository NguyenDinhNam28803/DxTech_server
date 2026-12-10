namespace server.Modules.Sales.Contracts;

/// <summary>Một dòng đơn rút gọn: tên đã chụp lúc đặt. Không có giá, SKU, key — chỉ đủ để khách nhận ra đơn của mình.</summary>
public sealed record OrderBriefItem(string ProductName, string VariantName, int Quantity);

/// <param name="Code">Mã đơn khách thấy (vd. DXA7K2M9Q2).</param>
/// <param name="Status">pending_payment | paid | fulfilled | cancelled | refunded.</param>
public sealed record OrderBrief(string Code, string Status, DateTimeOffset CreatedAt, IReadOnlyList<OrderBriefItem> Items);

/// <summary>
/// Đơn gần đây của MỘT khách — cho trợ lý AI (ADR-016 §6, AI-2). Chỉ đọc. <c>userId</c> do server lấy từ JWT, không bao giờ từ
/// tham số model gửi; không trả license key, số tiền, thông tin thanh toán.
/// </summary>
public interface IOrderLookup
{
    /// <summary>Mới nhất trước. <paramref name="limit"/> được kẹp vào 1–10.</summary>
    Task<IReadOnlyList<OrderBrief>> RecentForUserAsync(Guid userId, int limit, CancellationToken ct);
}
