using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using server.Modules.Assistant.Features;
using server.Modules.Assistant.Features.Tools;
using server.Modules.Catalog.Contracts;
using server.UnitTests.TestDoubles;

namespace server.UnitTests.Assistant;

/// <summary>AI-1a: các tool danh mục với catalog giả — kết quả cho model, thẻ sản phẩm và các quy tắc "server tính, không để model tính".</summary>
public class AssistantToolsTests
{
    private static readonly ToolContext Context = new(Guid.NewGuid());

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static ValidatedInput Input(ToolDefinition def, string json)
    {
        ToolInputResult r = def.Validate(Json(json));
        Assert.True(r.IsValid, string.Join(" ", r.Errors));
        return r.Input!;
    }

    private static ProductHit Hit(string slug, long price = 1_000_000, bool inStock = true)
        => new(slug, slug.ToUpperInvariant(), "Brand", "Mô tả ngắn", "van-phong", price, price + 100_000, "12 tháng", 3, inStock);

    // ---------- search_products ----------

    [Fact]
    public async Task Search_returns_products_with_server_prices_and_one_card_per_product()
    {
        var catalog = new FakeCatalog();
        catalog.Hits.AddRange([Hit("office-365", 1_200_000), Hit("kaspersky", 300_000, inStock: false)]);

        ToolOutcome o = await new SearchProductsTool(catalog).ExecuteAsync(
            Input(SearchProductsTool.Spec, """{"query":"office","platform":"windows","max_price_vnd":2000000}"""), Context, default);

        Assert.False(o.IsError);
        Assert.Equal(2, o.CardList.Count);
        Assert.Equal(1_200_000, o.CardList[0].PriceVnd);
        Assert.Equal("/san-pham/office-365", o.CardList[0].Url);
        Assert.False(o.CardList[1].InStock);
        using JsonDocument doc = JsonDocument.Parse(o.ResultJson);
        JsonElement first = doc.RootElement.GetProperty("products")[0];
        Assert.Equal(1_200_000, first.GetProperty("price_from_vnd").GetInt64());
        Assert.Equal("office-365", first.GetProperty("slug").GetString());
        Assert.Equal("windows", catalog.LastQuery!.Platform);
        Assert.Equal(2_000_000, catalog.LastQuery.MaxPriceVnd);
        Assert.Equal(SearchProductsTool.DefaultLimit, catalog.LastQuery.Limit);
    }

    [Fact]
    public async Task Search_with_no_hits_is_a_normal_result_with_a_hint_not_an_error()
    {
        var catalog = new FakeCatalog();
        ToolOutcome o = await new SearchProductsTool(catalog).ExecuteAsync(Input(SearchProductsTool.Spec, """{"query":"zzz"}"""), Context, default);

        Assert.False(o.IsError);
        Assert.Empty(o.CardList);
        Assert.Contains("No matching products", o.ResultJson);
        Assert.Equal("""{"count":0}""", o.SummaryJson);
    }

    [Fact]
    public async Task Search_summary_stores_slugs_only_never_prices_or_text()
    {
        var catalog = new FakeCatalog();
        catalog.Hits.Add(Hit("office-365"));
        ToolOutcome o = await new SearchProductsTool(catalog).ExecuteAsync(Input(SearchProductsTool.Spec, """{"query":"office"}"""), Context, default);
        Assert.Equal("""{"count":1,"slugs":["office-365"]}""", o.SummaryJson);
    }

    // ---------- get_product ----------

    [Fact]
    public async Task Get_product_unknown_slug_is_an_error_the_model_can_recover_from()
    {
        ToolOutcome o = await new GetProductTool(new FakeCatalog()).ExecuteAsync(Input(GetProductTool.Spec, """{"slug":"khong-co"}"""), Context, default);
        Assert.True(o.IsError);
        Assert.Contains("search_products", o.ResultJson);
    }

