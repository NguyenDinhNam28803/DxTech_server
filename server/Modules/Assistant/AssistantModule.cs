using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using server.Modules.Assistant.Llm;
using server.Modules.Assistant.Features;
using server.Modules.Assistant.Features.Chat;
using server.Modules.Assistant.Features.Conversations;
using server.Modules.Assistant.Features.Tools;
using server.Modules.Assistant.Jobs;

namespace server.Modules.Assistant;

/// <summary>
/// Module Assistant (ADR-016): AI tư vấn sản phẩm — schema PostgreSQL <c>assistant</c>. AI-0c: bảng + quyền + job xoá theo hạn;
/// AI-1a: <c>ILlmClient</c>, vòng lặp tool; AI-1b: <c>POST /api/assistant/chat</c> (SSE). Thiết kế:
/// <c>docs/design/ai-assistant-module.md</c>. Chỉ đọc module khác qua Contracts.
/// </summary>
public static class AssistantModule
{
    public const string Schema = "assistant";

    public static IServiceCollection AddAssistantModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AssistantOptions>()
            .Bind(configuration.GetSection(AssistantOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<AssistantOptions>, AssistantOptionsValidator>();

        // AI-1a: tool, vòng lặp chat, trần chi phí, giới hạn tốc độ. ILlmClient chưa đăng ký ở đây — bản thật (SDK) vào ở bước
        // "eval thật" sau B10; AI-1b mới có endpoint dùng ChatService.
        services.AddScoped<IAssistantTool, SearchProductsTool>();
        services.AddScoped<IAssistantTool, GetProductTool>();
        services.AddScoped<IAssistantTool, CompareVariantsTool>();
        services.AddScoped<IAssistantTool, CheckStockTool>();
        services.AddScoped<IAssistantTool, GetMyOrdersTool>();
        services.AddScoped<IAssistantTool, HandoffToHumanTool>();
        services.TryAddSingleton<ILlmClient, UnconfiguredLlmClient>();
        services.AddSingleton<ToolExecutor>();
        services.AddSingleton<CatalogSummaryCache>();
        services.AddSingleton<ChatRateLimiter>();
        services.AddScoped<DailyBudget>();
        services.AddScoped<ChatService>();

        // AI-1b: điểm vào HTTP (AssistantController lấy các dịch vụ này từ RequestServices vì chúng là internal).
        services.AddSingleton<AssistantAccess>();
        services.AddScoped<ConversationHistoryHandler>();
        services.AddScoped<FeedbackHandler>();
        services.AddScoped<UsageHandler>();

        services.AddSingleton<AssistantRetention>();
        services.AddHostedService(sp => sp.GetRequiredService<AssistantRetention>());
        return services;
    }
}
