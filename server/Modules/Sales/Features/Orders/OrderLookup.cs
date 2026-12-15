using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Sales.Contracts;
using server.Modules.Sales.Domain;

namespace server.Modules.Sales.Features.Orders;

internal sealed class OrderLookup(AppDbContext db) : IOrderLookup
{
    public async Task<IReadOnlyList<OrderBrief>> RecentForUserAsync(Guid userId, int limit, CancellationToken ct)
    {
        int take = Math.Clamp(limit, 1, 5);
        var rows = await db.Set<Order>()
            .AsNoTracking()
            .Where(o => o.UserId == userId)
            .OrderByDescending(o => o.CreatedAt)
            .Take(take)
            .Select(o => new
            {
                o.Code,
                o.Status,
                o.CreatedAt,
                Items = o.Items.Select(i => new
                {
                    i.ProductNameSnapshot,
                    i.VariantNameSnapshot,
                    i.Quantity,
                }).ToList(),
            })
            .AsSplitQuery()
            .ToListAsync(ct);

        return rows.Select(r => new OrderBrief(
            r.Code,
            SnakeCaseEnumConverter<OrderStatus>.ToProvider(r.Status),
            r.CreatedAt,
            r.Items.Select(i => new OrderBriefItem(i.ProductNameSnapshot, i.VariantNameSnapshot, i.Quantity)).ToList())).ToList();
    }
}
