using server.Modules.Catalog.Contracts;
using server.Modules.Inventory.Contracts;

namespace server.Modules.Assistant.Features.Tools;

/// <summary>Nền tảng hợp lệ — khớp <c>Catalog.Domain.Platforms.All</c> (test đối chiếu giữ hai danh sách không lệch nhau).</summary>
internal static class ToolPlatforms
{
    public static readonly string[] All = ["windows", "macos", "linux", "ios", "android", "web"];
}

/// <summary>Tìm sản phẩm theo từ khoá. Giá "từ" là giá gói rẻ nhất đang bán, lấy từ database.</summary>
internal sealed class SearchProductsTool(ICatalogSearch catalog) : IAssistantTool
{
    public const string ToolName = "search_products";
    public const int MaxLimit = 5;
    public const int DefaultLimit = 3;

    public static readonly ToolDefinition Spec = new(
        ToolName,
        "Search the store's products by keywords. Use 1-3 short keywords (a product or brand name, e.g. 'office' or 'kaspersky'), " +
        "not a whole sentence. Returns the cheapest current price per product, in VND. Call it before mentioning any product or price.",
        [
            new ToolParam("query", ToolParamKind.String, "Keywords to search for.", Required: true, Min: 1, Max: 100),
            new ToolParam("category_slug", ToolParamKind.String, "Optional category slug from the catalog summary.", Min: 1, Max: 100),
            new ToolParam("max_price_vnd", ToolParamKind.Integer, "Optional budget: only products with a variant at or below this price.", Min: 0, Max: 10_000_000_000),
            new ToolParam("platform", ToolParamKind.String, "Optional operating system filter.", Enum: ToolPlatforms.All),
            new ToolParam("limit", ToolParamKind.Integer, $"How many products to return (default {DefaultLimit}).", Min: 1, Max: MaxLimit),
        ]);

    public ToolDefinition Definition => Spec;

    public async Task<ToolOutcome> ExecuteAsync(ValidatedInput input, ToolContext context, CancellationToken ct)
    {
        string query = input.String("query")!;
        int limit = (int)(input.Long("limit") ?? DefaultLimit);
        IReadOnlyList<ProductHit> hits = await catalog.SearchAsync(
            new CatalogSearchQuery(query, input.String("category_slug"), input.Long("max_price_vnd"), input.String("platform"), limit), ct);

        if (hits.Count == 0)
        {
            return new ToolOutcome(
                ToolJson.Serialize(new { products = Array.Empty<object>(), note = "No matching products. Try fewer or different keywords, or remove the filters." }),
                IsError: false,
                SummaryJson: ToolJson.Serialize(new { count = 0 }));
        }

        var products = hits.Select(h => new
        {
            h.Slug,
            h.Name,
            h.Brand,
            h.ShortDescription,
            PriceFromVnd = h.PriceFromVnd,
            h.InStock,
            h.VariantCount,
        });
        List<ProductCard> cards = hits.Select(h => new ProductCard(
            h.Slug, h.Name, h.CheapestVariantName, h.PriceFromVnd, h.CompareAtPriceVnd, h.InStock, ProductCard.UrlFor(h.Slug))).ToList();

        return new ToolOutcome(
            ToolJson.Serialize(new { products }),
            IsError: false,
            SummaryJson: ToolJson.Serialize(new { count = hits.Count, slugs = hits.Select(h => h.Slug) }),
            Cards: cards);
    }
}

/// <summary>Chi tiết một sản phẩm và các gói đang bán (giá, thời hạn, số người dùng, còn hàng).</summary>
internal sealed class GetProductTool(ICatalogSearch catalog) : IAssistantTool
{
    public const string ToolName = "get_product";
    private const int MaxFeatures = 8;

    public static readonly ToolDefinition Spec = new(
        ToolName,
        "Get one product by slug with all of its purchasable variants (price in VND, term, seats, stock). " +
        "Use it to answer detailed questions and to quote exact prices.",
        [
            new ToolParam("slug", ToolParamKind.String, "Product slug, as returned by search_products.", Required: true, Min: 1, Max: 150),
        ]);

    public ToolDefinition Definition => Spec;

    public async Task<ToolOutcome> ExecuteAsync(ValidatedInput input, ToolContext context, CancellationToken ct)
    {
        string slug = input.String("slug")!;
        CatalogProductDetail? p = await catalog.GetBySlugAsync(slug, ct);
        if (p is null)
        {
            return ToolOutcome.Error($"Không tìm thấy sản phẩm có slug '{slug}'. Hãy dùng search_products để tìm lại.");
        }

        var result = new
        {
            p.Slug,
            p.Name,
            p.Brand,
            p.ShortDescription,
            p.LicenseType,
            p.Platforms,
            Features = p.Features.Take(MaxFeatures),
            Variants = p.Variants.Select(v => new
            {
                v.VariantId,
                v.Name,
                v.TermMonths,
                v.Seats,
                v.PriceVnd,
                v.CompareAtPriceVnd,
                v.InStock,
            }),
        };

        CatalogVariantDetail? cheapest = p.Variants.OrderBy(v => v.PriceVnd).FirstOrDefault();
        List<ProductCard> cards = cheapest is null
            ? []
            : [new ProductCard(p.Slug, p.Name, cheapest.Name, cheapest.PriceVnd, cheapest.CompareAtPriceVnd, p.Variants.Any(v => v.InStock), ProductCard.UrlFor(p.Slug))];

        return new ToolOutcome(
            ToolJson.Serialize(result),
            IsError: false,
            SummaryJson: ToolJson.Serialize(new { slug = p.Slug, variants = p.Variants.Count }),
            Cards: cards);
    }
}

