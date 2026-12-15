using System.Text.Json;
using server.Modules.Assistant.Llm;
using server.Modules.Catalog.Contracts;
using server.Modules.Inventory.Contracts;

namespace server.Modules.Assistant.Features.Tools;

internal static class ToolSchemaHelper
{
    public static JsonElement ParseSchema(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}

/// <summary>Tool 1: <c>search_products</c> — tìm kiếm sản phẩm đang bán theo từ khoá/danh mục/giá trần/nền tảng.</summary>
internal sealed class SearchProductsTool : IAssistantTool
{
    public string Name => "search_products";

    public string StatusLabel => "Đang tìm sản phẩm…";

    public LlmToolDefinition Definition { get; } = new(
        "search_products",
        "Search active purchasable products in the DXTechs catalog by Vietnamese/English keywords, optional category slug, max price in VND, and platform.",
        ToolSchemaHelper.ParseSchema("""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "query": { "type": "string", "description": "Search keywords (1-100 chars)." },
            "category_slug": { "type": ["string", "null"], "description": "Optional category slug from catalog summary." },
            "max_price_vnd": { "type": ["integer", "null"], "description": "Optional max price in VND (>= 0)." },
            "platform": { "type": ["string", "null"], "enum": ["windows", "macos", "linux", "ios", "android", "web", null] },
            "limit": { "type": "integer", "description": "Number of results (1-5)." }
          },
          "required": ["query", "category_slug", "max_price_vnd", "platform", "limit"]
        }
        """));

    public async Task<ToolExecutionResult> ExecuteAsync(
        JsonElement input,
        ToolExecutionContext context,
        IServiceProvider scopedServices,
        CancellationToken ct)
    {
        if (!ToolInputValidator.TryGetRequiredString(input, "query", 1, 100, out string query, out string? err)
            || !ToolInputValidator.TryGetOptionalString(input, "category_slug", 80, out string? categorySlug, out err)
            || !ToolInputValidator.TryGetOptionalNonNegativeLong(input, "max_price_vnd", out long? maxPriceVnd, out err)
            || !ToolInputValidator.TryGetOptionalPlatform(input, "platform", out string? platform, out err)
            || !ToolInputValidator.TryGetBoundedInt(input, "limit", 1, 5, 5, out int limit, out err))
        {
            return ToolExecutionResult.Error(err!);
        }

        ICatalogSearch catalog = scopedServices.GetRequiredService<ICatalogSearch>();
        IReadOnlyList<CatalogProductHit> hits = await catalog.SearchAsync(
            new CatalogSearchQuery(query, categorySlug, maxPriceVnd, platform, limit), ct);

        var payload = hits.Select(h => new
        {
            slug = h.Slug,
            name = h.Name,
            brand = h.Brand,
            short_description = h.ShortDescription,
            price_from_vnd = h.PriceFromVnd,
            compare_at_price_vnd = h.CompareAtPriceVnd,
            in_stock = h.InStock,
        }).ToList();

        List<AssistantProductCard> cards = hits.Take(3).Select(h => new AssistantProductCard(
            h.Slug,
            h.Name,
            h.DefaultVariantName,
            h.PriceFromVnd,
            h.CompareAtPriceVnd,
            h.InStock,
            $"/san-pham/{h.Slug}")).ToList();

        string json = JsonSerializer.Serialize(new { products = payload });
        string summary = JsonSerializer.Serialize(new { count = payload.Count, slugs = hits.Select(h => h.Slug).ToArray() });
        return new ToolExecutionResult(json, summary, IsError: false, Cards: cards);
    }
}

/// <summary>Tool 2: <c>get_product</c> — xem chi tiết sản phẩm và toàn bộ gói bán kèm giá thật.</summary>
internal sealed class GetProductTool : IAssistantTool
{
    public string Name => "get_product";

    public string StatusLabel => "Đang xem chi tiết gói sản phẩm…";

