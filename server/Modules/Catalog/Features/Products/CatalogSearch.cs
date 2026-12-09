using System.Text;
using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Catalog.Contracts;
using server.Modules.Catalog.Domain;
using server.Modules.Inventory.Contracts;
using server.Shared.Text;

namespace server.Modules.Catalog.Features.Products;

/// <summary>
/// <see cref="ICatalogSearch"/> (AI-1a): dùng lại truy vấn của trang danh sách/chi tiết, không viết quy tắc "đang bán" thứ hai.
/// Mọi phương thức chỉ đọc.
/// </summary>
internal sealed class CatalogSearch(AppDbContext db, ListProductsHandler list, IStockQuery stock) : ICatalogSearch
{
    /// <summary>Số sản phẩm tối đa đưa vào tóm tắt prompt; quá số này thì cắt bớt (kèm ghi chú) để prompt không phình ra.</summary>
    internal const int PromptSummaryMaxProducts = 300;

    public async Task<IReadOnlyList<ProductHit>> SearchAsync(CatalogSearchQuery query, CancellationToken ct)
    {
        // Từ khoá chỉ có dấu câu → không có gì để tìm (ListProductsHandler sẽ trả "mới nhất" nếu Q rỗng — không muốn thế).
        if (SearchText.ToTsQuery(query.Query) is null)
        {
            return [];
        }

        var request = new ListProductsQuery
        {
            Q = query.Query,
            Category = query.CategorySlug,
            Platform = query.Platform,
            MaxPrice = query.MaxPriceVnd,
            Sort = "relevance",
            Page = 1,
            PageSize = Math.Clamp(query.Limit, 1, 20),
        };

        var result = await list.HandleAsync(request, ct);
        if (!result.IsSuccess || result.Value.Items.Count == 0)
        {
            return [];
        }

        IReadOnlyList<ProductListItem> items = result.Value.Items;
        Guid[] productIds = items.Select(i => i.Id).ToArray();

        // "Còn hàng" ở mức sản phẩm: có ít nhất một gói bán được ngay (một truy vấn kho cho cả trang).
        var variants = await db.Set<ProductVariant>().AsNoTracking()
            .Where(v => v.IsActive && productIds.Contains(v.ProductId))
            .Select(v => new { v.Id, v.ProductId, v.DeliveryType })
            .ToListAsync(ct);
        Guid[] keyed = variants.Where(v => v.DeliveryType == DeliveryType.LicenseKey).Select(v => v.Id).ToArray();
        IReadOnlyDictionary<Guid, int> available = await stock.CountAvailableAsync(keyed, 1, ct);
        HashSet<Guid> productsInStock = variants
            .Where(v => v.DeliveryType != DeliveryType.LicenseKey || available.ContainsKey(v.Id))
            .Select(v => v.ProductId)
            .ToHashSet();

        return items.Select(i => new ProductHit(
                i.Slug, i.Name, i.Brand, i.ShortDescription, i.Category.Slug,
                i.MinPriceVnd, i.CompareAtPriceVnd, i.VariantName, i.VariantCount,
                productsInStock.Contains(i.Id)))
            .ToList();
    }

    public async Task<CatalogProductDetail?> GetBySlugAsync(string slug, CancellationToken ct)
    {
        var product = await ProductListing.Listed(db)
            .Where(p => p.Slug == slug)
            .Select(p => new
            {
                p.Slug, p.Name, p.Brand, p.ShortDescription, p.LicenseType, p.Platforms, p.Features,
                Variants = p.Variants.Where(v => v.IsActive)
                    .OrderBy(v => v.SortOrder).ThenBy(v => v.PriceVnd)
                    .Select(v => new { v.Id, v.Name, v.TermMonths, v.Seats, v.PriceVnd, v.CompareAtPriceVnd, v.DeliveryType })
                    .ToList(),
            })
            .AsSplitQuery()
            .SingleOrDefaultAsync(ct);
        if (product is null)
        {
            return null;
        }

        Guid[] keyed = product.Variants.Where(v => v.DeliveryType == DeliveryType.LicenseKey).Select(v => v.Id).ToArray();
        IReadOnlyDictionary<Guid, int> available = await stock.CountAvailableAsync(keyed, 1, ct);

        return new CatalogProductDetail(
            product.Slug, product.Name, product.Brand, product.ShortDescription,
            SnakeCaseEnumConverter<LicenseType>.ToProvider(product.LicenseType),
            product.Platforms, product.Features,
            product.Variants.Select(v => new CatalogVariantDetail(
                    v.Id, product.Slug, product.Name, v.Name, v.TermMonths, v.Seats, v.PriceVnd, v.CompareAtPriceVnd,
                    SnakeCaseEnumConverter<DeliveryType>.ToProvider(v.DeliveryType),
                    v.DeliveryType != DeliveryType.LicenseKey || available.ContainsKey(v.Id)))
                .ToList());
    }

