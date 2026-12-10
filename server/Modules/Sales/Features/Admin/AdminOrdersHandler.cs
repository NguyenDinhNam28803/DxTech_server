using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Audit.Contracts;
using server.Modules.Inventory.Contracts;
using server.Modules.Payments.Contracts;
using server.Modules.Sales.Domain;
using server.Shared.Paging;
using server.Shared.Results;
using server.Shared.Text;

namespace server.Modules.Sales.Features.Admin;

/// <summary>
/// Quản lý đơn cho admin (Phase 4): danh sách, chi tiết, huỷ đơn chờ, ghi nhận hoàn tiền, xác nhận đã giao tay.
/// Mọi thay đổi trạng thái ghi một dòng <c>order_status_history</c> (actor = admin, kèm id người làm) VÀ một dòng nhật ký quản trị
/// chung (PR-33) trong cùng transaction — để "hôm qua ai đã hoàn tiền đơn nào" tra được một chỗ ở tab Nhật ký.
/// Ghi đè đồng thời (webhook / job hết hạn / khách huỷ cùng lúc) bị <c>xmin</c> chặn ⇒ 409, admin tải lại.
/// Hoàn tiền ở đây là GHI NHẬN: việc chuyển tiền trả khách làm ở ngân hàng.
/// </summary>
public sealed class AdminOrdersHandler
{
    public const int MaxReasonLength = 200;

    private readonly AppDbContext _db;
    private readonly IKeyReservation _keys;
    private readonly IPaymentLedger _payments;
    private readonly IAdminAudit _audit;
    private readonly TimeProvider _time;

    internal AdminOrdersHandler(AppDbContext db, IKeyReservation keys, IPaymentLedger payments, IAdminAudit audit, TimeProvider time)
    {
        _db = db;
        _keys = keys;
        _payments = payments;
        _audit = audit;
        _time = time;
    }

    private static string S<T>(T value) where T : struct, Enum => SnakeCaseEnumConverter<T>.ToProvider(value);

    /// <summary>
    /// Mới nhất trước. Phân trang offset (admin cần tổng số); lọc theo trạng thái dùng index <c>ix_orders_status_created</c>.
    /// Bộ lọc dùng chung với file xuất CSV (<see cref="Filter"/>).
    /// </summary>
    public async Task<Result<PagedResult<AdminOrderSummary>>> ListAsync(AdminOrderFilter filter, PageRequest page, CancellationToken ct)
    {
        Result<IQueryable<Order>> filtered = Filter(_db.Set<Order>().AsNoTracking(), filter);
        if (filtered.IsFailure)
        {
            return filtered.Error;
        }

        IQueryable<Order> q = filtered.Value;
        int total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(o => new { o.Code, o.Status, o.CustomerName, o.CustomerEmail, o.TotalVnd, ItemCount = o.Items.Count, o.CreatedAt, o.PaidAt })
            .ToListAsync(ct);
        return new PagedResult<AdminOrderSummary>(
            rows.Select(r => new AdminOrderSummary(r.Code, S(r.Status), r.CustomerName, r.CustomerEmail, r.TotalVnd, r.ItemCount, r.CreatedAt, r.PaidAt)).ToList(),
            page.Page, page.PageSize, total);
    }

