using System.Text.RegularExpressions;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Catalog.Domain;

namespace server.Modules.Catalog.Features.Admin;

// ---------- Đầu vào (PR-24, thiết kế mục B3) ----------

/// <param name="Slug">Chỉ dùng khi tạo; để trống ⇒ sinh từ tên. Khi sửa: gửi khác slug hiện tại ⇒ 400 (slug không đổi được).</param>
/// <param name="Version">Bắt buộc khi sửa: <c>version</c> đọc được lúc mở form ⇒ người lưu sau nhận 409.</param>
public sealed record ProductInput(
    Guid? CategoryId, string? Slug, string? Name, string? ShortDescription, string? Description, string? Brand,
    string? LicenseType, IReadOnlyList<string>? Platforms, IReadOnlyList<string>? Features, string? ImageUrl, string? Badge,
    uint? Version = null);

/// <param name="ConfirmLargeChange">Bắt buộc khi giá đổi quá 50 % trong một lần (chống gõ thừa/thiếu một số 0).</param>
public sealed record VariantInput(
    string? Sku, string? Name, int? TermMonths, int? Seats, long? PriceVnd, long? CompareAtPriceVnd, string? DeliveryType,
    int? SortOrder, uint? Version = null, bool ConfirmLargeChange = false);

// ---------- Kết quả ----------

/// <param name="AvailableKeys">Tổng key <c>available</c> của mọi gói (tối đa <see cref="CatalogRules.StockCap"/> mỗi gói).</param>
public sealed record AdminProductRow(
    Guid Id, string Slug, string Name, Guid CategoryId, string CategoryName, string? Brand, bool IsActive,
    int VariantCount, int ActiveVariantCount, long? MinPriceVnd, long? MaxPriceVnd, int AvailableKeys, DateTimeOffset UpdatedAt);

public sealed record AdminVariantView(
    Guid Id, string Sku, string Name, int? TermMonths, int Seats, long PriceVnd, long? CompareAtPriceVnd, string DeliveryType,
    bool IsDefault, int SortOrder, bool IsActive, int AvailableKeys, uint Version, DateTimeOffset UpdatedAt);

/// <param name="Version">Gửi lại khi sửa sản phẩm (PUT).</param>
public sealed record AdminProductDetail(
    Guid Id, string Slug, string Name, Guid CategoryId, string? ShortDescription, string? Description, string? Brand,
    string LicenseType, IReadOnlyList<string> Platforms, IReadOnlyList<string> Features, string? ImageUrl, string? Badge,
    bool IsActive, uint Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<AdminVariantView> Variants);

public sealed record AdminCategoryOption(Guid Id, Guid? ParentId, string Slug, string Name, bool IsActive);

/// <summary>Bộ lọc danh sách sản phẩm của admin.</summary>
public sealed record AdminProductQuery(string? Q, Guid? CategoryId, bool? Active);

// ---------- Luật kiểm tra (thuần, không đụng DB — unit test trực tiếp) ----------

/// <summary>Giá trị đã kiểm tra và chuẩn hoá của <see cref="ProductInput"/>.</summary>
internal sealed record ProductValues(
    Guid CategoryId, string Name, string? ShortDescription, string? Description, string? Brand, LicenseType LicenseType,
    List<string> Platforms, List<string> Features, string? ImageUrl, string? Badge);

/// <summary>Giá trị đã kiểm tra và chuẩn hoá của <see cref="VariantInput"/>.</summary>
internal sealed record VariantValues(
    string Sku, string Name, int? TermMonths, int Seats, long PriceVnd, long? CompareAtPriceVnd, DeliveryType DeliveryType, int SortOrder);

internal static partial class CatalogRules
{
    public const long MinPriceVnd = 1_000;
    public const long MaxPriceVnd = 1_000_000_000;
    public const int MaxTermMonths = 120;
    public const int MaxSeats = 10_000;
    public const int MaxSortOrder = 10_000;
    public const int ShortDescriptionMax = 500;
    public const int DescriptionMax = 20_000;
    public const int BrandMax = 100;
    public const int BadgeMax = 40;
    public const int MaxFeatures = 30;
    public const int FeatureMax = 200;
    public const int VariantNameMax = 200;

