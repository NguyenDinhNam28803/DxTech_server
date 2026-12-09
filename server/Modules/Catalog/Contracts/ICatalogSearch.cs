namespace server.Modules.Catalog.Contracts;

/// <summary>
/// Tìm và đọc sản phẩm đang bán cho module khác (Assistant, AI-1a — ADR-016). Chỉ ĐỌC; dùng đúng quy tắc "đang bán" của trang
/// sản phẩm (<c>ProductListing.Listed</c>): sản phẩm và danh mục bật, chưa xoá mềm, có ít nhất một gói đang bán.
/// Giá và tồn kho luôn lấy từ database tại thời điểm gọi — không từ bộ nhớ đệm.
/// </summary>
public interface ICatalogSearch
{
    /// <summary>Tìm theo từ khoá (không phân biệt dấu/hoa thường) và bộ lọc. Trả tối đa <see cref="CatalogSearchQuery.Limit"/> sản phẩm.</summary>
    Task<IReadOnlyList<ProductHit>> SearchAsync(CatalogSearchQuery query, CancellationToken ct);

    /// <summary>Chi tiết một sản phẩm kèm các gói đang bán; <c>null</c> nếu không có hoặc đang ẩn.</summary>
    Task<CatalogProductDetail?> GetBySlugAsync(string slug, CancellationToken ct);

    /// <summary>
    /// Các gói đang bán theo id (id không tồn tại / đang ẩn không có trong kết quả). Cùng điều kiện với
    /// <see cref="IVariantPricing"/> nhưng kèm thời hạn, số người dùng và tình trạng còn hàng — để so sánh gói.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, CatalogVariantDetail>> GetVariantsAsync(IReadOnlyCollection<Guid> variantIds, CancellationToken ct);

    /// <summary>
    /// Văn bản tóm tắt danh mục và tên sản phẩm cho system prompt. <b>Không chứa giá và tồn kho</b> (chúng đổi liên tục và
    /// làm hỏng cache tiền tố; giá chỉ được lấy qua tool). Thứ tự ổn định ⇒ cùng dữ liệu cho ra cùng văn bản.
    /// </summary>
    Task<string> BuildPromptSummaryAsync(CancellationToken ct);
}

/// <param name="Query">Từ khoá, tối đa 100 ký tự (người gọi kiểm tra).</param>
/// <param name="CategorySlug">Gồm cả danh mục con cháu.</param>
/// <param name="MaxPriceVnd">Có ít nhất một gói đang bán không đắt hơn mức này.</param>
/// <param name="Platform">windows | macos | linux | ios | android | web.</param>
/// <param name="Limit">1–20.</param>
public sealed record CatalogSearchQuery(string Query, string? CategorySlug, long? MaxPriceVnd, string? Platform, int Limit);

/// <summary>Kết quả tìm kiếm. <paramref name="PriceFromVnd"/> là gói rẻ nhất đang bán; <paramref name="InStock"/> đúng nếu có gói bán được ngay.</summary>
public sealed record ProductHit(
    string Slug,
    string Name,
    string? Brand,
    string? ShortDescription,
    string CategorySlug,
    long PriceFromVnd,
    long? CompareAtPriceVnd,
    string CheapestVariantName,
    int VariantCount,
    bool InStock);

/// <param name="LicenseType">perpetual | subscription | service.</param>
public sealed record CatalogProductDetail(
    string Slug,
    string Name,
    string? Brand,
    string? ShortDescription,
    string LicenseType,
    IReadOnlyList<string> Platforms,
    IReadOnlyList<string> Features,
    IReadOnlyList<CatalogVariantDetail> Variants);

/// <param name="TermMonths">null = vĩnh viễn.</param>
/// <param name="DeliveryType">license_key | account | manual (xem <see cref="DeliveryTypes"/>).</param>
/// <param name="InStock">license_key: còn ít nhất một key; account/manual: luôn đúng.</param>
public sealed record CatalogVariantDetail(
    Guid VariantId,
    string ProductSlug,
    string ProductName,
    string Name,
    int? TermMonths,
    int Seats,
    long PriceVnd,
    long? CompareAtPriceVnd,
    string DeliveryType,
    bool InStock);
