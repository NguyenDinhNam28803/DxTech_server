using server.Modules.Catalog.Domain;
using server.Modules.Catalog.Features.Admin;
using server.Shared.Text;

namespace server.UnitTests.Phase4;

/// <summary>PR-24: luật kiểm tra sản phẩm/gói/giá (thuần, không DB) và sinh slug tiếng Việt.</summary>
public class CatalogRulesTests
{
    private static VariantInput Variant(string? sku = "M365-FAMILY-12M", long? price = 1_490_000, long? compareAt = null,
        string? delivery = "license_key", int? term = 12, int? seats = 6, int? sort = 0, string? name = "Gia đình 12 tháng")
        => new(sku, name, term, seats, price, compareAt, delivery, sort);

    private static ProductInput Product(string? image = null, IReadOnlyList<string>? platforms = null, string? license = "subscription")
        => new(Guid.NewGuid(), null, "Microsoft 365", null, null, null, license, platforms, null, image, null);

    // ---------- Slug ----------

    [Theory]
    [InlineData("Microsoft 365 Gia đình", "microsoft-365-gia-dinh")]
    [InlineData("  ĐẶNG Kế toán — Bản quyền!!  ", "dang-ke-toan-ban-quyen")]
    [InlineData("Phần mềm diệt virus", "phan-mem-diet-virus")]
    [InlineData("C++ / C#", "c-c")]
    [InlineData("---", "")]
    [InlineData(null, "")]
    public void Slug_strips_vietnamese_diacritics_and_collapses_separators(string? name, string expected)
        => Assert.Equal(expected, Slug.From(name));

    [Fact]
    public void Slug_is_capped_without_a_trailing_dash()
    {
        string slug = Slug.From(new string('a', 99) + " bcd");
        Assert.Equal(Slug.MaxLength - 1, slug.Length); // cắt đúng chỗ gạch ngang ⇒ bỏ gạch cuối
        Assert.False(slug.EndsWith('-'));
        Assert.Matches(CatalogRules.SlugPattern(), Slug.From(new string('đ', 300)));
    }

    [Fact]
    public void A_name_with_nothing_sluggable_needs_an_explicit_slug()
    {
        var errors = new Dictionary<string, string[]>();
        Assert.Null(CatalogRules.ValidateSlug(null, "!!!", errors));
        Assert.Contains("slug", errors.Keys);
        errors.Clear();
        Assert.Equal("my-slug", CatalogRules.ValidateSlug(" My-Slug ", "!!!", errors));
        Assert.Empty(errors);
    }

    // ---------- Giá ----------

    [Theory]
    [InlineData(999L, false)]
    [InlineData(1_000L, true)]
    [InlineData(1_000_000_000L, true)]
    [InlineData(1_000_000_001L, false)]
    [InlineData(-5L, false)]
    public void Price_must_be_between_1_000_and_1_billion(long price, bool ok)
    {
        var errors = new Dictionary<string, string[]>();
        CatalogRules.ValidateVariant(Variant(price: price), null, errors);
        Assert.Equal(!ok, errors.ContainsKey("priceVnd"));
    }

    [Theory]
    [InlineData(1_490_000L, false)]
    [InlineData(1_000_000L, false)]
    [InlineData(1_490_001L, true)]
    public void Compare_at_price_must_be_strictly_above_the_price(long compareAt, bool ok)
    {
        var errors = new Dictionary<string, string[]>();
        CatalogRules.ValidateVariant(Variant(compareAt: compareAt), null, errors);
        Assert.Equal(!ok, errors.ContainsKey("compareAtPriceVnd"));
    }

    [Theory]
    [InlineData(100_000L, 150_000L, false)] // đúng 1,5 lần: chưa phải "lớn"
    [InlineData(100_000L, 150_001L, true)]
    [InlineData(100_000L, 50_000L, false)]  // đúng một nửa
    [InlineData(100_000L, 49_999L, true)]
    [InlineData(199_000L, 1_990_000L, true)] // gõ thừa một số 0
    [InlineData(1_000_000_000L, 1_000L, true)] // không tràn số ở biên
    public void Large_price_change_is_more_than_50_percent_either_way(long oldPrice, long newPrice, bool large)
        => Assert.Equal(large, CatalogRules.IsLargePriceChange(oldPrice, newPrice));

    // ---------- SKU ----------

    [Theory]
    [InlineData("m365-family-12m", "M365-FAMILY-12M")]
    [InlineData("  KT-01 ", "KT-01")]
    public void Sku_is_trimmed_and_uppercased(string input, string expected)
    {
        var errors = new Dictionary<string, string[]>();
        Assert.Equal(expected, CatalogRules.ValidateVariant(Variant(sku: input), null, errors)!.Sku);
    }

    [Theory]
    [InlineData("AB")]
    [InlineData("-ABC")]
    [InlineData("CÓ-DẤU")]
    [InlineData("A B C")]
    [InlineData("A_B_C")]
    [InlineData("")]
    public void Bad_skus_are_rejected(string sku)
    {
        var errors = new Dictionary<string, string[]>();
        CatalogRules.ValidateVariant(Variant(sku: sku), null, errors);
        Assert.Contains("sku", errors.Keys);
    }

    [Fact]
    public void An_unchanged_legacy_sku_is_not_revalidated()
    {
        var errors = new Dictionary<string, string[]>();
        VariantValues? v = CatalogRules.ValidateVariant(Variant(sku: "legacy_sku"), currentSku: "LEGACY_SKU", errors);
        Assert.Empty(errors);
        Assert.Equal("LEGACY_SKU", v!.Sku);
    }

    // ---------- Các trường khác ----------

    [Fact]
    public void Variant_limits_and_enums_are_checked_field_by_field()
    {
        var errors = new Dictionary<string, string[]>();
        CatalogRules.ValidateVariant(Variant(term: 0, seats: 10_001, sort: -1, delivery: "email", name: " "), null, errors);
        Assert.Equal(["deliveryType", "name", "seats", "sortOrder", "termMonths"], errors.Keys.Order());

        errors.Clear();
        VariantValues? ok = CatalogRules.ValidateVariant(Variant(term: null, seats: null, sort: null, delivery: "ACCOUNT"), null, errors);
        Assert.Empty(errors);
        Assert.Equal((null, 1, 0, DeliveryType.Account), (ok!.TermMonths, ok.Seats, ok.SortOrder, ok.DeliveryType));
    }

    [Theory]
    [InlineData("/media/0123456789abcdef.webp", true)]
    [InlineData("/products/office.svg", true)]
    [InlineData("https://cdn.example/x.png", false)]
    [InlineData("//evil.example/x.png", false)]
    [InlineData("/media/../secret", false)]
    [InlineData("/media/a/b.png", false)]
    [InlineData("javascript:alert(1)", false)]
    public void Images_must_be_internal_paths(string url, bool ok)
    {
        var errors = new Dictionary<string, string[]>();
        CatalogRules.ValidateProduct(Product(image: url), errors);
        Assert.Equal(!ok, errors.ContainsKey("imageUrl"));
    }

    [Fact]
    public void Platforms_are_normalized_and_unknown_ones_rejected()
    {
        var errors = new Dictionary<string, string[]>();
        ProductValues? v = CatalogRules.ValidateProduct(Product(platforms: [" Windows", "windows", "MACOS"]), errors);
        Assert.Equal(["windows", "macos"], v!.Platforms);

        CatalogRules.ValidateProduct(Product(platforms: ["amiga"], license: "free"), errors);
        Assert.Equal(["licenseType", "platforms"], errors.Keys.Order());
    }
}
