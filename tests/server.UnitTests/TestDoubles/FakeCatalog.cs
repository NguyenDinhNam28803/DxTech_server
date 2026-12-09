using server.Modules.Catalog.Contracts;
using server.Modules.Inventory.Contracts;

namespace server.UnitTests.TestDoubles;

/// <summary>Catalog + kho giả cho test tool (không đụng database).</summary>
internal sealed class FakeCatalog : ICatalogSearch, IStockQuery
{
    public List<ProductHit> Hits { get; } = [];
    public Dictionary<string, CatalogProductDetail> Products { get; } = [];
    public Dictionary<Guid, CatalogVariantDetail> Variants { get; } = [];
    public Dictionary<Guid, int> Stock { get; } = [];
    public CatalogSearchQuery? LastQuery { get; private set; }
    public string Summary { get; set; } = "Danh mục: Phần mềm văn phòng (office-365)";
    public int SummaryCalls { get; private set; }

    public Task<IReadOnlyList<ProductHit>> SearchAsync(CatalogSearchQuery query, CancellationToken ct)
    {
        LastQuery = query;
        return Task.FromResult<IReadOnlyList<ProductHit>>(Hits.Take(query.Limit).ToList());
    }

    public Task<CatalogProductDetail?> GetBySlugAsync(string slug, CancellationToken ct)
        => Task.FromResult(Products.GetValueOrDefault(slug));

    public Task<IReadOnlyDictionary<Guid, CatalogVariantDetail>> GetVariantsAsync(IReadOnlyCollection<Guid> variantIds, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<Guid, CatalogVariantDetail>>(
            variantIds.Where(Variants.ContainsKey).ToDictionary(id => id, id => Variants[id]));

    public Task<string> BuildPromptSummaryAsync(CancellationToken ct)
    {
        SummaryCalls++;
        return Task.FromResult(Summary);
    }

    public Task<IReadOnlyDictionary<Guid, int>> CountAvailableAsync(IReadOnlyCollection<Guid> variantIds, int cap, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<Guid, int>>(
            variantIds.Where(Stock.ContainsKey).ToDictionary(id => id, id => Math.Min(Stock[id], cap)));

    public static CatalogVariantDetail Variant(Guid? id = null, string slug = "office-365", long price = 1_200_000, int? term = 12,
        string delivery = DeliveryTypes.LicenseKey, bool inStock = true)
        => new(id ?? Guid.NewGuid(), slug, "Office 365", "12 tháng · 1 người", term, 1, price, null, delivery, inStock);
}
