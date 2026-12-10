using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Sales.Contracts;
using server.Modules.Sales.Domain;

namespace server.Modules.Sales.Features.Orders;

internal sealed class OrderLookup(AppDbContext db) : IOrderLookup
{
    public const int MaxLimit = 10;

    public async Task<IReadOnlyList<OrderBrief>> RecentForUserAsync(Guid userId, int limit, CancellationToken ct)
    {
        int take = Math.Clamp(limit, 1, MaxLimit);
        var orders = await db.Set<Order>().AsNoTracking()
            .Where(o => o.UserId == userId)
            .OrderByDescending(o => o.CreatedAt)
            .Take(take)
            .Select(o => new
            {
                o.Code,
                o.Status,
                o.CreatedAt,
                Items = o.Items.OrderBy(i => i.Id).Select(i => new { i.ProductNameSnapshot, i.VariantNameSnapshot, i.Quantity }).ToList(),
            })
            .ToListAsync(ct);

        return orders.Select(o => new OrderBrief(
            o.Code,
            SnakeCaseEnumConverter<OrderStatus>.ToProvider(o.Status),
            o.CreatedAt,
            o.Items.Select(i => new OrderBriefItem(i.ProductNameSnapshot, i.VariantNameSnapshot, i.Quantity)).ToList())).ToList();
    }
}