/// <summary>So sánh 2–4 gói cạnh nhau. Giá theo tháng do SERVER tính — model không tự chia.</summary>
internal sealed class CompareVariantsTool(ICatalogSearch catalog) : IAssistantTool
{
    public const string ToolName = "compare_variants";

    public static readonly ToolDefinition Spec = new(
        ToolName,
        "Compare 2-4 purchasable variants side by side (price in VND, term, seats, price per month computed by the server, stock). " +
        "Use variant_id values returned by get_product.",
        [
            new ToolParam("variant_ids", ToolParamKind.UuidArray, "Variant ids to compare.", Required: true, Min: 2, Max: 4),
        ]);

    public ToolDefinition Definition => Spec;

    public async Task<ToolOutcome> ExecuteAsync(ValidatedInput input, ToolContext context, CancellationToken ct)
    {
        IReadOnlyList<Guid> ids = input.Guids("variant_ids");
        IReadOnlyDictionary<Guid, CatalogVariantDetail> found = await catalog.GetVariantsAsync(ids, ct);
        if (found.Count == 0)
        {
            return ToolOutcome.Error("Không tìm thấy gói nào trong danh sách (id sai hoặc gói đã ngừng bán). Hãy lấy lại variant_id bằng get_product.");
        }

        // Giữ đúng thứ tự model yêu cầu.
        List<CatalogVariantDetail> variants = ids.Where(found.ContainsKey).Select(id => found[id]).ToList();
        var rows = variants.Select(v => new
        {
            v.VariantId,
            v.ProductName,
            v.ProductSlug,
            v.Name,
            v.TermMonths,
            v.Seats,
            v.PriceVnd,
            v.CompareAtPriceVnd,
            // Chỉ tính cho gói có thời hạn; làm tròn đến đồng.
            PricePerMonthVnd = v.TermMonths is > 0 ? (long?)Math.Round((decimal)v.PriceVnd / v.TermMonths.Value, MidpointRounding.AwayFromZero) : null,
            v.InStock,
        });
        Guid[] missing = ids.Where(id => !found.ContainsKey(id)).ToArray();
        List<ProductCard> cards = variants.Select(v => new ProductCard(
            v.ProductSlug, v.ProductName, v.Name, v.PriceVnd, v.CompareAtPriceVnd, v.InStock, ProductCard.UrlFor(v.ProductSlug))).ToList();

        return new ToolOutcome(
            ToolJson.Serialize(new { variants = rows, unavailable_variant_ids = missing.Length == 0 ? null : missing }),
            IsError: false,
            SummaryJson: ToolJson.Serialize(new { requested = ids.Count, found = variants.Count }),
            Cards: cards);
    }
}

/// <summary>
/// Tình trạng còn hàng: <c>in_stock</c> / <c>low</c> / <c>out_of_stock</c> / <c>not_available</c>. Không lộ số tồn thật
/// (đếm có trần <see cref="StockCap"/>).
/// </summary>
internal sealed class CheckStockTool(ICatalogSearch catalog, IStockQuery stock) : IAssistantTool
{
    public const string ToolName = "check_stock";

    /// <summary>Đếm tối đa từng này key; đủ <see cref="StockCap"/> ⇒ "in_stock", ít hơn ⇒ "low".</summary>
    public const int StockCap = 5;

    public static readonly ToolDefinition Spec = new(
        ToolName,
        "Check stock for 1-5 variants. Returns in_stock, low, out_of_stock, or not_available (variant not sold). " +
        "Exact quantities are never shown.",
        [
            new ToolParam("variant_ids", ToolParamKind.UuidArray, "Variant ids to check.", Required: true, Min: 1, Max: 5),
        ]);

    public ToolDefinition Definition => Spec;

    public async Task<ToolOutcome> ExecuteAsync(ValidatedInput input, ToolContext context, CancellationToken ct)
    {
        IReadOnlyList<Guid> ids = input.Guids("variant_ids");
        IReadOnlyDictionary<Guid, CatalogVariantDetail> found = await catalog.GetVariantsAsync(ids, ct);

        Guid[] keyed = found.Values.Where(v => v.DeliveryType == DeliveryTypes.LicenseKey).Select(v => v.VariantId).ToArray();
        IReadOnlyDictionary<Guid, int> counts = await stock.CountAvailableAsync(keyed, StockCap, ct);

        var rows = ids.Select(id =>
        {
            if (!found.TryGetValue(id, out CatalogVariantDetail? v))
            {
                return new { VariantId = id, Status = "not_available" };
            }

            // account/manual không cần kho: luôn bán được (khớp logic báo giá và trang sản phẩm).
            if (v.DeliveryType != DeliveryTypes.LicenseKey)
            {
                return new { VariantId = id, Status = "in_stock" };
            }

            int n = counts.GetValueOrDefault(id);
            return new { VariantId = id, Status = n == 0 ? "out_of_stock" : n < StockCap ? "low" : "in_stock" };
        }).ToList();

        return new ToolOutcome(
            ToolJson.Serialize(new { variants = rows }),
            IsError: false,
            SummaryJson: ToolJson.Serialize(new { requested = ids.Count, found = found.Count }));
    }
}
