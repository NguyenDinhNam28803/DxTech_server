using server.Modules.Assistant.Features;

namespace server.Modules.Assistant.Llm;

/// <summary>
/// Ước tính chi phí một lượt gọi model bằng micro-USD (1 USD = 1_000_000 micro-USD) từ bảng giá cấu hình
/// <see cref="AssistantOptions.Pricing"/> (thiết kế mục 2.5, 10).
/// </summary>
internal static class AssistantPricing
{
    public const long MicroUsdPerUsd = 1_000_000L;

    public static long EstimateMicroUsd(
        LlmUsage usage,
        string actualModel,
        string configuredModel,
        IReadOnlyDictionary<string, ModelPricingOptions> pricing)
    {
        ModelPricingOptions? rate = null;
        if (!string.IsNullOrWhiteSpace(actualModel))
        {
            pricing.TryGetValue(actualModel, out rate);
        }

        if (rate is null && !string.IsNullOrWhiteSpace(configuredModel))
        {
            pricing.TryGetValue(configuredModel, out rate);
        }

        if (rate is null)
        {
            return 0;
        }

        // Giá cấu hình là USD / 1_000_000 token ⇒ 1 token có giá bằng đúng rate (tính theo micro-USD)!
        decimal microUsd =
            (usage.InputTokens * rate.InputPerMTok)
            + (usage.OutputTokens * rate.OutputPerMTok)
            + (usage.CacheReadTokens * rate.CacheReadPerMTok)
            + (usage.CacheWriteTokens * rate.CacheWritePerMTok);

        return Math.Max(0, (long)Math.Ceiling(microUsd));
    }

    public static long BudgetToMicroUsd(decimal dailyBudgetUsd)
        => (long)Math.Floor(dailyBudgetUsd * MicroUsdPerUsd);
}
