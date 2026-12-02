using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Catalog.Contracts;
using server.Modules.Catalog.Domain;

namespace server.Modules.Catalog.Features.Products;

internal sealed class VariantDirectory(AppDbContext db) : IVariantDirectory
{
    public async Task<VariantRef?> FindBySkuAsync(string sku, CancellationToken ct)
    {
        var v = await db.Set<ProductVariant>().AsNoTracking()
            .Where(x => x.Sku == sku)
            .Select(x => new { x.Id, x.Sku, x.Name, x.DeliveryType, x.IsActive })
            .SingleOrDefaultAsync(ct);
        return v is null ? null : new VariantRef(v.Id, v.Sku, v.Name, SnakeCaseEnumConverter<DeliveryType>.ToProvider(v.DeliveryType), v.IsActive);
    }

    public async Task<IReadOnlyList<VariantListing>> ListAsync(CancellationToken ct)
    {
        // Bộ lọc xoá mềm toàn cục áp cho cả hai bảng ⇒ gói của sản phẩm đã xoá cũng bị loại.
        var rows = await (from v in db.Set<ProductVariant>().AsNoTracking()
                          join p in db.Set<Product>().AsNoTracking() on v.ProductId equals p.Id
                          orderby p.Name, v.SortOrder, v.Name
                          select new { v.Id, v.Sku, ProductName = p.Name, VariantName = v.Name, v.DeliveryType, Active = v.IsActive && p.IsActive })
            .ToListAsync(ct);
        return rows.Select(r => new VariantListing(
            r.Id, r.Sku, r.ProductName, r.VariantName, SnakeCaseEnumConverter<DeliveryType>.ToProvider(r.DeliveryType), r.Active)).ToList();
    }

    public async Task<IReadOnlyDictionary<Guid, VariantProductRef>> GetProductsAsync(IReadOnlyCollection<Guid> variantIds, CancellationToken ct)
    {
        if (variantIds.Count == 0)
        {
            return new Dictionary<Guid, VariantProductRef>();
        }

        Guid[] ids = variantIds.Distinct().ToArray();
        // IgnoreQueryFilters: đơn cũ vẫn phải gom đúng sản phẩm dù gói/sản phẩm đã bị xoá mềm sau đó.
        return await (from v in db.Set<ProductVariant>().IgnoreQueryFilters().AsNoTracking()
                      join p in db.Set<Product>().IgnoreQueryFilters().AsNoTracking() on v.ProductId equals p.Id
                      where ids.Contains(v.Id)
                      select new VariantProductRef(v.Id, p.Id, p.Name))
            .ToDictionaryAsync(r => r.VariantId, ct);
    }
}
