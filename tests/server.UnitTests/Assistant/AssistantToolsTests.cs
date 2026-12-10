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
        // Không dò chuỗi "999" trong cả JSON: GUID ngẫu nhiên của gói có thể chứa "999" ⇒ test lúc qua lúc trượt (~4%).
        // Số lượng thật chỉ có thể lộ qua một giá trị SỐ trong kết quả, mà kết quả hợp lệ không có số nào.
        Assert.DoesNotContain(doc.RootElement.GetProperty("variants").EnumerateArray().SelectMany(r => r.EnumerateObject()),
            p => p.Value.ValueKind == JsonValueKind.Number);
    }

    // ---------- AI-2: get_my_orders, handoff_to_human ----------

    private sealed class FakeOrders : server.Modules.Sales.Contracts.IOrderLookup
    {
        public List<server.Modules.Sales.Contracts.OrderBrief> Orders { get; } = [];
        public Guid? LastUser { get; private set; }
        public int? LastLimit { get; private set; }

        public Task<IReadOnlyList<server.Modules.Sales.Contracts.OrderBrief>> RecentForUserAsync(Guid userId, int limit, CancellationToken ct)
        {
            LastUser = userId;
            LastLimit = limit;
            return Task.FromResult<IReadOnlyList<server.Modules.Sales.Contracts.OrderBrief>>(Orders);
        }
    }

    [Fact]
    public async Task My_orders_always_uses_the_signed_in_user_shows_vietnam_time_and_keeps_personal_data_out_of_the_stored_summary()
    {
        var orders = new FakeOrders();
        orders.Orders.Add(new("DXA7K2M9Q2", "fulfilled", new DateTimeOffset(2026, 12, 9, 17, 30, 0, TimeSpan.Zero),
            [new("Microsoft 365", "Gia đình 12 tháng", 1)]));

        ToolOutcome o = await new GetMyOrdersTool(orders).ExecuteAsync(Input(GetMyOrdersTool.Spec, """{"limit":2}"""), Context, default);

        Assert.Equal(Context.UserId, orders.LastUser); // userId chỉ đến từ JWT (ToolContext), schema không có tham số user
        Assert.Equal(2, orders.LastLimit);
        Assert.DoesNotContain(GetMyOrdersTool.Spec.Params, p => p.Name.Contains("user", StringComparison.OrdinalIgnoreCase));
        Assert.False(o.IsError);
        JsonElement first = Json(o.ResultJson).GetProperty("orders")[0];
        Assert.Equal("DXA7K2M9Q2", first.GetProperty("order_code").GetString());
        Assert.Equal("fulfilled", first.GetProperty("status").GetString());
        Assert.Equal("10/12/2026 00:30", first.GetProperty("created_at").GetString()); // 17:30 UTC = 00:30 hôm sau theo giờ VN
        Assert.Equal("Microsoft 365", first.GetProperty("items")[0].GetProperty("product_name").GetString());
        // Không số tiền, không key; bản lưu tool_calls không có mã đơn lẫn tên sản phẩm.
        Assert.DoesNotContain("vnd", o.ResultJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("key", o.ResultJson.Replace("_", ""), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DXA7K2M9Q2", o.SummaryJson);
        Assert.DoesNotContain("Microsoft", o.SummaryJson);
    }

    [Fact]
    public async Task My_orders_defaults_to_three_and_an_empty_history_is_a_normal_answer_not_an_error()
    {
        var orders = new FakeOrders();
        ToolOutcome o = await new GetMyOrdersTool(orders).ExecuteAsync(Input(GetMyOrdersTool.Spec, "{}"), Context, default);

        Assert.Equal(3, orders.LastLimit);
        Assert.False(o.IsError);
        Assert.Equal(0, Json(o.ResultJson).GetProperty("orders").GetArrayLength());
    }

    [Fact]
    public async Task Handoff_returns_the_summary_for_the_widget_with_personal_data_masked_and_tells_the_model_not_to_ask_for_contacts()
    {
        ToolOutcome o = await new HandoffToHumanTool().ExecuteAsync(Input(HandoffToHumanTool.Spec,
            """{"summary":"Khách cần báo giá 20 máy Office. Gọi 0912 345 678 hoặc mail an.nguyen@example.com"}"""), Context, default);

        Assert.False(o.IsError);
        Assert.Equal("Khách cần báo giá 20 máy Office. Gọi [số] hoặc mail [email]", o.HandoffSummary);
        Assert.Contains("do not ask for their phone", o.ResultJson);
        Assert.DoesNotContain("0912", o.SummaryJson);
    }

    [Theory]
    [InlineData("Cần 20 gói, ngân sách 5.000.000 ₫", "Cần 20 gói, ngân sách 5.000.000 ₫")] // số tiền ngắn không bị che nhầm
    [InlineData("SĐT +84.912.345.678 nhé", "SĐT [số] nhé")]
    [InlineData("CCCD 012345678901", "CCCD [số]")]
    [InlineData("liên hệ qua A.B+c@mail.co.vn", "liên hệ qua [email]")]
    [InlineData("Office 2021 cho 3 máy", "Office 2021 cho 3 máy")]
    public void Personal_data_masking_hits_phones_ids_and_emails_but_not_ordinary_numbers(string input, string expected)
        => Assert.Equal(expected, HandoffToHumanTool.MaskPersonalData(input));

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