    public LlmToolDefinition Definition { get; } = new(
        "get_product",
        "Get detailed product information and all active purchasable variants (with exact VND prices and stock status) by product slug.",
        ToolSchemaHelper.ParseSchema("""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "slug": { "type": "string", "description": "Product slug (e.g. microsoft-365-family)." }
          },
          "required": ["slug"]
        }
        """));

    public async Task<ToolExecutionResult> ExecuteAsync(
        JsonElement input,
        ToolExecutionContext context,
        IServiceProvider scopedServices,
        CancellationToken ct)
    {
        if (!ToolInputValidator.TryGetRequiredString(input, "slug", 1, 120, out string slug, out string? err))
        {
            return ToolExecutionResult.Error(err!);
        }

        ICatalogSearch catalog = scopedServices.GetRequiredService<ICatalogSearch>();
        CatalogProductDetail? detail = await catalog.GetBySlugAsync(slug, ct);
        if (detail is null)
        {
            return ToolExecutionResult.Error($"Không tìm thấy sản phẩm có slug '{slug}'.");
        }

        var payload = new
        {
            slug = detail.Slug,
            name = detail.Name,
            brand = detail.Brand,
            short_description = detail.ShortDescription,
            license_type = detail.LicenseType,
            platforms = detail.Platforms,
            features = detail.Features,
            variants = detail.Variants.Select(v => new
            {
                variant_id = v.VariantId,
                name = v.Name,
                term_months = v.TermMonths,
                seats = v.Seats,
                delivery_type = v.DeliveryType,
                price_vnd = v.PriceVnd,
                compare_at_price_vnd = v.CompareAtPriceVnd,
                in_stock = v.InStock,
            }),
        };

        List<AssistantProductCard> cards = [];
        CatalogProductVariant? primary = detail.Variants.OrderBy(v => v.PriceVnd).FirstOrDefault();
        if (primary is not null)
        {
            cards.Add(new AssistantProductCard(
                detail.Slug,
                detail.Name,
                primary.Name,
                primary.PriceVnd,
                primary.CompareAtPriceVnd,
                detail.Variants.Any(v => v.InStock),
                $"/san-pham/{detail.Slug}"));
        }

        string json = JsonSerializer.Serialize(payload);
        string summary = JsonSerializer.Serialize(new { slug = detail.Slug, variant_count = detail.Variants.Count });
        return new ToolExecutionResult(json, summary, IsError: false, Cards: cards);
    }
}

/// <summary>Tool 3: <c>compare_variants</c> — so sánh 2–4 gói bán cạnh nhau, server tự tính giá/tháng.</summary>
internal sealed class CompareVariantsTool : IAssistantTool
{
    public string Name => "compare_variants";

    public string StatusLabel => "Đang so sánh các gói…";

    public LlmToolDefinition Definition { get; } = new(
        "compare_variants",
        "Compare 2 to 4 purchasable product variants side-by-side with exact VND price, term months, seats, delivery type, and server-calculated monthly price.",
        ToolSchemaHelper.ParseSchema("""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "variant_ids": {
              "type": "array",
              "items": { "type": "string" },
              "description": "2 to 4 variant UUIDs to compare."
            }
          },
          "required": ["variant_ids"]
        }
        """));