    public async Task<IReadOnlyDictionary<Guid, CatalogVariantDetail>> GetVariantsAsync(IReadOnlyCollection<Guid> variantIds, CancellationToken ct)
    {
        if (variantIds.Count == 0)
        {
            return new Dictionary<Guid, CatalogVariantDetail>();
        }

        Guid[] ids = variantIds.Distinct().ToArray();
        var rows = await ProductListing.Listed(db)
            .SelectMany(p => p.Variants
                .Where(v => v.IsActive && ids.Contains(v.Id))
                .Select(v => new
                {
                    v.Id, ProductSlug = p.Slug, ProductName = p.Name, v.Name, v.TermMonths, v.Seats,
                    v.PriceVnd, v.CompareAtPriceVnd, v.DeliveryType,
                }))
            .ToListAsync(ct);

        Guid[] keyed = rows.Where(r => r.DeliveryType == DeliveryType.LicenseKey).Select(r => r.Id).ToArray();
        IReadOnlyDictionary<Guid, int> available = await stock.CountAvailableAsync(keyed, 1, ct);

        return rows.ToDictionary(
            r => r.Id,
            r => new CatalogVariantDetail(
                r.Id, r.ProductSlug, r.ProductName, r.Name, r.TermMonths, r.Seats, r.PriceVnd, r.CompareAtPriceVnd,
                SnakeCaseEnumConverter<DeliveryType>.ToProvider(r.DeliveryType),
                r.DeliveryType != DeliveryType.LicenseKey || available.ContainsKey(r.Id)));
    }

    public async Task<string> BuildPromptSummaryAsync(CancellationToken ct)
    {
        // Không lấy giá/tồn kho — chỉ tên, slug, hãng. Sắp theo slug (so sánh thứ tự ký tự) để cùng dữ liệu ⇒ cùng văn bản.
        var rows = await ProductListing.Listed(db)
            .Select(p => new { p.Slug, p.Name, p.Brand, CategorySlug = p.Category!.Slug, CategoryName = p.Category.Name })
            .ToListAsync(ct);

        var sb = new StringBuilder();
        sb.AppendLine("Danh mục và sản phẩm đang bán (chỉ tên; giá và tồn kho phải tra bằng tool):");
        foreach (var group in rows.OrderBy(r => r.CategorySlug, StringComparer.Ordinal)
                     .GroupBy(r => new { r.CategorySlug, r.CategoryName })
                     .Take(PromptSummaryMaxProducts))
        {
            sb.Append("- ").Append(group.Key.CategoryName).Append(" (category_slug: ").Append(group.Key.CategorySlug).AppendLine(")");
        }

        int shown = 0;
        foreach (var r in rows.OrderBy(r => r.CategorySlug, StringComparer.Ordinal).ThenBy(r => r.Slug, StringComparer.Ordinal))
        {
            if (shown++ >= PromptSummaryMaxProducts)
            {
                sb.AppendLine($"(… và {rows.Count - PromptSummaryMaxProducts} sản phẩm khác — dùng search_products để tìm.)");
                break;
            }

            sb.Append("  · ").Append(r.Name).Append(" [").Append(r.Slug).Append(", ").Append(r.CategorySlug).Append(']');
            if (!string.IsNullOrWhiteSpace(r.Brand))
            {
                sb.Append(" — ").Append(r.Brand);
            }

            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }
}
