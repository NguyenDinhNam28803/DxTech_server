namespace server.Modules.Payments.Contracts;

/// <summary>Sổ tiền vào cho trang quản trị (Phase 4): khoản tiền của một đơn, số khoản lệch đang chờ xử lý.</summary>
public interface IPaymentLedger
{
    Task<IReadOnlyList<PaymentRecord>> ForOrderAsync(Guid orderId, CancellationToken ct);

    Task<int> CountUnresolvedAsync(CancellationToken ct);
}

/// <param name="MatchStatus">matched | underpaid | overpaid | no_order_code | unknown_order | order_not_payable | late_no_stock.</param>
public sealed record PaymentRecord(
    Guid Id, string Provider, long AmountVnd, string MatchStatus, string? BankReference, DateTimeOffset PaidAt,
    DateTimeOffset? ResolvedAt, string? ResolutionNote);
