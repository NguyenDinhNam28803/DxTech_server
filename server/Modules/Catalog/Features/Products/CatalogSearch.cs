using System.Text;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Catalog.Contracts;
using server.Modules.Catalog.Domain;
using server.Modules.Catalog.Persistence;
using server.Modules.Inventory.Contracts;
using server.Shared.Text;

namespace server.Modules.Catalog.Features.Products;

/// <summary>
/// Triển khai <see cref="ICatalogSearch"/> dùng lại truy vấn công khai (<see cref="ProductListing"/>,
/// <c>search_vector</c>, <c>catalog.f_unaccent</c>) và kiểm tra tồn kho qua <see cref="IStockQuery"/>.
/// </summary>
internal sealed class CatalogSearch(AppDbContext db, IStockQuery stock) : ICatalogSearch
{
    public async Task<IReadOnlyList<CatalogProductHit>> SearchAsync(CatalogSearchQuery query, CancellationToken ct)
    {
        int limit = Math.Clamp(query.Limit, 1, 10);
        IQueryable<Product> products = ProductListing.Listed(db);

        if (query.CategorySlug is { Length: > 0 } categorySlug)
        {
            List<Guid> categoryIds = await ProductListing.CategoryWithDescendantsAsync(db, categorySlug, ct);
            if (categoryIds.Count == 0)
            {
                return [];
            }

            products = products.Where(p => categoryIds.Contains(p.CategoryId));
        }

        if (query.Platform is { Length: > 0 } platform)
        {
            products = products.Where(p => p.Platforms.Contains(platform));
        }

        if (query.MaxPriceVnd is long maxPrice)
        {
            products = products.Where(p => p.Variants.Any(v => v.IsActive && v.PriceVnd <= maxPrice));
        }

        string? tsQuery = SearchText.ToTsQuery(query.Query);
        IOrderedQueryable<Product> ordered;
        if (tsQuery is not null)
        {
            products = products.Where(p => EF.Property<NpgsqlTsVector>(p, ProductConfiguration.SearchVector)
                .Matches(EF.Functions.ToTsQuery("simple", CatalogDbFunctions.Unaccent(tsQuery))));

            ordered = products
                .OrderByDescending(p => EF.Property<NpgsqlTsVector>(p, ProductConfiguration.SearchVector)
                    .Rank(EF.Functions.ToTsQuery("simple", CatalogDbFunctions.Unaccent(tsQuery))))
                .ThenBy(p => p.Id);
        }
        else
        {
            ordered = products.OrderBy(p => p.Variants.Where(v => v.IsActive).Min(v => v.PriceVnd)).ThenBy(p => p.Id);
        }

        var rows = await ordered
            .Take(limit)
            .Select(p => new
            {
                p.Slug,
                p.Name,
                p.Brand,
                p.ShortDescription,
                Variants = p.Variants
                    .Where(v => v.IsActive)
                    .OrderBy(v => v.PriceVnd).ThenBy(v => v.SortOrder)
                    .Select(v => new { v.Id, v.Name, v.PriceVnd, v.CompareAtPriceVnd, v.DeliveryType })
                    .ToList(),
            })
            .AsSplitQuery()
            .ToListAsync(ct);

        if (rows.Count == 0)
        {
            return [];
        }

        Guid[] keyedVariantIds = rows
            .SelectMany(r => r.Variants)
            .Where(v => v.DeliveryType == DeliveryType.LicenseKey)
            .Select(v => v.Id)
            .Distinct()
            .ToArray();

        IReadOnlyDictionary<Guid, int> available = keyedVariantIds.Length > 0
            ? await stock.CountAvailableAsync(keyedVariantIds, 1, ct)
            : new Dictionary<Guid, int>();

        var result = new List<CatalogProductHit>(rows.Count);
        foreach (var r in rows)
        {
            if (r.Variants.Count == 0)
            {
                continue;
            }

            var cheapest = r.Variants[0];
            bool inStock = r.Variants.Any(v =>
                v.DeliveryType != DeliveryType.LicenseKey || available.ContainsKey(v.Id));

            result.Add(new CatalogProductHit(
                r.Slug,
                r.Name,
                r.Brand,
                r.ShortDescription,
                cheapest.PriceVnd,
                cheapest.CompareAtPriceVnd,
                cheapest.Name,
                inStock));
        }

        return result;
    }

