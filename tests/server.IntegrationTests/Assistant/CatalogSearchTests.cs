using Microsoft.Extensions.DependencyInjection;
using server.Infrastructure.Persistence;
using server.IntegrationTests.Infrastructure;
using server.Modules.Catalog.Contracts;
using server.Modules.Catalog.Domain;
using server.Modules.Inventory.Features.Import;

namespace server.IntegrationTests.Assistant;

/// <summary>AI-1a: <see cref="ICatalogSearch"/> trên PostgreSQL thật — cùng quy tắc "đang bán" với trang sản phẩm, giá và tồn kho từ database.</summary>
public class CatalogSearchTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    public Task InitializeAsync() => TestDatabase.EnsureMigratedAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private sealed record Seeded(string Word, Product Product, ProductVariant Cheap, ProductVariant Dear, Category Category);

    private async Task<Seeded> SeedAsync(Action<Product>? tweakProduct = null, Action<Category>? tweakCategory = null, int cheapKeys = 1)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        string word = TestDatabase.Word();
        var category = new Category(TestDatabase.Unique("cs-cat"), "Danh mục tìm kiếm");
        tweakCategory?.Invoke(category);
        var product = new Product(category.Id, TestDatabase.Unique("cs-prod"), $"Phần mềm {word}", LicenseType.Subscription)
        {
            Brand = "Hãng thử",
            ShortDescription = "Mô tả thử",
            Platforms = [Platforms.Windows, Platforms.MacOs],
            Features = ["một", "hai"],
        };
        tweakProduct?.Invoke(product);
        var dear = new ProductVariant(product.Id, TestDatabase.Unique("DEAR"), "24 tháng", 2_400_000, DeliveryType.LicenseKey) { TermMonths = 24, Seats = 1 };
        var cheap = new ProductVariant(product.Id, TestDatabase.Unique("CHEAP"), "12 tháng", 1_200_000, DeliveryType.LicenseKey) { TermMonths = 12, Seats = 1 };
        db.AddRange(category, product, dear, cheap);
        await db.SaveChangesAsync();
        if (cheapKeys > 0)
        {
            await scope.ServiceProvider.GetRequiredService<KeyImporter>()
                .RunAsync(cheap.Sku, Enumerable.Range(0, cheapKeys).Select(_ => $"CS-{Guid.NewGuid():N}"), "t", null, false, default);
        }

        return new Seeded(word, product, cheap, dear, category);
    }

    private async Task<T> WithCatalog<T>(Func<ICatalogSearch, Task<T>> action)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<ICatalogSearch>());
    }

    [Fact]
    public async Task Search_finds_a_product_with_its_cheapest_price_and_stock_status()
    {
        Seeded s = await SeedAsync();

        IReadOnlyList<ProductHit> hits = await WithCatalog(c => c.SearchAsync(new CatalogSearchQuery(s.Word, null, null, null, 3), default));

        ProductHit hit = Assert.Single(hits);
        Assert.Equal(s.Product.Slug, hit.Slug);
        Assert.Equal(1_200_000, hit.PriceFromVnd);
        Assert.Equal(2, hit.VariantCount);
        Assert.True(hit.InStock);
        Assert.Equal(s.Category.Slug, hit.CategorySlug);
    }

    [Fact]
    public async Task Search_is_accent_and_case_insensitive_for_the_product_name()
    {
        string word = TestDatabase.Word();
        Seeded s = await SeedAsync(p => p.Name = $"Phần mềm diệt virus {word}");
        IReadOnlyList<ProductHit> hits = await WithCatalog(c => c.SearchAsync(new CatalogSearchQuery(word.ToUpperInvariant(), null, null, null, 3), default));
        Assert.Contains(hits, h => h.Slug == s.Product.Slug);

        // Gõ không dấu vẫn ra sản phẩm có dấu.
        IReadOnlyList<ProductHit> unaccented = await WithCatalog(c => c.SearchAsync(new CatalogSearchQuery($"diet virus {word}", null, null, null, 3), default));
        Assert.Contains(unaccented, h => h.Slug == s.Product.Slug);
    }

    [Fact]
    public async Task Filters_by_budget_platform_and_category()
    {
        Seeded s = await SeedAsync();

        async Task<int> Count(long? max = null, string? platform = null, string? category = null)
            => (await WithCatalog(c => c.SearchAsync(new CatalogSearchQuery(s.Word, category, max, platform, 5), default))).Count;

        Assert.Equal(1, await Count(max: 1_200_000)); // có gói đúng bằng ngân sách
        Assert.Equal(0, await Count(max: 1_199_999));
        Assert.Equal(1, await Count(platform: "macos"));
        Assert.Equal(0, await Count(platform: "linux"));
        Assert.Equal(1, await Count(category: s.Category.Slug));
        Assert.Equal(0, await Count(category: "khong-co-danh-muc-nay"));
    }

    [Fact]
    public async Task Limit_caps_the_number_of_products()
    {
        string word = TestDatabase.Word();
        for (int i = 0; i < 3; i++)
        {
            await SeedAsync(p => p.Name = $"Gói {word} số {i}");
        }

        Assert.Equal(2, (await WithCatalog(c => c.SearchAsync(new CatalogSearchQuery(word, null, null, null, 2), default))).Count);
        Assert.Equal(3, (await WithCatalog(c => c.SearchAsync(new CatalogSearchQuery(word, null, null, null, 5), default))).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!! ???")]
    public async Task Queries_without_any_searchable_word_return_nothing_instead_of_the_whole_catalog(string query)
    {
        await SeedAsync();
        Assert.Empty(await WithCatalog(c => c.SearchAsync(new CatalogSearchQuery(query, null, null, null, 5), default)));
    }

    [Fact]
    public async Task Hidden_products_never_appear_anywhere()
    {
        Seeded inactive = await SeedAsync(p => p.IsActive = false);
        Seeded deleted = await SeedAsync(p => p.DeletedAt = DateTimeOffset.UtcNow);
        Seeded hiddenCategory = await SeedAsync(tweakCategory: c => c.IsActive = false);

        foreach (Seeded s in new[] { inactive, deleted, hiddenCategory })
        {
            Assert.Empty(await WithCatalog(c => c.SearchAsync(new CatalogSearchQuery(s.Word, null, null, null, 5), default)));
            Assert.Null(await WithCatalog(c => c.GetBySlugAsync(s.Product.Slug, default)));
            Assert.Empty(await WithCatalog(c => c.GetVariantsAsync([s.Cheap.Id], default)));
            Assert.DoesNotContain(s.Product.Slug, await WithCatalog(c => c.BuildPromptSummaryAsync(default)));
        }
    }

    [Fact]
    public async Task Product_detail_lists_active_variants_cheapest_first_with_terms_and_stock()
    {
        Seeded s = await SeedAsync(cheapKeys: 0);
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var retired = new ProductVariant(s.Product.Id, TestDatabase.Unique("OLD"), "Gói cũ", 100_000, DeliveryType.LicenseKey) { IsActive = false };
            db.Add(retired);
            await db.SaveChangesAsync();
        }

        CatalogProductDetail? detail = await WithCatalog(c => c.GetBySlugAsync(s.Product.Slug, default));

        Assert.NotNull(detail);
        Assert.Equal("subscription", detail!.LicenseType);
        Assert.Equal(["windows", "macos"], detail.Platforms);
        Assert.Equal(2, detail.Variants.Count); // gói ngừng bán không hiện
        CatalogVariantDetail cheap = Assert.Single(detail.Variants, v => v.VariantId == s.Cheap.Id);
        Assert.Equal(12, cheap.TermMonths);
        Assert.Equal(1_200_000, cheap.PriceVnd);
        Assert.False(cheap.InStock); // không có key nào
        Assert.Equal("license_key", cheap.DeliveryType);
    }

    [Fact]
    public async Task Variant_lookup_returns_only_sellable_variants_with_live_stock()
    {
        Seeded s = await SeedAsync(cheapKeys: 2);

        IReadOnlyDictionary<Guid, CatalogVariantDetail> found = await WithCatalog(
            c => c.GetVariantsAsync([s.Cheap.Id, s.Dear.Id, Guid.NewGuid()], default));

        Assert.Equal(2, found.Count);
        Assert.True(found[s.Cheap.Id].InStock);
        Assert.False(found[s.Dear.Id].InStock);
        Assert.Equal(s.Product.Slug, found[s.Cheap.Id].ProductSlug);
        Assert.Empty(await WithCatalog(c => c.GetVariantsAsync([], default)));
    }

    [Fact]
    public async Task Prompt_summary_is_ordered_deterministically_names_only_and_contains_no_prices()
    {
        Seeded s = await SeedAsync();

        string first = await WithCatalog(c => c.BuildPromptSummaryAsync(default));
        string second = await WithCatalog(c => c.BuildPromptSummaryAsync(default));

        // Các test khác thêm/ẩn sản phẩm song song nên không so cả văn bản; so dòng của sản phẩm này và thứ tự chung.
        string Line(string text) => text.Split('\n').Single(l => l.Contains(s.Product.Slug));
        Assert.Equal(Line(first), Line(second));
        Assert.Contains(s.Category.Slug, first);

        string[] products = first.Split('\n').Where(l => l.StartsWith("  · ", StringComparison.Ordinal)).ToArray();
        string[] keys = products.Select(l =>
        {
            string inside = l[(l.LastIndexOf('[') + 1)..l.LastIndexOf(']')];
            string[] parts = inside.Split(", ");
            return parts[1] + "\u0000" + parts[0]; // (category_slug, slug)
        }).ToArray();
        Assert.Equal(keys.OrderBy(k => k, StringComparer.Ordinal), keys);

        string plain = first.Replace(".", "").Replace(",", "");
        Assert.DoesNotContain("1200000", plain);
        Assert.DoesNotContain("2400000", plain);
    }
}
