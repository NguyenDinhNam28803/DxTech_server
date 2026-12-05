using System.Text.Json;
using server.Modules.Payments.Contracts;

namespace server.Modules.Sales.Features.Admin;

/// <summary>
/// Chỉ số của một khoảng thời gian. Doanh thu = tổng tiền đơn có <c>paid_at</c> trong khoảng và hiện còn
/// <c>paid</c>/<c>fulfilled</c> (đơn đã hoàn tiền không tính — tiền đã trả lại khách). Tiền hoàn tính theo <c>refunded_at</c>.
/// </summary>
/// <param name="Buyers">Số khách khác nhau có đơn được tính doanh thu.</param>
public sealed record SalesKpis(long RevenueVnd, int PaidOrders, long AverageOrderVnd, int Buyers, long RefundedVnd, int RefundedOrders);

/// <param name="Date">Ngày theo giờ Việt Nam (UTC+7).</param>
public sealed record DailySales(DateOnly Date, long RevenueVnd, int Orders);

public sealed record StatusCount(string Status, int Count);

/// <param name="ProductId">Sản phẩm hiện tại (gom mọi gói của nó); <c>null</c> nếu gói không còn trong Catalog (chỉ còn tên chụp trên đơn).</param>
/// <param name="ProductName">Tên hiện tại trong Catalog — đổi tên sản phẩm không làm tách thành hai dòng.</param>
public sealed record TopProduct(string ProductName, int Quantity, long RevenueVnd, Guid? ProductId = null);

/// <summary>
/// Trang tổng quan admin. <see cref="Previous"/> là khoảng liền trước cùng độ dài để tính tăng/giảm.
/// <see cref="Statuses"/> đếm đơn TẠO trong khoảng theo trạng thái hiện tại. Ngày tính theo giờ Việt Nam.
/// </summary>
/// <param name="PendingNow">Đơn đang chờ thanh toán lúc này (không phụ thuộc khoảng).</param>
/// <param name="PaidAwaitingDelivery">Đơn đã trả tiền nhưng chưa giao xong (gói account/manual hoặc giao key lỗi) — việc cần làm.</param>
/// <param name="UnresolvedPayments">Khoản tiền lệch chưa xử lý.</param>
/// <param name="NewCustomers">Tài khoản khách đăng ký trong khoảng.</param>
public sealed record SalesOverview(
    int Days, DateOnly From, DateOnly To, SalesKpis Current, SalesKpis Previous,
    IReadOnlyList<DailySales> Daily, IReadOnlyList<StatusCount> Statuses, IReadOnlyList<TopProduct> TopProducts,
    int PendingNow, int PaidAwaitingDelivery, int UnresolvedPayments, int NewCustomers, DateTimeOffset GeneratedAt);

public sealed record AdminOrderSummary(
    string Code, string Status, string CustomerName, string CustomerEmail, long TotalVnd, int ItemCount,
    DateTimeOffset CreatedAt, DateTimeOffset? PaidAt);

/// <param name="Status">available | reserved | delivered | revoked.</param>
public sealed record AdminKeyView(string Hint, string Status);

public sealed record AdminOrderLine(
    Guid Id, string ProductName, string VariantName, string Sku, string DeliveryType, long UnitPriceVnd, int Quantity,
    long LineTotalVnd, DateTimeOffset? FulfilledAt, IReadOnlyList<AdminKeyView> Keys);

/// <param name="ActorUserId">Người thao tác (khách/admin); null với hệ thống/webhook.</param>
public sealed record AdminOrderEvent(string? FromStatus, string ToStatus, string ActorType, Guid? ActorUserId, string? Reason, DateTimeOffset At);

/// <summary>Thao tác admin được phép ở trạng thái hiện tại — web dùng để bật/tắt nút, server vẫn kiểm tra lại.</summary>
public sealed record AdminOrderActions(bool CanCancel, bool CanRefund, bool CanFulfill);

/// <summary>
/// Chi tiết đơn cho admin. Không có key rõ — chỉ 4 ký tự cuối + trạng thái (ADR-014: chỉ chủ đơn xem key).
/// </summary>
public sealed record AdminOrderDetail(
    string Code, string Status, Guid CustomerId, string CustomerName, string CustomerEmail, JsonElement? VatInfo,
    long SubtotalVnd, long DiscountVnd, long TotalVnd,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? PaidAt, DateTimeOffset? FulfilledAt,
    DateTimeOffset? CancelledAt, string? CancelReason, DateTimeOffset? RefundedAt, string? Note,
    IReadOnlyList<AdminOrderLine> Lines, IReadOnlyList<AdminOrderEvent> Timeline, IReadOnlyList<PaymentRecord> Payments,
    AdminOrderActions Actions);

public sealed record AdminCancelRequest(string? Reason);

/// <param name="Reason">Bắt buộc 3–200 ký tự — ghi vào lịch sử đơn.</param>
/// <param name="RevokeKeys">true: thu hồi key đã giao (key không dùng lại được). false: chỉ ghi nhận hoàn tiền.</param>
public sealed record AdminRefundRequest(string? Reason, bool RevokeKeys);

public sealed record AdminFulfillRequest(string? Note);

/// <param name="PaidOrders">Đơn đã trả tiền (paid/fulfilled).</param>
/// <param name="SpentVnd">Tổng tiền các đơn đó.</param>
/// <summary>Bộ lọc trang Đơn hàng (và file xuất). <paramref name="From"/>/<paramref name="To"/>: ngày tạo theo giờ Việt Nam, tính cả hai đầu.</summary>
public sealed record AdminOrderFilter(string? Status = null, string? Q = null, DateOnly? From = null, DateOnly? To = null);

public sealed record AdminCustomer(
    Guid Id, string Email, string FullName, string Role, string Status, string? CompanyName,
    DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, int PaidOrders, long SpentVnd, DateTimeOffset? LastOrderAt);
