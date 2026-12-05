using server.Modules.Assistant.Features;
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

        services.AddSingleton<AssistantRetention>();
        services.AddHostedService(sp => sp.GetRequiredService<AssistantRetention>());
        return services;
    }
}
