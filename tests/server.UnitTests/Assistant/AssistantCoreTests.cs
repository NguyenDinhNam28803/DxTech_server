using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using server.Modules.Assistant.Features;
using server.Modules.Assistant.Features.Chat;
using server.Modules.Assistant.Features.Tools;
using server.Modules.Assistant.Llm;
using server.UnitTests.TestDoubles;

namespace server.UnitTests.Assistant;

public class AssistantCoreTests
{
    [Fact]
    public void AssistantPricing_estimates_micro_usd_correctly()
    {
        var pricing = new Dictionary<string, ModelPricingOptions>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-opus"] = new()
            {
                InputPerMTok = 15m,
                OutputPerMTok = 75m,
                CacheReadPerMTok = 1.5m,
                CacheWritePerMTok = 18.75m,
            },
        };

        var usage = new LlmUsage(InputTokens: 1000, OutputTokens: 200, CacheReadTokens: 4000, CacheWriteTokens: 500);
        long cost = AssistantPricing.EstimateMicroUsd(usage, "claude-opus", "claude-opus", pricing);

        // 1000*15 + 200*75 + 4000*1.5 + 500*18.75 = 15000 + 15000 + 6000 + 9375 = 45375 micro-USD
        Assert.Equal(45_375L, cost);
        Assert.Equal(10_000_000L, AssistantPricing.BudgetToMicroUsd(10m));
    }

    [Fact]
    public void AssistantOptions_fail_fast_when_enabled_without_required_fields()
    {
        var disabled = new AssistantOptions { Enabled = false };
        Assert.Empty(disabled.Validate(new ValidationContext(disabled)));

        var enabledMissing = new AssistantOptions { Enabled = true };
        List<ValidationResult> errors = enabledMissing.Validate(new ValidationContext(enabledMissing)).ToList();
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(AssistantOptions.Model)));
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(AssistantOptions.ApiKey)));

        var enabledValid = new AssistantOptions
        {
            Enabled = true,
            Model = "test-model",
            ApiKey = "sk-test",
            Effort = "low",
            Thinking = "adaptive",
            Pricing = new() { ["test-model"] = new() { InputPerMTok = 3m, OutputPerMTok = 15m } },
        };
        Assert.Empty(enabledValid.Validate(new ValidationContext(enabledValid)));
    }

    [Fact]
    public void RateLimiter_enforces_per_minute_and_recovers_after_window()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 3, 0, 0, TimeSpan.Zero));
        var limiter = new AssistantRateLimiter(clock);
        Guid userId = Guid.NewGuid();

        for (int i = 0; i < AssistantRateLimiter.MaxPerMinute; i++)
        {
            Assert.True(limiter.TryAcquire(userId, out _));
        }

        Assert.False(limiter.TryAcquire(userId, out TimeSpan wait));
        Assert.True(wait >= TimeSpan.FromSeconds(59));

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(limiter.TryAcquire(userId, out _));
    }

    [Fact]
    public void ToolInputValidator_validates_platforms_and_guid_lists()
    {
        using JsonDocument doc = JsonDocument.Parse("""
            {
              "platform": "Windows",
              "bad_platform": "xbox",
              "ids": ["01930000-0000-7000-8000-000000000001", "01930000-0000-7000-8000-000000000002"],
              "bad_ids": ["not-a-guid"]
            }
            """);

        Assert.True(ToolInputValidator.TryGetOptionalPlatform(doc.RootElement, "platform", out string? p, out _));
        Assert.Equal("windows", p);

        Assert.False(ToolInputValidator.TryGetOptionalPlatform(doc.RootElement, "bad_platform", out _, out _));

        Assert.True(ToolInputValidator.TryGetGuidList(doc.RootElement, "ids", 2, 4, out List<Guid> ids, out _));
        Assert.Equal(2, ids.Count);

        Assert.False(ToolInputValidator.TryGetGuidList(doc.RootElement, "bad_ids", 1, 4, out _, out _));
    }

    [Fact]
    public void BuildRequestJson_preserves_prefix_order_and_raw_thinking_blocks()
    {
        string rawAssistantBlocks = """[{"type":"thinking","thinking":"step 1","signature":"sig_abc"},{"type":"text","text":"Chào bạn"}]""";
        var req = new LlmRequest(
            Model: "test-opus",
            SystemInstructions: "Hướng dẫn cố định",
            CatalogSummary: "Danh mục sản phẩm",
            Tools: [new SearchProductsTool().Definition],
            History:
            [
                new StoredTurn("user", """[{"type":"text","text":"Có Office không?"}]"""),
                new StoredTurn("assistant", rawAssistantBlocks),
            ],
            Effort: "low",
            Thinking: LlmThinkingMode.Adaptive,
            MaxTokens: 8192,
            UseServerFallback: true);

        string json = AnthropicLlmClient.BuildRequestJson(req);
        int toolsIdx = json.IndexOf("\"tools\"", StringComparison.Ordinal);
        int systemIdx = json.IndexOf("\"system\"", StringComparison.Ordinal);
        int messagesIdx = json.IndexOf("\"messages\"", StringComparison.Ordinal);

        Assert.True(toolsIdx > 0 && toolsIdx < systemIdx && systemIdx < messagesIdx);
        Assert.Contains("\"cache_control\":{\"type\":\"ephemeral\"}", json);
        Assert.Contains("\"signature\":\"sig_abc\"", json);
        Assert.Contains("\"fallbacks\":\"default\"", json);
        Assert.Contains("\"effort\":\"low\"", json);
    }

    [Fact]
    public async Task HandoffToHumanTool_returns_handoff_summary_without_errors()
    {
        var tool = new HandoffToHumanTool();
        using JsonDocument okInput = JsonDocument.Parse("""{"summary":"Khách cần báo giá 50 bản quyền Office cho công ty"}""");
        var ctx = new ToolExecutionContext(Guid.NewGuid(), Guid.NewGuid());

        ToolExecutionResult res = await tool.ExecuteAsync(okInput.RootElement, ctx, null!, CancellationToken.None);
        Assert.False(res.IsError);
        Assert.Equal("Khách cần báo giá 50 bản quyền Office cho công ty", res.HandoffSummary);

        using JsonDocument emptyInput = JsonDocument.Parse("""{"summary":"   "}""");
        ToolExecutionResult err = await tool.ExecuteAsync(emptyInput.RootElement, ctx, null!, CancellationToken.None);
        Assert.True(err.IsError);
        Assert.Null(err.HandoffSummary);
    }
}
