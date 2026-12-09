using server.Modules.Assistant.Features;

namespace server.Modules.Assistant.Llm;

/// <summary>
/// Chi phí ƯỚC TÍNH của một lượt, theo micro-USD (1 USD = 1.000.000) để cộng dồn bằng số nguyên. Chỉ để chạy trần ngày và tìm
/// hội thoại đắt; số thật nằm ở Console của nhà cung cấp.
/// </summary>
internal static class LlmPricing
{
    /// <summary>
    /// Model thực tế trả lời có thể khác model cấu hình (fallback phía server). Không có giá riêng thì dùng giá của model cấu hình;
    /// không có cả hai → 0 (trần ngày không bảo vệ được — <see cref="AssistantOptionsValidator"/> chặn từ lúc khởi động khi bật).
    /// </summary>
    public static long CostMicroUsd(AssistantOptions options, string model, LlmUsage usage)
    {
        if (!options.Pricing.TryGetValue(model, out ModelPricing? p) && !options.Pricing.TryGetValue(options.Model, out p))
        {
            return 0;
        }

        // Giá là USD / 1 triệu token ⇒ USD = tokens × giá / 1e6 ⇒ micro-USD = tokens × giá. Làm tròn lên: ước tính thà cao còn hơn thấp.
        decimal micro = usage.InputTokens * p.InputPerMTok
                        + usage.OutputTokens * p.OutputPerMTok
                        + usage.CacheReadTokens * p.CacheReadPerMTok
                        + usage.CacheWriteTokens * p.CacheWritePerMTok;
        return (long)Math.Ceiling(micro);
    }
}