    [Fact]
    public async Task Get_product_lists_variants_and_cards_the_cheapest_one()
    {
        var catalog = new FakeCatalog();
        CatalogVariantDetail v1 = FakeCatalog.Variant(price: 2_000_000, term: 24), v2 = FakeCatalog.Variant(price: 1_100_000, term: 12);
        catalog.Products["office-365"] = new CatalogProductDetail("office-365", "Office 365", "Microsoft", "Bộ văn phòng", "subscription",
            ["windows"], Enumerable.Range(1, 12).Select(i => $"tính năng {i}").ToList(), [v1, v2]);

        ToolOutcome o = await new GetProductTool(catalog).ExecuteAsync(Input(GetProductTool.Spec, """{"slug":"office-365"}"""), Context, default);

        Assert.False(o.IsError);
        ProductCard card = Assert.Single(o.CardList);
        Assert.Equal(1_100_000, card.PriceVnd);
        using JsonDocument doc = JsonDocument.Parse(o.ResultJson);
        Assert.Equal(8, doc.RootElement.GetProperty("features").GetArrayLength()); // cắt bớt cho đỡ tốn token
        Assert.Equal(2, doc.RootElement.GetProperty("variants").GetArrayLength());
    }

    // ---------- compare_variants ----------

    [Fact]
    public async Task Compare_computes_price_per_month_on_the_server_and_keeps_requested_order()
    {
        var catalog = new FakeCatalog();
        CatalogVariantDetail a = FakeCatalog.Variant(price: 1_200_000, term: 12), b = FakeCatalog.Variant(price: 1_000_000, term: 3), c = FakeCatalog.Variant(price: 5_000_000, term: null);
        foreach (CatalogVariantDetail v in new[] { a, b, c })
        {
            catalog.Variants[v.VariantId] = v;
        }

        Guid missing = Guid.NewGuid();
        ToolOutcome o = await new CompareVariantsTool(catalog).ExecuteAsync(
            Input(CompareVariantsTool.Spec, $$"""{"variant_ids":["{{b.VariantId}}","{{a.VariantId}}","{{c.VariantId}}","{{missing}}"]}"""), Context, default);

        Assert.False(o.IsError);
        using JsonDocument doc = JsonDocument.Parse(o.ResultJson);
        JsonElement rows = doc.RootElement.GetProperty("variants");
        Assert.Equal(b.VariantId.ToString(), rows[0].GetProperty("variant_id").GetString());
        Assert.Equal(333_333, rows[0].GetProperty("price_per_month_vnd").GetInt64()); // 1.000.000 / 3, làm tròn đến đồng
        Assert.Equal(100_000, rows[1].GetProperty("price_per_month_vnd").GetInt64());
        Assert.False(rows[2].TryGetProperty("price_per_month_vnd", out _)); // vĩnh viễn: không có giá theo tháng
        Assert.Equal(missing.ToString(), doc.RootElement.GetProperty("unavailable_variant_ids")[0].GetString());
        Assert.Equal(3, o.CardList.Count);
    }

    [Fact]
    public async Task Compare_with_no_known_variant_is_an_error()
    {
        ToolOutcome o = await new CompareVariantsTool(new FakeCatalog()).ExecuteAsync(
            Input(CompareVariantsTool.Spec, $$"""{"variant_ids":["{{Guid.NewGuid()}}","{{Guid.NewGuid()}}"]}"""), Context, default);
        Assert.True(o.IsError);
        Assert.Contains("get_product", o.ResultJson);
    }

    // ---------- check_stock ----------

    [Fact]
    public async Task Check_stock_maps_counts_to_status_without_revealing_quantities()
    {
        var catalog = new FakeCatalog();
        CatalogVariantDetail plenty = FakeCatalog.Variant(), few = FakeCatalog.Variant(), none = FakeCatalog.Variant(), account = FakeCatalog.Variant(delivery: DeliveryTypes.Account);
        foreach (CatalogVariantDetail v in new[] { plenty, few, none, account })
        {
            catalog.Variants[v.VariantId] = v;
        }

        catalog.Stock[plenty.VariantId] = 999;
        catalog.Stock[few.VariantId] = 2;
        Guid unknown = Guid.NewGuid();

        ToolOutcome o = await new CheckStockTool(catalog, catalog).ExecuteAsync(
            Input(CheckStockTool.Spec, $$"""{"variant_ids":["{{plenty.VariantId}}","{{few.VariantId}}","{{none.VariantId}}","{{account.VariantId}}","{{unknown}}"]}"""), Context, default);

        using JsonDocument doc = JsonDocument.Parse(o.ResultJson);
        string[] statuses = doc.RootElement.GetProperty("variants").EnumerateArray().Select(r => r.GetProperty("status").GetString()!).ToArray();
        Assert.Equal(["in_stock", "low", "out_of_stock", "in_stock", "not_available"], statuses);
        Assert.DoesNotContain("999", o.ResultJson);
        Assert.DoesNotContain("\"2\"", o.ResultJson);
    }

