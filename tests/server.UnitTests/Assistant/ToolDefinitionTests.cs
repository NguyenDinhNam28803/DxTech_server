using System.Text.Json;
using System.Text.Json.Nodes;
using server.Modules.Assistant.Features.Tools;

namespace server.UnitTests.Assistant;

/// <summary>AI-1a: schema gửi model và bộ kiểm tra tham số ở server lấy từ MỘT định nghĩa, không được lệch nhau.</summary>
public class ToolDefinitionTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static ToolDefinition Def(params ToolParam[] ps) => new("t", "d", ps);

    // ---------- bộ tool ----------

    [Fact]
    public void Registry_has_the_six_tools_in_the_fixed_order_with_valid_names()
    {
        Assert.Equal(
            ["search_products", "get_product", "compare_variants", "check_stock", "get_my_orders", "handoff_to_human"],
            ToolRegistry.Definitions.Select(d => d.Name));
        Assert.All(ToolRegistry.Definitions, d =>
        {
            Assert.InRange(d.Name.Length, 1, ToolDefinition.MaxNameLength);
            Assert.Matches("^[a-z_]+$", d.Name);
        });
        Assert.Equal(6, ToolRegistry.LlmTools.Count);
    }

    [Fact]
    public void Tool_schemas_are_deterministic_so_the_cache_prefix_never_changes_between_requests()
    {
        string first = string.Concat(ToolRegistry.Definitions.Select(d => d.ToLlmTool().InputSchemaJson));
        string second = string.Concat(ToolRegistry.Definitions.Select(d => d.ToLlmTool().InputSchemaJson));
        Assert.Equal(first, second);
        Assert.Equal(first, string.Concat(ToolRegistry.LlmTools.Select(t => t.InputSchemaJson)));
    }

    [Fact]
    public void Schemas_only_use_the_strict_safe_subset_of_json_schema()
    {
        // strict từ chối minLength/maximum/pattern…: ràng buộc phải nằm trong mô tả, không nằm trong schema.
        string[] forbidden = ["minLength", "maxLength", "minimum", "maximum", "minItems", "maxItems", "pattern", "default"];
        foreach (ToolDefinition d in ToolRegistry.Definitions)
        {
            JsonObject schema = d.BuildSchema();
            Assert.Equal("object", schema["type"]!.GetValue<string>());
            Assert.False(schema["additionalProperties"]!.GetValue<bool>());
            string text = schema.ToJsonString();
            Assert.All(forbidden, f => Assert.DoesNotContain($"\"{f}\"", text));
        }
    }

    [Fact]
    public void Every_required_field_is_declared_and_ranges_are_written_in_the_description()
    {
        JsonObject schema = SearchProductsTool.Spec.BuildSchema();
        var required = schema["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(["query"], required);
        var props = schema["properties"]!.AsObject();
        Assert.Contains("1-5", props["limit"]!["description"]!.GetValue<string>());
        Assert.Equal(["windows", "macos", "linux", "ios", "android", "web"], props["platform"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void Platform_list_matches_the_catalog_domain()
        => Assert.Equal(server.Modules.Catalog.Domain.Platforms.All, ToolPlatforms.All);

    // ---------- Validate ----------

    [Fact]
    public void Missing_required_and_unknown_parameters_are_reported_in_vietnamese()
    {
        ToolInputResult r = SearchProductsTool.Spec.Validate(Json("""{"foo":1}"""));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("Thiếu tham số bắt buộc 'query'"));
        Assert.Contains(r.Errors, e => e.Contains("'foo' không tồn tại"));
    }

    [Fact]
    public void Non_object_input_is_rejected()
    {
        Assert.False(SearchProductsTool.Spec.Validate(Json("[]")).IsValid);
        Assert.False(SearchProductsTool.Spec.Validate(Json("\"x\"")).IsValid);
        Assert.False(SearchProductsTool.Spec.Validate(Json("null")).IsValid);
    }

    [Theory]
    [InlineData("""{"query":"office"}""", true)]
    [InlineData("""{"query":"  office  "}""", true)]
    [InlineData("""{"query":""}""", false)]
    [InlineData("""{"query":"   "}""", false)]
    [InlineData("""{"query":5}""", false)]
    [InlineData("""{"query":"office","limit":1}""", true)]
    [InlineData("""{"query":"office","limit":5}""", true)]
    [InlineData("""{"query":"office","limit":0}""", false)]
    [InlineData("""{"query":"office","limit":6}""", false)]
    [InlineData("""{"query":"office","limit":3.0}""", true)]
    [InlineData("""{"query":"office","limit":3.5}""", false)]
    [InlineData("""{"query":"office","limit":"3"}""", false)]
    [InlineData("""{"query":"office","max_price_vnd":0}""", true)]
    [InlineData("""{"query":"office","max_price_vnd":-1}""", false)]
    [InlineData("""{"query":"office","platform":"windows"}""", true)]
    [InlineData("""{"query":"office","platform":"beos"}""", false)]
    [InlineData("""{"query":"office","platform":null}""", true)]
    public void Search_products_input_boundaries(string json, bool valid)
        => Assert.Equal(valid, SearchProductsTool.Spec.Validate(Json(json)).IsValid);

    [Fact]
    public void Query_length_limit_counts_after_trimming()
    {
        string ok = new('a', 100);
        Assert.True(SearchProductsTool.Spec.Validate(Json($$"""{"query":"  {{ok}}  "}""")).IsValid);
        Assert.False(SearchProductsTool.Spec.Validate(Json($$"""{"query":"{{ok}}a"}""")).IsValid);
    }

    [Fact]
    public void Validated_values_are_typed_and_trimmed()
    {
        ToolInputResult r = SearchProductsTool.Spec.Validate(Json("""{"query":"  office ","limit":2.0,"platform":"macos"}"""));
        Assert.True(r.IsValid);
        Assert.Equal("office", r.Input!.String("query"));
        Assert.Equal(2L, r.Input.Long("limit"));
        Assert.Equal("macos", r.Input.String("platform"));
        Assert.Null(r.Input.String("category_slug"));
        Assert.Null(r.Input.Long("max_price_vnd"));
    }

    [Fact]
    public void Uuid_arrays_are_deduplicated_before_counting()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        // Hai lần cùng một id không phải "so sánh hai gói".
        Assert.False(CompareVariantsTool.Spec.Validate(Json($$"""{"variant_ids":["{{a}}","{{a}}"]}""")).IsValid);
        ToolInputResult ok = CompareVariantsTool.Spec.Validate(Json($$"""{"variant_ids":["{{a}}","{{b}}","{{a}}"]}"""));
        Assert.True(ok.IsValid);
        Assert.Equal([a, b], ok.Input!.Guids("variant_ids"));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void Compare_accepts_two_to_four_variants(int count, bool valid)
    {
        string ids = string.Join(",", Enumerable.Range(0, count).Select(_ => $"\"{Guid.NewGuid()}\""));
        Assert.Equal(valid, CompareVariantsTool.Spec.Validate(Json($$"""{"variant_ids":[{{ids}}]}""")).IsValid);
    }

    [Theory]
    [InlineData("""{"variant_ids":["not-a-guid","also-not"]}""")]
    [InlineData("""{"variant_ids":["00000000-0000-0000-0000-000000000000","11111111-1111-1111-1111-111111111111"]}""")]
    [InlineData("""{"variant_ids":"abc"}""")]
    [InlineData("""{"variant_ids":[1,2]}""")]
    public void Uuid_array_rejects_bad_items(string json)
        => Assert.False(CompareVariantsTool.Spec.Validate(Json(json)).IsValid);

    [Fact]
    public void Enum_and_length_errors_name_the_parameter()
    {
        ToolInputResult r = Def(new ToolParam("mode", ToolParamKind.String, "m", Enum: ["a", "b"])).Validate(Json("""{"mode":"c"}"""));
        Assert.Contains("'mode' phải là một trong: a, b.", r.Errors);
    }

    [Fact]
    public void Integer_far_outside_long_range_is_an_error_not_an_exception()
    {
        ToolInputResult r = SearchProductsTool.Spec.Validate(Json("""{"query":"x","max_price_vnd":1e30}"""));
        Assert.False(r.IsValid);
    }
}
