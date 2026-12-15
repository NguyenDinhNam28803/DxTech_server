using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Modules.Assistant.Features;
using server.Modules.Assistant.Features.Chat;
using server.Modules.Assistant.Features.Tools;
using server.Modules.Assistant.Jobs;
using server.Modules.Assistant.Llm;
using server.Modules.Catalog.Contracts;

namespace server.Modules.Assistant;

/// <summary>
/// Module Assistant (ADR-016): AI tư vấn sản phẩm — schema PostgreSQL <c>assistant</c>.
/// Chỉ đọc module khác qua Contracts (<see cref="ICatalogSearch"/>, <c>IVariantPricing</c>, <c>IStockQuery</c>,
/// <c>IOrderLookup</c>); không ghi dữ liệu nghiệp vụ của module khác.
/// </summary>
public static class AssistantModule
{
    public const string Schema = "assistant";

    public static IServiceCollection AddAssistantModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AssistantOptions>()
            .Bind(configuration.GetSection(AssistantOptions.SectionName))
            .PostConfigure(opts =>
            {
                // Hỗ trợ đọc ANTHROPIC_API_KEY chuẩn từ biến môi trường nếu Assistant:ApiKey bỏ trống.
                if (string.IsNullOrWhiteSpace(opts.ApiKey))
                {
                    opts.ApiKey = configuration["ANTHROPIC_API_KEY"] ?? "";
                }
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddHttpClient<AnthropicLlmClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(100);
        });
        services.AddScoped<ILlmClient>(sp => sp.GetRequiredService<AnthropicLlmClient>());

        // Đăng ký đủ 6 tool theo thứ tự cố định (ADR-016 §5: tiền tố tools không đổi giữa các lượt).
        services.AddSingleton<IAssistantTool, SearchProductsTool>();
        services.AddSingleton<IAssistantTool, GetProductTool>();
        services.AddSingleton<IAssistantTool, CompareVariantsTool>();
        services.AddSingleton<IAssistantTool, CheckStockTool>();
        services.AddSingleton<IAssistantTool, GetMyOrdersTool>();
        services.AddSingleton<IAssistantTool, HandoffToHumanTool>();
        services.AddSingleton<ToolRegistry>();

        services.AddSingleton<PromptBuilder>();
        services.AddSingleton(sp => new AssistantRateLimiter(sp.GetRequiredService<TimeProvider>()));

        services.AddScoped(sp => new ChatService(
            sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILlmClient>(),
            sp.GetRequiredService<ToolRegistry>(),
            sp.GetRequiredService<PromptBuilder>(),
            sp.GetRequiredService<ICatalogSearch>(),
            sp.GetRequiredService<IOptions<AssistantOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ChatService>>()));

        services.AddScoped<AssistantQueries>();

        services.AddSingleton<AssistantRetention>();
        services.AddHostedService(sp => sp.GetRequiredService<AssistantRetention>());
        return services;
    }
}
