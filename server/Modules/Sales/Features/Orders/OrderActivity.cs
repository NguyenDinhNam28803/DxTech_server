using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Modules.Sales.Contracts;
using server.Modules.Sales.Domain;

namespace server.Modules.Sales.Features.Orders;

internal sealed class OrderActivity(AppDbContext db) : IOrderActivity
{
    public Task<bool> HasPendingOrdersAsync(IReadOnlyCollection<Guid> variantIds, CancellationToken ct)
    {
        if (variantIds.Count == 0)
        {
            return Task.FromResult(false);
        }

        Guid[] ids = variantIds.Distinct().ToArray();
        return (from i in db.Set<OrderItem>()
                join o in db.Set<Order>() on i.OrderId equals o.Id
                where ids.Contains(i.VariantId) && o.Status == OrderStatus.PendingPayment
                select i.Id).AnyAsync(ct);
    }
}