    public async Task<CatalogProductDetail?> GetBySlugAsync(string slug, CancellationToken ct)
    {
        var product = await ProductListing.Listed(db)
            .Where(p => p.Slug == slug)
            .Select(p => new
            {
                p.Slug,
                p.Name,
                p.Brand,
                p.ShortDescription,
                p.LicenseType,
                p.Platforms,
                p.Features,
                Variants = p.Variants
                    .Where(v => v.IsActive)
                    .OrderBy(v => v.SortOrder).ThenBy(v => v.PriceVnd)
                    .Select(v => new
                    {
                        v.Id,
                        v.Name,
                        v.TermMonths,
                        v.Seats,
                        v.DeliveryType,
                        v.PriceVnd,
                        v.CompareAtPriceVnd,
                    })
                    .ToList(),
            })
            .AsSplitQuery()
            .SingleOrDefaultAsync(ct);

        if (product is null)
        {
            return null;
        }

        Guid[] keyed = product.Variants
            .Where(v => v.DeliveryType == DeliveryType.LicenseKey)
            .Select(v => v.Id)
            .ToArray();

        IReadOnlyDictionary<Guid, int> available = keyed.Length > 0
            ? await stock.CountAvailableAsync(keyed, 1, ct)
            : new Dictionary<Guid, int>();

        return new CatalogProductDetail(
            product.Slug,
            product.Name,
            product.Brand,
            product.ShortDescription,
            SnakeCaseEnumConverter<LicenseType>.ToProvider(product.LicenseType),
            product.Platforms,
            product.Features,
            product.Variants.Select(v => new CatalogProductVariant(
                v.Id,
                v.Name,
                v.TermMonths,
                v.Seats,
                SnakeCaseEnumConverter<DeliveryType>.ToProvider(v.DeliveryType),
                v.PriceVnd,
                v.CompareAtPriceVnd,
                v.DeliveryType != DeliveryType.LicenseKey || available.ContainsKey(v.Id))).ToList());
    }

    public async Task<IReadOnlyList<CatalogVariantInfo>> GetVariantsByIdsAsync(
        IReadOnlyCollection<Guid> variantIds, CancellationToken ct)
    {
        if (variantIds.Count == 0)
        {
            return [];
        }

        Guid[] distinct = variantIds.Distinct().ToArray();

        var rows = await db.Set<ProductVariant>()
            .AsNoTracking()
            .Where(v => distinct.Contains(v.Id)
                && v.IsActive
                && v.Product!.IsActive
                && v.Product.Category!.IsActive)
            .Select(v => new
            {
                v.Id,
                ProductSlug = v.Product!.Slug,
                ProductName = v.Product.Name,
                VariantName = v.Name,
                v.Product.LicenseType,
                v.DeliveryType,
                v.TermMonths,
                v.Seats,
                v.PriceVnd,
                v.CompareAtPriceVnd,
            })
            .ToListAsync(ct);

        if (rows.Count == 0)
        {
            return [];
        }

        Guid[] keyed = rows
            .Where(r => r.DeliveryType == DeliveryType.LicenseKey)
            .Select(r => r.Id)
            .ToArray();

        IReadOnlyDictionary<Guid, int> available = keyed.Length > 0
            ? await stock.CountAvailableAsync(keyed, 1, ct)
            : new Dictionary<Guid, int>();

        Dictionary<Guid, CatalogVariantInfo> byId = rows.ToDictionary(
            r => r.Id,
            r => new CatalogVariantInfo(
                r.Id,
                r.ProductSlug,
                r.ProductName,
                r.VariantName,
                SnakeCaseEnumConverter<LicenseType>.ToProvider(r.LicenseType),
                SnakeCaseEnumConverter<DeliveryType>.ToProvider(r.DeliveryType),
                r.TermMonths,
                r.Seats,
                r.PriceVnd,
                r.CompareAtPriceVnd,
                r.DeliveryType != DeliveryType.LicenseKey || available.ContainsKey(r.Id)));

        // Giữ đúng thứ tự caller yêu cầu.
        return distinct.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }

    public async Task<string> BuildPromptSummaryAsync(CancellationToken ct)
    {
        var items = await ProductListing.Listed(db)
            .OrderBy(p => p.Category!.SortOrder).ThenBy(p => p.Category!.Name).ThenBy(p => p.Name)
            .Select(p => new
            {
                CategorySlug = p.Category!.Slug,
                CategoryName = p.Category.Name,
                p.Slug,
                p.Name,
            })
            .ToListAsync(ct);

        if (items.Count == 0)
        {
            return "Hiện chưa có sản phẩm nào đang bán trong danh mục.";
        }

        var sb = new StringBuilder();
        sb.AppendLine("Danh mục sản phẩm đang bán tại DXTechs (chỉ dùng để định hướng; KHÔNG có giá — luôn gọi tool để lấy giá và tồn kho):");
        foreach (var group in items.GroupBy(i => (i.CategorySlug, i.CategoryName)))
        {
            sb.Append("- ").Append(group.Key.CategoryName)
              .Append(" (").Append(group.Key.CategorySlug).Append("): ");
            sb.AppendLine(string.Join(", ", group.Select(p => $"{p.Name} [{p.Slug}]")));
        }

        return sb.ToString().TrimEnd();
    }
}
