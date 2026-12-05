using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Catalog.Contracts;
using server.Modules.Identity.Contracts;
using server.Modules.Payments.Contracts;
using server.Modules.Sales.Domain;

namespace server.Modules.Sales.Features.Admin;

/// <summary>
/// Số liệu trang tổng quan admin (Phase 4) — đọc thẳng từ <c>sales.orders</c>, không bảng tổng hợp.
/// Ở quy mô dự kiến (vài nghìn đơn/năm) mỗi lần gọi quét vài nghìn dòng ⇒ vài ms; khi vượt ~1 triệu đơn mới cần
/// index <c>paid_at</c> hoặc bảng tổng hợp theo ngày. Ngày cắt theo giờ Việt Nam (UTC+7, không có giờ mùa hè)
/// — dùng offset cố định thay vì tên múi giờ để không phụ thuộc tzdata của container/PostgreSQL.
/// </summary>
public sealed class SalesOverviewHandler
{
    public static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    public const int MaxDays = 365;
    public const int TopProductCount = 5;

    private readonly AppDbContext _db;
    private readonly IUserDirectory _users;
    private readonly IPaymentLedger _payments;
    private readonly IVariantDirectory _variants;
    private readonly TimeProvider _time;

    internal SalesOverviewHandler(AppDbContext db, IUserDirectory users, IPaymentLedger payments, IVariantDirectory variants, TimeProvider time)
    {
        _db = db;
        _users = users;
        _payments = payments;
        _variants = variants;
        _time = time;
    }

    /// <summary>Mốc [from, to) theo UTC của <paramref name="days"/> ngày gần nhất tính theo giờ Việt Nam, kết thúc hết hôm nay.</summary>
    public static (DateOnly FromDate, DateOnly ToDate, DateTimeOffset From, DateTimeOffset To) Range(DateTimeOffset now, int days)
    {
        DateOnly today = DateOnly.FromDateTime(now.ToOffset(VietnamOffset).DateTime);
        DateOnly first = today.AddDays(1 - days);
        DateTimeOffset from = new(first.ToDateTime(TimeOnly.MinValue), VietnamOffset);
        DateTimeOffset to = new(today.AddDays(1).ToDateTime(TimeOnly.MinValue), VietnamOffset);
        return (first, today, from.ToUniversalTime(), to.ToUniversalTime());
    }

    public async Task<SalesOverview> HandleAsync(int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 1, MaxDays);
        DateTimeOffset now = _time.GetUtcNow();
        (DateOnly fromDate, DateOnly toDate, DateTimeOffset start, DateTimeOffset end) = Range(now, days);
        DateTimeOffset prevStart = start.AddDays(-days);

        SalesKpis current = await KpisAsync(start, end, ct);
        SalesKpis previous = await KpisAsync(prevStart, start, ct);

        // Cộng theo ngày giờ Việt Nam ở SQL; ngày không có đơn được điền 0 ở dưới (biểu đồ cần trục liên tục).
        List<DailyRow> rows = await _db.Database.SqlQuery<DailyRow>($"""
            SELECT ((paid_at AT TIME ZONE 'UTC') + interval '7 hours')::date AS "Date",
                   sum(total_vnd)::bigint AS "RevenueVnd", count(*)::int AS "Orders"
              FROM sales.orders
             WHERE paid_at >= {start} AND paid_at < {end} AND status IN ('paid', 'fulfilled')
             GROUP BY 1
            """).ToListAsync(ct);
        Dictionary<DateOnly, DailyRow> byDate = rows.ToDictionary(r => r.Date);
        List<DailySales> daily = Enumerable.Range(0, days)
            .Select(i => fromDate.AddDays(i))
            .Select(d => byDate.TryGetValue(d, out DailyRow? r) ? new DailySales(d, r.RevenueVnd, r.Orders) : new DailySales(d, 0, 0))
            .ToList();

        var statuses = await _db.Set<Order>().AsNoTracking()
            .Where(o => o.CreatedAt >= start && o.CreatedAt < end)
            .GroupBy(o => o.Status)
            .Select(g => new { Status = g.Key, N = g.Count() })
            .ToListAsync(ct);

