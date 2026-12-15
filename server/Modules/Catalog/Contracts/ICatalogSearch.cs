namespace server.Modules.Catalog.Contracts;

/// <summary>
/// Tra cứu sản phẩm đang bán cho module khác (Assistant: <c>search_products</c>, <c>get_product</c>,
/// <c>compare_variants</c>, tóm tắt catalog cho system prompt — ADR-016). Dùng chung điều kiện "đang bán"
/// với API công khai, không lộ sản phẩm ẩn/đã xoá.
/// </summary>
public interface ICatalogSearch
{
    Task<IReadOnlyList<CatalogProductHit>> SearchAsync(CatalogSearchQuery query, CancellationToken ct);

    Task<CatalogProductDetail?> GetBySlugAsync(string slug, CancellationToken ct);

    /// <summary>Thông tin chi tiết các gói đang bán theo danh sách ID (dùng cho so sánh gói).</summary>
    Task<IReadOnlyList<CatalogVariantInfo>> GetVariantsByIdsAsync(IReadOnlyCollection<Guid> variantIds, CancellationToken ct);

    /// <summary>Tóm tắt danh mục và tên sản phẩm đang bán — KHÔNG kèm giá, KHÔNG kèm tồn kho (dùng cho system prompt).</summary>
    Task<string> BuildPromptSummaryAsync(CancellationToken ct);
}

public sealed record CatalogSearchQuery(
    string Query,
    string? CategorySlug = null,
    long? MaxPriceVnd = null,
    string? Platform = null,
    int Limit = 5);

public sealed record CatalogProductHit(
    string Slug,
    string Name,
    string? Brand,
    string? ShortDescription,
    long PriceFromVnd,
    long? CompareAtPriceVnd,
    string? DefaultVariantName,
    bool InStock);

public sealed record CatalogProductVariant(
    Guid VariantId,
    string Name,
    int? TermMonths,
    int Seats,
    string DeliveryType,
    long PriceVnd,
    long? CompareAtPriceVnd,
    bool InStock);

public sealed record CatalogProductDetail(
    string Slug,
    string Name,
    string? Brand,
    string? ShortDescription,
    string LicenseType,
    IReadOnlyList<string> Platforms,
    IReadOnlyList<string> Features,
    IReadOnlyList<CatalogProductVariant> Variants);

public sealed record CatalogVariantInfo(
    Guid VariantId,
    string ProductSlug,
    string ProductName,
    string VariantName,
    string LicenseType,
    string DeliveryType,
    int? TermMonths,
    int Seats,
    long PriceVnd,
    long? CompareAtPriceVnd,
    bool InStock);