    /// <summary>Trần đếm key mỗi gói trong trang admin (đủ để biết "còn nhiều", không quét hết kho).</summary>
    public const int StockCap = 10_000;

    [GeneratedRegex("^[A-Z0-9][A-Z0-9-]{2,39}$")]
    public static partial Regex SkuPattern();

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    public static partial Regex SlugPattern();

    /// <summary>
    /// Ảnh chỉ là đường dẫn nội bộ: <c>/media/…</c> (thư viện ảnh của Content) hoặc <c>/products/…</c> (ảnh tĩnh của web,
    /// dữ liệu mẫu đang dùng). Không nhận URL ngoài (ảnh theo dõi, nội dung đổi sau khi duyệt).
    /// </summary>
    [GeneratedRegex("^/(media|products)/[A-Za-z0-9][A-Za-z0-9_-]*(\\.[A-Za-z0-9]+)?$")]
    public static partial Regex ImagePattern();

    public static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    public static ProductValues? ValidateProduct(ProductInput input, Dictionary<string, string[]> errors)
    {
        string? name = Clean(input.Name);
        if (name is null || name.Length > Product.NameMaxLength)
        {
            errors["name"] = [$"Tên 1–{Product.NameMaxLength} ký tự."];
        }

        if (input.CategoryId is null || input.CategoryId == Guid.Empty)
        {
            errors["categoryId"] = ["Chọn danh mục."];
        }

        string? shortDescription = Clean(input.ShortDescription);
        if (shortDescription is { Length: > ShortDescriptionMax })
        {
            errors["shortDescription"] = [$"Tối đa {ShortDescriptionMax} ký tự."];
        }

        string? description = Clean(input.Description);
        if (description is { Length: > DescriptionMax })
        {
            errors["description"] = [$"Tối đa {DescriptionMax} ký tự."];
        }

        string? brand = Clean(input.Brand);
        if (brand is { Length: > BrandMax })
        {
            errors["brand"] = [$"Tối đa {BrandMax} ký tự."];
        }

        string? badge = Clean(input.Badge);
        if (badge is { Length: > BadgeMax })
        {
            errors["badge"] = [$"Tối đa {BadgeMax} ký tự."];
        }

        LicenseType licenseType = default;
        if (!TryParse(input.LicenseType, out licenseType))
        {
            errors["licenseType"] = [$"Dùng một trong: {Names<LicenseType>()}."];
        }

        List<string> platforms = (input.Platforms ?? []).Select(p => p?.Trim().ToLowerInvariant() ?? "").Distinct().ToList();
        if (platforms.Any(p => !Domain.Platforms.All.Contains(p)))
        {
            errors["platforms"] = [$"Chỉ nhận: {string.Join(", ", Domain.Platforms.All)}."];
        }

        List<string> features = (input.Features ?? []).Select(Clean).OfType<string>().ToList();
        if (features.Count > MaxFeatures || features.Any(f => f.Length > FeatureMax))
        {
            errors["features"] = [$"Tối đa {MaxFeatures} tính năng, mỗi dòng ≤ {FeatureMax} ký tự."];
        }

        string? imageUrl = Clean(input.ImageUrl);
        if (imageUrl is not null && (imageUrl.Length > 300 || !ImagePattern().IsMatch(imageUrl)))
        {
            errors["imageUrl"] = ["Chọn ảnh từ thư viện ảnh (/media/…) — không nhận đường dẫn ngoài."];
        }

        return errors.Count > 0
            ? null
            : new ProductValues(input.CategoryId!.Value, name!, shortDescription, description, brand, licenseType,
                platforms, features, imageUrl, badge);
    }