    public async Task<ToolExecutionResult> ExecuteAsync(
        JsonElement input,
        ToolExecutionContext context,
        IServiceProvider scopedServices,
        CancellationToken ct)
    {
        if (!ToolInputValidator.TryGetGuidList(input, "variant_ids", 2, 4, out List<Guid> ids, out string? err))
        {
            return ToolExecutionResult.Error(err!);
        }

        ICatalogSearch catalog = scopedServices.GetRequiredService<ICatalogSearch>();
        IReadOnlyList<CatalogVariantInfo> variants = await catalog.GetVariantsByIdsAsync(ids, ct);
        if (variants.Count == 0)
        {
            return ToolExecutionResult.Error("Không tìm thấy gói sản phẩm nào trong danh sách cần so sánh.");
        }

        var payload = variants.Select(v => new
        {
            variant_id = v.VariantId,
            product_slug = v.ProductSlug,
            product_name = v.ProductName,
            variant_name = v.VariantName,
            license_type = v.LicenseType,
            delivery_type = v.DeliveryType,
            term_months = v.TermMonths,
            seats = v.Seats,
            price_vnd = v.PriceVnd,
            compare_at_price_vnd = v.CompareAtPriceVnd,
            price_per_month_vnd = v.TermMonths is > 0 ? (long?)Math.Round((decimal)v.PriceVnd / v.TermMonths.Value) : null,
            in_stock = v.InStock,
        }).ToList();

        List<AssistantProductCard> cards = variants.Select(v => new AssistantProductCard(
            v.ProductSlug,
            v.ProductName,
            v.VariantName,
            v.PriceVnd,
            v.CompareAtPriceVnd,
            v.InStock,
            $"/san-pham/{v.ProductSlug}")).ToList();

        string json = JsonSerializer.Serialize(new { variants = payload });
        string summary = JsonSerializer.Serialize(new { compared = payload.Count });
        return new ToolExecutionResult(json, summary, IsError: false, Cards: cards);
    }
}

/// <summary>Tool 4: <c>check_stock</c> — kiểm tra trạng thái tồn kho (in_stock | low | out_of_stock, không lộ số lượng thật).</summary>
internal sealed class CheckStockTool : IAssistantTool
{
    private const int StockCap = 5;

    public string Name => "check_stock";

    public string StatusLabel => "Đang kiểm tra tồn kho…";

    public LlmToolDefinition Definition { get; } = new(
        "check_stock",
        "Check availability status (in_stock, low, or out_of_stock) for 1 to 5 variant UUIDs.",
        ToolSchemaHelper.ParseSchema("""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "variant_ids": {
              "type": "array",
              "items": { "type": "string" },
              "description": "1 to 5 variant UUIDs."
            }
          },
          "required": ["variant_ids"]
        }
        """));

    public async Task<ToolExecutionResult> ExecuteAsync(
        JsonElement input,
        ToolExecutionContext context,
        IServiceProvider scopedServices,
        CancellationToken ct)
    {
        if (!ToolInputValidator.TryGetGuidList(input, "variant_ids", 1, 5, out List<Guid> ids, out string? err))
        {
            return ToolExecutionResult.Error(err!);
        }

        IVariantPricing pricing = scopedServices.GetRequiredService<IVariantPricing>();
        IStockQuery stock = scopedServices.GetRequiredService<IStockQuery>();

        IReadOnlyDictionary<Guid, PurchasableVariant> variants = await pricing.GetPurchasableAsync(ids, ct);
        Guid[] keyed = variants.Values
            .Where(v => v.DeliveryType == DeliveryTypes.LicenseKey)
            .Select(v => v.VariantId)
            .ToArray();

        IReadOnlyDictionary<Guid, int> counts = keyed.Length > 0
            ? await stock.CountAvailableAsync(keyed, StockCap, ct)
            : new Dictionary<Guid, int>();

        var statuses = new Dictionary<string, string>(ids.Count);
        foreach (Guid id in ids.Distinct())
        {
            if (!variants.TryGetValue(id, out PurchasableVariant? variant))
            {
                statuses[id.ToString()] = "out_of_stock";
                continue;
            }

            if (variant.DeliveryType != DeliveryTypes.LicenseKey)
            {
                statuses[id.ToString()] = "in_stock";
                continue;
            }

            int avail = counts.GetValueOrDefault(id, 0);
            statuses[id.ToString()] = avail switch
            {
                <= 0 => "out_of_stock",
                < StockCap => "low",
                _ => "in_stock",
            };
        }

        string json = JsonSerializer.Serialize(new { stock = statuses });
        string summary = JsonSerializer.Serialize(new { checked_count = statuses.Count });
        return new ToolExecutionResult(json, summary, IsError: false, Cards: []);
    }
}
