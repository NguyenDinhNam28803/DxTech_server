namespace server.Modules.Sales.Contracts;

/// <summary>
/// Hoạt động đơn hàng theo gói — cho Catalog (PR-24) chặn xoá gói/sản phẩm đang có đơn chờ thanh toán: khách đã
/// nhận mã QR, nếu xoá gói thì tiền đến muộn không còn chỗ đối chiếu rõ ràng.
/// </summary>
public interface IOrderActivity
{
    /// <summary>Có ít nhất một đơn <c>pending_payment</c> chứa một trong các gói này.</summary>
    Task<bool> HasPendingOrdersAsync(IReadOnlyCollection<Guid> variantIds, CancellationToken ct);
}
