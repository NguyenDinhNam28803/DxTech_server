using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Payments.Contracts;
using server.Modules.Payments.Domain;
using server.Shared.Results;

namespace server.Modules.Payments.Features.Admin;

internal sealed class PaymentLedger(AppDbContext db) : IPaymentLedger
{
    public async Task<IReadOnlyList<PaymentRecord>> ForOrderAsync(Guid orderId, CancellationToken ct)
    {
        List<Payment> rows = await db.Set<Payment>().AsNoTracking()
            .Where(p => p.OrderId == orderId).OrderBy(p => p.CreatedAt).ToListAsync(ct);
        return rows.Select(p => new PaymentRecord(
            p.Id, SnakeCaseEnumConverter<PaymentProvider>.ToProvider(p.Provider), p.AmountVnd,
            SnakeCaseEnumConverter<PaymentMatchStatus>.ToProvider(p.MatchStatus), p.BankReference, p.PaidAt,
            p.ResolvedAt, p.ResolutionNote)).ToList();
    }

    public Task<int> CountUnresolvedAsync(CancellationToken ct)
        => db.Set<Payment>().CountAsync(p => p.MatchStatus != PaymentMatchStatus.Matched && p.ResolvedAt == null, ct);
}

public sealed record ResolvePaymentRequest(string? Note);

/// <summary>
/// Đánh dấu đã xử lý một khoản tiền lệch (đã hoàn tiền, đã gộp vào đơn khác…). Chỉ ghi ghi chú + người xử lý —
/// không đổi số tiền hay đơn (quyền DB chỉ cho sửa 3 cột <c>resolved_*</c>). Việc chuyển tiền trả làm ở ngân hàng.
/// </summary>
public sealed class ResolvePaymentHandler
{
    private readonly AppDbContext _db;
    private readonly TimeProvider _time;

    internal ResolvePaymentHandler(AppDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<Result> HandleAsync(Guid adminId, Guid paymentId, ResolvePaymentRequest request, CancellationToken ct)
    {
        string note = request.Note?.Trim() ?? "";
        if (note.Length is < 3 or > 1000)
        {
            return Error.Validation("payments.resolve_invalid", "Ghi chú xử lý 3–1.000 ký tự.",
                new Dictionary<string, string[]> { ["note"] = ["Ghi rõ đã xử lý thế nào (3–1.000 ký tự)."] });
        }

        DateTimeOffset now = _time.GetUtcNow();
        // Một câu UPDATE có điều kiện: hai admin bấm cùng lúc ⇒ chỉ một người ghi được, người sau nhận 409.
        int updated = await _db.Set<Payment>()
            .Where(p => p.Id == paymentId && p.ResolvedAt == null && p.MatchStatus != PaymentMatchStatus.Matched)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.ResolvedAt, now)
                .SetProperty(p => p.ResolvedBy, adminId)
                .SetProperty(p => p.ResolutionNote, note), ct);
        if (updated == 1)
        {
            return Result.Success();
        }

        bool exists = await _db.Set<Payment>().AnyAsync(p => p.Id == paymentId, ct);
        return exists
            ? Error.Conflict("payments.not_resolvable", "Khoản tiền này đã được xử lý hoặc không cần xử lý.")
            : Error.NotFound("payments.not_found", "Không tìm thấy khoản tiền.");
    }
}