    /// <summary>
    /// Bộ lọc của trang Đơn hàng — dùng chung cho danh sách và file xuất (PR-25) để "xuất đúng những gì đang thấy".
    /// <c>q</c>: đúng mã đơn (DX…) ⇒ tra index mã; còn lại khớp một phần email/tên khách/mã.
    /// <c>from</c>/<c>to</c>: ngày TẠO đơn theo giờ Việt Nam, tính cả hai đầu.
    /// </summary>
    internal static Result<IQueryable<Order>> Filter(IQueryable<Order> q, AdminOrderFilter filter)
    {
        if (!string.IsNullOrWhiteSpace(filter.Status))
        {
            if (!SnakeCaseEnumConverter<OrderStatus>.TryFromProvider(filter.Status.Trim(), out OrderStatus s))
            {
                return Error.Validation("sales.bad_status", "Trạng thái không hợp lệ.",
                    new Dictionary<string, string[]> { ["status"] = ["pending_payment | paid | fulfilled | cancelled | refunded"] });
            }

            q = q.Where(o => o.Status == s);
        }

        // Ngoài khoảng hợp lý ⇒ 400 thay vì 500: 0001-01-01 đổi sang UTC lùi về năm 0, 9999-12-31 + 1 ngày tràn
        // (review PR #25 mục L1).
        foreach ((string field, DateOnly? day) in new[] { ("from", filter.From), ("to", filter.To) })
        {
            if (day is { } d && (d < MinFilterDay || d > MaxFilterDay))
            {
                return Error.Validation("sales.bad_range", "Ngày ngoài khoảng cho phép.",
                    new Dictionary<string, string[]> { [field] = [$"Từ {MinFilterDay:yyyy-MM-dd} đến {MaxFilterDay:yyyy-MM-dd}."] });
            }
        }

        if (filter.From is { } from && filter.To is { } to && from > to)
        {
            return Error.Validation("sales.bad_range", "Ngày bắt đầu sau ngày kết thúc.",
                new Dictionary<string, string[]> { ["from"] = ["Ngày bắt đầu phải trước hoặc bằng ngày kết thúc."] });
        }

        if (filter.From is { } f)
        {
            DateTimeOffset start = StartOfVietnamDay(f);
            q = q.Where(o => o.CreatedAt >= start);
        }

        if (filter.To is { } t)
        {
            DateTimeOffset end = StartOfVietnamDay(t.AddDays(1));
            q = q.Where(o => o.CreatedAt < end);
        }

        string? term = filter.Q?.Trim();
        if (!string.IsNullOrEmpty(term))
        {
            string upper = term.ToUpperInvariant();
            if (OrderCode.IsValid(upper))
            {
                q = q.Where(o => o.Code == upper);
            }
            else
            {
                string pattern = "%" + Like.Escape(term[..Math.Min(term.Length, 100)]) + "%";
                q = q.Where(o => EF.Functions.ILike(o.CustomerEmail, pattern, Like.EscapeChar)
                              || EF.Functions.ILike(o.CustomerName, pattern, Like.EscapeChar)
                              || EF.Functions.ILike(o.Code, pattern, Like.EscapeChar));
            }
        }

        return Result.Success(q);
    }

    internal static readonly DateOnly MinFilterDay = new(2020, 1, 1);
    internal static readonly DateOnly MaxFilterDay = new(2100, 12, 31);