    // ---------- tool tương lai ----------

    [Fact]
    public async Task Future_tools_are_declared_but_answer_with_a_not_yet_open_error()
    {
        ToolOutcome orders = await new GetMyOrdersTool().ExecuteAsync(Input(GetMyOrdersTool.Spec, "{}"), Context, default);
        ToolOutcome handoff = await new HandoffToHumanTool().ExecuteAsync(Input(HandoffToHumanTool.Spec, """{"summary":"cần tư vấn"}"""), Context, default);
        Assert.True(orders.IsError);
        Assert.True(handoff.IsError);
        Assert.Contains("chưa mở", orders.ResultJson);
    }

    [Fact]
    public void No_tool_accepts_a_user_id_parameter()
    {
        // ADR-016 §6: userId lấy từ JWT, không bao giờ từ tham số model gửi.
        Assert.All(ToolRegistry.Definitions, d => Assert.DoesNotContain(d.Params, p => p.Name.Contains("user", StringComparison.OrdinalIgnoreCase)));
    }

    // ---------- ToolExecutor ----------

    private sealed class ProbeTool(string name, Func<CancellationToken, Task<ToolOutcome>> run) : IAssistantTool
    {
        public ToolDefinition Definition { get; } = new(name, "probe", []);

        public Task<ToolOutcome> ExecuteAsync(ValidatedInput input, ToolContext context, CancellationToken ct) => run(ct);
    }

    private static ToolExecutor Executor(IAssistantTool tool, int timeoutSeconds = 5)
    {
        var services = new ServiceCollection();
        services.AddSingleton(tool);
        services.AddSingleton<IAssistantTool>(tool);
        ServiceProvider sp = services.BuildServiceProvider();
        return new ToolExecutor(sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AssistantOptions { ToolTimeoutSeconds = timeoutSeconds }), NullLogger<ToolExecutor>.Instance);
    }

    [Fact]
    public async Task Executor_unknown_tool_and_invalid_input_become_error_results_without_running_anything()
    {
        bool ran = false;
        ToolExecutor ex = Executor(new ProbeTool(SearchProductsTool.ToolName, _ => { ran = true; return Task.FromResult(new ToolOutcome("{}", false)); }));

        ToolRun unknown = await ex.RunAsync("t1", "drop_database", Json("{}"), Context, default);
        ToolRun invalid = await ex.RunAsync("t2", SearchProductsTool.ToolName, Json("""{"limit":99}"""), Context, default);

        Assert.True(unknown.Outcome.IsError);
        Assert.Contains("drop_database", unknown.Outcome.ResultJson);
        Assert.True(invalid.Outcome.IsError);
        Assert.Contains("query", invalid.Outcome.ResultJson);
        Assert.False(ran);
        Assert.Equal("t2", invalid.ToolUseId);
    }

    [Fact]
    public async Task Executor_turns_an_exception_into_a_generic_error_without_leaking_details()
    {
        ToolExecutor ex = Executor(new ProbeTool(GetMyOrdersTool.ToolName, _ => throw new InvalidOperationException("password=hunter2 at 10.0.0.5")));
        ToolRun run = await ex.RunAsync("t1", GetMyOrdersTool.ToolName, Json("{}"), Context, default);

        Assert.True(run.Outcome.IsError);
        Assert.Equal(ToolExecutor.SystemError, run.Outcome.ResultJson);
        Assert.DoesNotContain("hunter2", run.Outcome.ResultJson);
    }

    [Fact]
    public async Task Executor_times_out_a_slow_tool_as_an_error_result()
    {
        ToolExecutor ex = Executor(new ProbeTool(GetMyOrdersTool.ToolName, async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new ToolOutcome("{}", false);
        }), timeoutSeconds: 1);

        ToolRun run = await ex.RunAsync("t1", GetMyOrdersTool.ToolName, Json("{}"), Context, default);

        Assert.True(run.Outcome.IsError);
        Assert.Contains("quá lâu", run.Outcome.ResultJson);
    }

    [Fact]
    public async Task Executor_propagates_cancellation_from_the_caller_so_the_whole_request_stops()
    {
        using var cts = new CancellationTokenSource();
        ToolExecutor ex = Executor(new ProbeTool(GetMyOrdersTool.ToolName, async ct =>
        {
            await cts.CancelAsync();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new ToolOutcome("{}", false);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ex.RunAsync("t1", GetMyOrdersTool.ToolName, Json("{}"), Context, cts.Token));
    }
}