    /// <summary>Slug khi tạo: lấy slug gửi lên, hoặc sinh từ tên.</summary>
    public static string? ValidateSlug(string? requested, string name, Dictionary<string, string[]> errors)
    {
        string slug = Clean(requested)?.ToLowerInvariant() ?? Shared.Text.Slug.From(name);
        if (slug.Length is 0 or > Shared.Text.Slug.MaxLength || !SlugPattern().IsMatch(slug))
        {
            errors["slug"] = ["Slug chỉ gồm chữ thường không dấu, số, gạch ngang (tối đa 100 ký tự)."];
            return null;
        }

        return slug;
    }

    /// <param name="currentSku">SKU hiện tại khi sửa: không đổi thì không kiểm tra lại định dạng (dữ liệu cũ có thể theo luật cũ).</param>
    public static VariantValues? ValidateVariant(VariantInput input, string? currentSku, Dictionary<string, string[]> errors)
    {
        string? sku = Clean(input.Sku)?.ToUpperInvariant();
        bool skuUnchanged = currentSku is not null && string.Equals(sku, currentSku, StringComparison.OrdinalIgnoreCase);
        if (skuUnchanged)
        {
            sku = currentSku;
        }
        else if (sku is null || !SkuPattern().IsMatch(sku))
        {
            errors["sku"] = ["SKU 3–40 ký tự: chữ in hoa, số, gạch ngang (ví dụ M365-FAMILY-12M)."];
        }

        string? name = Clean(input.Name);
        if (name is null || name.Length > VariantNameMax)
        {
            errors["name"] = [$"Tên gói 1–{VariantNameMax} ký tự."];
        }

        if (input.TermMonths is { } term && term is < 1 or > MaxTermMonths)
        {
            errors["termMonths"] = [$"Thời hạn 1–{MaxTermMonths} tháng, để trống nếu vĩnh viễn."];
        }

        int seats = input.Seats ?? 1;
        if (seats is < 1 or > MaxSeats)
        {
            errors["seats"] = [$"Số người dùng 1–{MaxSeats}."];
        }

        if (input.PriceVnd is not { } price || price is < MinPriceVnd or > MaxPriceVnd)
        {
            errors["priceVnd"] = ["Giá từ 1.000 đến 1.000.000.000 ₫, số nguyên."];
        }
        else if (input.CompareAtPriceVnd is { } compare && (compare <= price || compare > MaxPriceVnd))
        {
            errors["compareAtPriceVnd"] = ["Giá gạch ngang phải lớn hơn giá bán (hoặc để trống)."];
        }

        DeliveryType delivery = default;
        if (!TryParse(input.DeliveryType, out delivery))
        {
            errors["deliveryType"] = [$"Dùng một trong: {Names<DeliveryType>()}."];
        }

        int sortOrder = input.SortOrder ?? 0;
        if (sortOrder is < 0 or > MaxSortOrder)
        {
            errors["sortOrder"] = [$"Thứ tự 0–{MaxSortOrder}."];
        }

        return errors.Count > 0
            ? null
            : new VariantValues(sku!, name!, input.TermMonths, seats, input.PriceVnd!.Value, input.CompareAtPriceVnd, delivery, sortOrder);
    }

    /// <summary>Đổi giá quá 50 % một lần (tăng &gt; 1,5 lần hoặc giảm còn &lt; một nửa) — cần xác nhận.</summary>
    public static bool IsLargePriceChange(long oldPrice, long newPrice)
        => oldPrice > 0 && (newPrice * 2 > oldPrice * 3 || newPrice * 2 < oldPrice);

    public static bool TryParse<T>(string? value, out T result) where T : struct, Enum
    {
        foreach (T v in Enum.GetValues<T>())
        {
            if (string.Equals(SnakeCaseEnumConverter<T>.ToProvider(v), value?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                result = v;
                return true;
            }
        }

        result = default;
        return false;
    }

    public static string Name<T>(T value) where T : struct, Enum => SnakeCaseEnumConverter<T>.ToProvider(value);

    private static string Names<T>() where T : struct, Enum => string.Join(" | ", Enum.GetValues<T>().Select(Name));
}