    /// <summary>00:00 giờ Việt Nam (UTC+7, không có giờ mùa hè) của <paramref name="day"/>, dạng UTC cho Npgsql.</summary>
    internal static DateTimeOffset StartOfVietnamDay(DateOnly day)
        => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), SalesOverviewHandler.VietnamOffset).ToUniversalTime();

    public async Task<Result<AdminOrderDetail>> GetAsync(string code, CancellationToken ct)
    {
        Guid? id = await FindIdAsync(code, ct);
        return id is null ? NotFound() : await LoadAsync(id.Value, ct);
    }

    /// <summary>Huỷ đơn đang chờ thanh toán (khách gọi điện nhờ huỷ, đơn nghi gian lận…). Key giữ cho đơn về kho ngay.</summary>
    public async Task<Result<AdminOrderDetail>> CancelAsync(Guid adminId, string code, AdminCancelRequest request, CancellationToken ct)
    {
        Result<string?> reason = Reason(request.Reason, required: false);
        if (reason.IsFailure)
        {
            return reason.Error;
        }

        Order? order = await LoadTrackedAsync(code, ct);
        if (order is null)
        {
            return NotFound();
        }

        if (order.Status != OrderStatus.PendingPayment)
        {
            return Error.Conflict("sales.not_cancellable", "Chỉ huỷ được đơn đang chờ thanh toán. Đơn đã trả tiền thì dùng hoàn tiền.");
        }

        DateTimeOffset now = _time.GetUtcNow();
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        order.Cancel(OrderCancelReason.Admin, now);
        _db.Add(new OrderStatusHistory(order.Id, OrderStatus.PendingPayment, OrderStatus.Cancelled, OrderActorType.Admin, now, adminId,
            reason.Value ?? "admin_cancel"));
        _audit.Record(adminId, AuditActions.OrderCancel, AuditEntityTypes.Order, order.Code, reason.Value,
            before: new { status = S(OrderStatus.PendingPayment) }, after: new { status = S(OrderStatus.Cancelled), totalVnd = order.TotalVnd });
        if (!await TrySaveAsync(ct))
        {
            return Changed();
        }

        await _keys.ReleaseAsync(order.Items.Select(i => i.Id).ToArray(), ct);
        await tx.CommitAsync(ct);
        return await LoadAsync(order.Id, ct);
    }

    /// <summary>
    /// Ghi nhận đã hoàn tiền cho đơn <c>paid</c>/<c>fulfilled</c>. Key còn đang giữ (giao lỗi) về kho;
    /// key đã giao bị thu hồi nếu <see cref="AdminRefundRequest.RevokeKeys"/> (khách không còn thấy key ở trang đơn).
    /// </summary>
    public async Task<Result<AdminOrderDetail>> RefundAsync(Guid adminId, string code, AdminRefundRequest request, CancellationToken ct)
    {
        Result<string?> reason = Reason(request.Reason, required: true);
        if (reason.IsFailure)
        {
            return reason.Error;
        }

        Order? order = await LoadTrackedAsync(code, ct);
        if (order is null)
        {
            return NotFound();
        }

        if (order.Status is not (OrderStatus.Paid or OrderStatus.Fulfilled))
        {
            return Error.Conflict("sales.not_refundable", "Chỉ hoàn tiền được đơn đã thanh toán.");
        }

        DateTimeOffset now = _time.GetUtcNow();
        OrderStatus from = order.Status;
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        order.Status = OrderStatus.Refunded;
        order.RefundedAt = now;
        _db.Add(new OrderStatusHistory(order.Id, from, OrderStatus.Refunded, OrderActorType.Admin, now, adminId, reason.Value));
        _audit.Record(adminId, AuditActions.OrderRefund, AuditEntityTypes.Order, order.Code, reason.Value,
            before: new { status = S(from) },
            after: new { status = S(OrderStatus.Refunded), totalVnd = order.TotalVnd, revokeKeys = request.RevokeKeys });
        if (!await TrySaveAsync(ct))
        {
            return Changed();
        }

        Guid[] items = order.Items.Select(i => i.Id).ToArray();
        await _keys.ReleaseAsync(items, ct);
        if (request.RevokeKeys)
        {
            await _keys.RevokeDeliveredAsync(items, $"refund {order.Code}: {reason.Value}", ct);
        }

        await tx.CommitAsync(ct);
        return await LoadAsync(order.Id, ct);
    }

    /// <summary>
    /// Xác nhận đã giao các dòng account/manual cho đơn <c>paid</c> ⇒ <c>fulfilled</c>. Dòng license_key phải đã giao
    /// (key giao tự động khi tiền về); nếu chưa — giao key lỗi — thì không cho đánh dấu hoàn tất.
    /// </summary>
    public async Task<Result<AdminOrderDetail>> FulfillAsync(Guid adminId, string code, AdminFulfillRequest request, CancellationToken ct)
    {
        Result<string?> note = Reason(request.Note, required: false);
        if (note.IsFailure)
        {
            return note.Error;
        }

        Order? order = await LoadTrackedAsync(code, ct);
        if (order is null)
        {
            return NotFound();
        }

        if (order.Status != OrderStatus.Paid)
        {
            return Error.Conflict("sales.not_fulfillable", "Chỉ đánh dấu đã giao cho đơn đã thanh toán, chưa giao xong.");
        }

        if (order.Items.Any(i => i.DeliveryType == ItemDeliveryType.LicenseKey && i.FulfilledAt is null))
        {
            return Error.Conflict("sales.keys_not_delivered", "Đơn còn dòng license key chưa giao được — kiểm tra kho rồi hoàn tiền nếu cần.");
        }

        DateTimeOffset now = _time.GetUtcNow();
        foreach (OrderItem item in order.Items.Where(i => i.FulfilledAt is null))
        {
            item.FulfilledAt = now;
        }

        order.Status = OrderStatus.Fulfilled;
        order.FulfilledAt = now;
        _db.Add(new OrderStatusHistory(order.Id, OrderStatus.Paid, OrderStatus.Fulfilled, OrderActorType.Admin, now, adminId,
            note.Value ?? "manual_delivery"));
        _audit.Record(adminId, AuditActions.OrderFulfill, AuditEntityTypes.Order, order.Code, note.Value,
            before: new { status = S(OrderStatus.Paid) }, after: new { status = S(OrderStatus.Fulfilled) });
        return await TrySaveAsync(ct) ? await LoadAsync(order.Id, ct) : Changed();
    }

    private async Task<Guid?> FindIdAsync(string code, CancellationToken ct)
    {
        string normalized = code.Trim().ToUpperInvariant();
        return OrderCode.IsValid(normalized)
            ? await _db.Set<Order>().Where(o => o.Code == normalized).Select(o => (Guid?)o.Id).SingleOrDefaultAsync(ct)
            : null;
    }

    private async Task<Order?> LoadTrackedAsync(string code, CancellationToken ct)
    {
        string normalized = code.Trim().ToUpperInvariant();
        return OrderCode.IsValid(normalized)
            ? await _db.Set<Order>().Include(o => o.Items).SingleOrDefaultAsync(o => o.Code == normalized, ct)
            : null;
    }

    private async Task<bool> TrySaveAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    private static Result<string?> Reason(string? value, bool required)
    {
        string? v = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if ((required && v is null) || v is { Length: < 3 or > MaxReasonLength })
        {
            return Error.Validation("sales.reason_invalid", "Lý do không hợp lệ.",
                new Dictionary<string, string[]> { ["reason"] = [$"{(required ? "Bắt buộc, " : "")}3–{MaxReasonLength} ký tự."] });
        }

        return v;
    }

    private static Error NotFound() => Error.NotFound("sales.order_not_found", "Không tìm thấy đơn hàng.");

    private static Error Changed() => Error.Conflict("sales.order_changed", "Đơn vừa thay đổi trạng thái. Vui lòng tải lại.");

    private async Task<AdminOrderDetail> LoadAsync(Guid orderId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        Order o = await _db.Set<Order>().AsNoTracking().Include(x => x.Items).SingleAsync(x => x.Id == orderId, ct);
        List<OrderStatusHistory> history = await _db.Set<OrderStatusHistory>().AsNoTracking()
            .Where(h => h.OrderId == orderId).OrderBy(h => h.Id).ToListAsync(ct);
        ILookup<Guid, KeyHint> hints = (await _keys.GetKeyHintsAsync(o.Items.Select(i => i.Id).ToArray(), ct)).ToLookup(k => k.OrderItemId);
        IReadOnlyList<PaymentRecord> payments = await _payments.ForOrderAsync(orderId, ct);

        JsonElement? vat = null;
        if (o.VatInfo is not null)
        {
            using JsonDocument doc = JsonDocument.Parse(o.VatInfo);
            vat = doc.RootElement.Clone();
        }

        bool keysDone = o.Items.All(i => i.DeliveryType != ItemDeliveryType.LicenseKey || i.FulfilledAt is not null);
        return new AdminOrderDetail(
            o.Code, S(o.Status), o.UserId, o.CustomerName, o.CustomerEmail, vat, o.SubtotalVnd, o.DiscountVnd, o.TotalVnd,
            o.CreatedAt, o.ExpiresAt, o.PaidAt, o.FulfilledAt, o.CancelledAt, o.CancelReason is { } r ? S(r) : null, o.RefundedAt, o.Note,
            o.Items.OrderBy(i => i.Id).Select(i => new AdminOrderLine(
                i.Id, i.ProductNameSnapshot, i.VariantNameSnapshot, i.SkuSnapshot, S(i.DeliveryType), i.UnitPriceVnd, i.Quantity,
                i.LineTotalVnd, i.FulfilledAt, hints[i.Id].Select(h => new AdminKeyView(h.Hint, h.Status)).ToList())).ToList(),
            history.Select(h => new AdminOrderEvent(h.FromStatus is { } f ? S(f) : null, S(h.ToStatus), S(h.ActorType), h.ActorUserId, h.Reason, h.CreatedAt)).ToList(),
            payments,
            new AdminOrderActions(
                CanCancel: o.Status == OrderStatus.PendingPayment,
                CanRefund: o.Status is OrderStatus.Paid or OrderStatus.Fulfilled,
                CanFulfill: o.Status == OrderStatus.Paid && keysDone));
    }
}
