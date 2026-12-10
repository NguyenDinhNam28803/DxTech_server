using System.Text.Json;
using Microsoft.Extensions.Options;
using server.Modules.Assistant.Features;
using server.Modules.Assistant.Features.Chat;
using server.Modules.Assistant.Features.Tools;
using server.Modules.Assistant.Llm;
using server.UnitTests.TestDoubles;

namespace server.UnitTests.Assistant;

/// <summary>AI-1a: các mảnh nhỏ quanh vòng chat — giá, giờ VN, giới hạn tần suất, bản tóm tắt catalog, dựng/đọc content blocks, cấu hình.</summary>
public class ChatSupportTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 3, 0, 0, TimeSpan.Zero);

    private static AssistantOptions Options(Action<AssistantOptions>? tweak = null)
    {
        var o = new AssistantOptions
        {
            Model = "m-main",
            Pricing =
            {
                ["m-main"] = new ModelPricing { InputPerMTok = 3m, OutputPerMTok = 15m, CacheReadPerMTok = 0.3m, CacheWritePerMTok = 3.75m },
                ["m-fallback"] = new ModelPricing { InputPerMTok = 1m, OutputPerMTok = 5m, CacheReadPerMTok = 0.1m, CacheWritePerMTok = 1.25m },
            },
        };
        tweak?.Invoke(o);
        return o;
    }

    // ---------- LlmPricing ----------

    [Fact]
    public void Cost_is_tokens_times_price_per_million_in_micro_usd()
    {
        // 1.000 input × $3/M = $0,003 = 3.000 µUSD; 100 output × $15/M = 1.500; 2.000 cache read × 0,3 = 600; 400 cache write × 3,75 = 1.500.
        long cost = LlmPricing.CostMicroUsd(Options(), "m-main", new LlmUsage(1000, 100, 2000, 400));
        Assert.Equal(3000 + 1500 + 600 + 1500, cost);
    }

    [Fact]
    public void Cost_uses_the_actual_model_price_and_falls_back_to_the_configured_model()
    {
        var usage = new LlmUsage(1_000_000, 0, 0, 0);
        Assert.Equal(1_000_000, LlmPricing.CostMicroUsd(Options(), "m-fallback", usage));
        Assert.Equal(3_000_000, LlmPricing.CostMicroUsd(Options(), "model-la-chua-co-gia", usage));
        Assert.Equal(0, LlmPricing.CostMicroUsd(new AssistantOptions(), "x", usage));
    }

    [Fact]
    public void Cost_rounds_up_so_the_estimate_is_never_below_the_real_value()
        => Assert.Equal(1, LlmPricing.CostMicroUsd(Options(), "m-fallback", new LlmUsage(0, 0, 1, 0))); // 0,1 µUSD → 1

    // ---------- giờ Việt Nam ----------

    [Theory]
    [InlineData("2026-12-09T16:59:59Z", "2026-12-09")]
    [InlineData("2026-12-09T17:00:00Z", "2026-12-10")] // 00:00 ngày 10 giờ VN
    [InlineData("2026-12-31T17:00:00Z", "2027-01-01")]
    public void Day_boundaries_follow_utc_plus_7(string utc, string expected)
        => Assert.Equal(DateOnly.Parse(expected), VietnamDay.Of(DateTimeOffset.Parse(utc)));

    [Fact]
    public void Next_start_is_local_midnight_and_the_wait_is_positive()
    {
        DateTimeOffset next = VietnamDay.NextStart(DateTimeOffset.Parse("2026-12-09T16:00:00Z")); // 23:00 giờ VN
        Assert.Equal(DateTimeOffset.Parse("2026-12-09T17:00:00Z"), next);
        Assert.True(next > DateTimeOffset.Parse("2026-12-09T16:00:00Z"));
    }

    // ---------- ChatRateLimiter ----------

    private static ChatRateLimiter Limiter(ManualTimeProvider time, int perMinute = 3, int perHour = 5)
        => new(Microsoft.Extensions.Options.Options.Create(Options(o => { o.MessagesPerMinute = perMinute; o.MessagesPerHour = perHour; })), time);

    [Fact]
    public void Rate_limiter_blocks_after_the_per_minute_quota_and_reports_the_wait()
    {
        var time = new ManualTimeProvider(T0);
        ChatRateLimiter limiter = Limiter(time);
        Guid user = Guid.NewGuid();

        Assert.Null(limiter.TryAcquire(user));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(limiter.TryAcquire(user));
        Assert.Null(limiter.TryAcquire(user));
        TimeSpan? wait = limiter.TryAcquire(user);

        Assert.NotNull(wait);
        Assert.InRange(wait!.Value.TotalSeconds, 49, 51); // tin đầu cách đây 10 giây ⇒ còn ~50 giây
        time.Advance(wait.Value + TimeSpan.FromMilliseconds(1));
        Assert.Null(limiter.TryAcquire(user));
    }

    [Fact]
    public void Rate_limiter_enforces_the_hourly_quota_and_separates_users()
    {
        var time = new ManualTimeProvider(T0);
        ChatRateLimiter limiter = Limiter(time, perMinute: 10, perHour: 5);
        Guid user = Guid.NewGuid();
        for (int i = 0; i < 5; i++)
        {
            Assert.Null(limiter.TryAcquire(user));
            time.Advance(TimeSpan.FromMinutes(2));
        }

        TimeSpan? wait = limiter.TryAcquire(user);
        Assert.NotNull(wait);
        Assert.InRange(wait!.Value.TotalMinutes, 49.9, 50.1); // tin đầu cách đây 10 phút
        Assert.Null(limiter.TryAcquire(Guid.NewGuid())); // người khác không bị ảnh hưởng

        time.Advance(TimeSpan.FromMinutes(51));
        Assert.Null(limiter.TryAcquire(user));
    }

    [Fact]
    public void Rate_limiter_prune_drops_users_with_no_recent_traffic()
    {
        var time = new ManualTimeProvider(T0);
        ChatRateLimiter limiter = Limiter(time);
        limiter.TryAcquire(Guid.NewGuid());
        Assert.Equal(0, limiter.Prune());
        time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, limiter.Prune());
    }

    // ---------- CatalogSummaryCache ----------

    [Fact]
    public async Task Summary_is_reloaded_at_most_every_ten_minutes()
    {
        var time = new ManualTimeProvider(T0);
        var cache = new CatalogSummaryCache(time);
        int loads = 0;
        Task<string> Load(CancellationToken _) => Task.FromResult($"v{++loads}");

        Assert.Equal("v1", await cache.GetAsync(Guid.NewGuid(), Load, default));
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal("v1", await cache.GetAsync(Guid.NewGuid(), Load, default));
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("v2", await cache.GetAsync(Guid.NewGuid(), Load, default));
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task A_conversation_keeps_its_first_summary_even_when_the_catalog_changes()
    {
        var time = new ManualTimeProvider(T0);
        var cache = new CatalogSummaryCache(time);
        int loads = 0;
        Task<string> Load(CancellationToken _) => Task.FromResult($"v{++loads}");
        Guid conversation = Guid.NewGuid();

        string first = await cache.GetAsync(conversation, Load, default);
        time.Advance(TimeSpan.FromHours(1));

        Assert.Equal(first, await cache.GetAsync(conversation, Load, default)); // tiền tố không đổi giữa chừng
        Assert.Equal("v2", await cache.GetAsync(Guid.NewGuid(), Load, default)); // hội thoại mới nhận bản mới
    }

    [Fact]
    public async Task Pinned_summaries_are_bounded_by_dropping_the_oldest_half()
    {
        var time = new ManualTimeProvider(T0);
        var cache = new CatalogSummaryCache(time);
        int loads = 0;
        Task<string> Load(CancellationToken _) => Task.FromResult($"v{++loads}");
        Guid oldest = Guid.NewGuid(), newest = Guid.Empty;

        await cache.GetAsync(oldest, Load, default); // v1, ghim lúc T0
        for (int i = 1; i < CatalogSummaryCache.MaxPinned; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1)); // sau ~30 phút bản hiện hành tự làm mới ⇒ các hội thoại sau nhận bản mới
            newest = Guid.NewGuid();
            await cache.GetAsync(newest, Load, default);
        }

        time.Advance(TimeSpan.FromSeconds(1));
        await cache.GetAsync(Guid.NewGuid(), Load, default); // vượt trần ⇒ bỏ nửa cũ nhất

        // Hội thoại cũ nhất bị bỏ ghim ⇒ nhận bản hiện hành (khác v1); hội thoại mới nhất vẫn giữ bản đã ghim.
        Assert.NotEqual("v1", await cache.GetAsync(oldest, Load, default));
        string pinnedNewest = await cache.GetAsync(newest, Load, default);
        Assert.Equal(pinnedNewest, await cache.GetAsync(newest, Load, default));
    }

    // ---------- ContentJson ----------

    [Fact]
    public void User_text_is_an_array_of_one_text_block_with_vietnamese_unescaped()
    {
        string json = ContentJson.UserText("Cần \"diệt virus\" cho 3 máy");
        Assert.Contains("diệt virus", json);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement block = Assert.Single(doc.RootElement.EnumerateArray());
        Assert.Equal("text", block.GetProperty("type").GetString());
        Assert.Equal("Cần \"diệt virus\" cho 3 máy", block.GetProperty("text").GetString());
    }

    [Fact]
    public void Tool_results_pair_up_in_order_and_mark_errors_only_when_true()
    {
        ToolRun[] runs =
        [
            new("toolu_1", "search_products", "{}", new ToolOutcome("{\"products\":[]}", false), 1),
            new("toolu_2", "get_product", "{}", ToolOutcome.Error("Không tìm thấy"), 1),
        ];
        using JsonDocument doc = JsonDocument.Parse(ContentJson.ToolResults(runs));
        JsonElement[] blocks = doc.RootElement.EnumerateArray().ToArray();
        Assert.Equal(["toolu_1", "toolu_2"], blocks.Select(b => b.GetProperty("tool_use_id").GetString()));
        Assert.All(blocks, b => Assert.Equal("tool_result", b.GetProperty("type").GetString()));
        Assert.False(blocks[0].TryGetProperty("is_error", out _));
        Assert.True(blocks[1].GetProperty("is_error").GetBoolean());
    }

    [Fact]
    public void Tool_uses_are_read_in_order_and_other_blocks_are_ignored()
    {
        const string raw = """
            [{"type":"thinking","thinking":"","signature":"x"},
             {"type":"text","text":"để mình tìm"},
             {"type":"tool_use","id":"toolu_a","name":"search_products","input":{"query":"office"}},
             {"type":"tool_use","id":"toolu_b","name":"get_product","input":{"slug":"x"}}]
            """;
        IReadOnlyList<ToolUseBlock> uses = ContentJson.ToolUses(raw);
        Assert.Equal(["toolu_a", "toolu_b"], uses.Select(u => u.Id));
        Assert.Equal("office", uses[0].Input.GetProperty("query").GetString());
        Assert.Equal("để mình tìm", ContentJson.DisplayText(raw));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[1,2,3]")]
    public void Unreadable_content_means_no_tool_uses_and_no_display_text(string raw)
    {
        Assert.Empty(ContentJson.ToolUses(raw));
        Assert.Null(ContentJson.DisplayText(raw));
    }

    // ---------- PromptBuilder ----------

    [Fact]
    public void Prompt_has_a_stable_prefix_with_one_cache_breakpoint_on_the_catalog_summary()
    {
        IReadOnlyList<LlmSystemBlock> a = PromptBuilder.Build("tóm tắt 1");
        IReadOnlyList<LlmSystemBlock> b = PromptBuilder.Build("tóm tắt 2");

        Assert.Equal(2, a.Count);
        Assert.Equal(PromptBuilder.Instructions, a[0].Text);
        Assert.Equal(a[0], b[0]); // khối hướng dẫn không phụ thuộc dữ liệu
        Assert.False(a[0].CacheBreakpoint);
        Assert.True(a[1].CacheBreakpoint);
    }

    [Fact]
    public void Instructions_contain_nothing_that_changes_per_request()
    {
        // Ngày giờ, số tiền, id, email làm hỏng cache tiền tố (thiết kế mục 7).
        Assert.DoesNotMatch(@"\d{4}-\d{2}-\d{2}", PromptBuilder.Instructions);
        Assert.DoesNotMatch(@"[0-9a-f]{8}-[0-9a-f]{4}-", PromptBuilder.Instructions);
        Assert.DoesNotContain("@", PromptBuilder.Instructions);
        Assert.Matches(@"^\d{4}-\d{2}-[a-z]$", PromptBuilder.Version);
    }

    [Fact]
    public void Every_declared_tool_has_a_status_label()
        => Assert.All(ToolRegistry.Definitions.Where(d => d.Name != HandoffToHumanTool.ToolName),
            d => Assert.NotEqual("Đang xử lý…", PromptBuilder.StatusText(d.Name)));

    // ---------- cấu hình ----------

    [Fact]
    public void Disabled_assistant_starts_without_a_model_but_enabled_one_requires_model_and_pricing()
    {
        var validator = new AssistantOptionsValidator();
        Assert.True(validator.Validate(null, new AssistantOptions()).Succeeded);

        ValidateOptionsResult noModel = validator.Validate(null, new AssistantOptions { Enabled = true });
        Assert.True(noModel.Failed);

        ValidateOptionsResult noPricing = validator.Validate(null, new AssistantOptions { Enabled = true, Model = "m-main" });
        Assert.True(noPricing.Failed);

        Assert.True(validator.Validate(null, Options(o => o.Enabled = true)).Succeeded);
    }

    [Fact]
    public void Invalid_effort_or_thinking_values_fail_validation()
    {
        var validator = new AssistantOptionsValidator();
        Assert.True(validator.Validate(null, Options(o => o.Effort = "turbo")).Failed);
        Assert.True(validator.Validate(null, Options(o => o.Thinking = "always")).Failed);
        Assert.True(validator.Validate(null, Options(o => { o.MessagesPerMinute = 100; o.MessagesPerHour = 10; })).Failed);
    }

    [Fact]
    public void Allowed_roles_default_to_staff_only_and_unknown_roles_fail_validation()
    {
        var validator = new AssistantOptionsValidator();
        Assert.Equal(["admin", "editor"], new AssistantOptions().AllowedRoles);
        Assert.True(validator.Validate(null, Options(o => o.AllowedRoles = [])).Succeeded);
        Assert.True(validator.Validate(null, Options(o => o.AllowedRoles = ["customer", "editor", "admin"])).Succeeded);
        Assert.True(validator.Validate(null, Options(o => o.AllowedRoles = ["Admin"])).Failed); // phân biệt hoa/thường như claim trong token
        Assert.True(validator.Validate(null, Options(o => o.AllowedRoles = ["superuser"])).Failed);
    }

    [Theory]
    [InlineData(true, "admin", true)]
    [InlineData(true, "editor", true)]
    [InlineData(true, "customer", false)]
    [InlineData(true, null, false)]
    [InlineData(false, "admin", false)]
    public void Access_requires_the_feature_on_an_authenticated_user_and_an_allowed_role(bool enabled, string? role, bool expected)
    {
        var access = new AssistantAccess(Microsoft.Extensions.Options.Options.Create(new AssistantOptions { Enabled = enabled }));
        var identity = new System.Security.Claims.ClaimsIdentity(
            role is null ? [] : [new System.Security.Claims.Claim("role", role)], authenticationType: "test");
        Assert.Equal(expected, access.Allows(new System.Security.Claims.ClaimsPrincipal(identity)));
    }

    [Fact]
    public void Anonymous_visitors_never_pass_the_gate_and_see_the_widget_only_when_every_role_is_allowed()
    {
        AssistantAccess Build(bool enabled, string[] roles) => new(Microsoft.Extensions.Options.Options.Create(new AssistantOptions { Enabled = enabled, AllowedRoles = roles }));
        var anonymous = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());

        Assert.False(Build(true, []).Allows(anonymous));
        Assert.False(Build(true, []).Allows(null));
        Assert.True(Build(true, []).EnabledForAnonymous);
        Assert.False(Build(true, ["admin"]).EnabledForAnonymous);
        Assert.False(Build(false, []).EnabledForAnonymous);
        Assert.True(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("role", "customer")], "test"))
            is var customer && Build(true, []).Allows(customer));
    }
}