        // S1 (code review Phase 4): gom theo gói ở SQL rồi theo sản phẩm hiện tại ở bộ nhớ — số dòng = số gói đã bán
        // trong kỳ (vài chục), không phải số đơn. Gom theo tên chụp lúc đặt thì đổi tên sản phẩm (PR-24) tách một sản
        // phẩm thành hai dòng, còn hai sản phẩm trùng tên bị cộng chung.
        var byVariant = await (from i in _db.Set<OrderItem>().AsNoTracking()
                               join o in _db.Set<Order>().AsNoTracking() on i.OrderId equals o.Id
                               where o.PaidAt >= start && o.PaidAt < end && (o.Status == OrderStatus.Paid || o.Status == OrderStatus.Fulfilled)
                               group i by i.VariantId into g
                               select new { VariantId = g.Key, Name = g.Max(x => x.ProductNameSnapshot), Quantity = g.Sum(x => x.Quantity), Revenue = g.Sum(x => x.LineTotalVnd) })
            .ToListAsync(ct);
        IReadOnlyDictionary<Guid, VariantProductRef> products = await _variants.GetProductsAsync(byVariant.Select(v => v.VariantId).ToList(), ct);
        List<TopProduct> top = byVariant
            .Select(v => products.TryGetValue(v.VariantId, out VariantProductRef? p)
                ? (Key: p.ProductId.ToString(), Id: (Guid?)p.ProductId, Name: p.ProductName, v.Quantity, v.Revenue)
                : (Key: "name:" + v.Name, Id: null, v.Name, v.Quantity, v.Revenue))
            .GroupBy(x => x.Key)
            .Select(g => new TopProduct(g.First().Name, g.Sum(x => x.Quantity), g.Sum(x => x.Revenue), g.First().Id))
            .OrderByDescending(t => t.RevenueVnd).ThenBy(t => t.ProductName, StringComparer.Ordinal)
            .Take(TopProductCount)
            .ToList();

        int pending = await _db.Set<Order>().CountAsync(o => o.Status == OrderStatus.PendingPayment, ct);
        int awaiting = await _db.Set<Order>().CountAsync(o => o.Status == OrderStatus.Paid, ct);

        return new SalesOverview(
            days, fromDate, toDate, current, previous, daily,
            Enum.GetValues<OrderStatus>()
                .Select(s => new StatusCount(SnakeCaseEnumConverter<OrderStatus>.ToProvider(s), statuses.Where(x => x.Status == s).Sum(x => x.N)))
                .ToList(),
            top,
            pending, awaiting, await _payments.CountUnresolvedAsync(ct), await _users.CountCustomersCreatedAsync(start, end, ct), now);
    }

    private async Task<SalesKpis> KpisAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var paid = await _db.Set<Order>().AsNoTracking()
            .Where(o => o.PaidAt >= from && o.PaidAt < to && (o.Status == OrderStatus.Paid || o.Status == OrderStatus.Fulfilled))
            .GroupBy(_ => 1)
            .Select(g => new { Revenue = g.Sum(o => o.TotalVnd), N = g.Count(), Buyers = g.Select(o => o.UserId).Distinct().Count() })
            .SingleOrDefaultAsync(ct);
        var refunded = await _db.Set<Order>().AsNoTracking()
            .Where(o => o.RefundedAt >= from && o.RefundedAt < to)
            .GroupBy(_ => 1)
            .Select(g => new { Amount = g.Sum(o => o.TotalVnd), N = g.Count() })
            .SingleOrDefaultAsync(ct);

        long revenue = paid?.Revenue ?? 0;
        int n = paid?.N ?? 0;
        return new SalesKpis(revenue, n, n == 0 ? 0 : revenue / n, paid?.Buyers ?? 0, refunded?.Amount ?? 0, refunded?.N ?? 0);
    }

    internal sealed class DailyRow
    {
        public DateOnly Date { get; set; }

        public long RevenueVnd { get; set; }

        public int Orders { get; set; }
    }
}
