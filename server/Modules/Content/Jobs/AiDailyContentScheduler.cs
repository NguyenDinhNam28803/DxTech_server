using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Modules.Content.Domain;
using server.Modules.Content.Features;
using server.Modules.Content.Features.Ai;
using server.Shared.Results;

namespace server.Modules.Content.Jobs;

/// <summary>
/// Bộ lập lịch tự động lên bài bằng Gemini hằng ngày theo khung giờ Việt Nam (<c>UTC+7</c>) do Admin cấu hình.
/// Mọi bài viết sinh ra đều vào hàng chờ <c>pending_review</c> để Admin kiểm duyệt trước khi xuất bản.
/// </summary>
internal sealed class AiDailyContentScheduler(
    IServiceScopeFactory scopes,
    TimeProvider time,
    IOptions<ContentOptions> options,
    ILogger<AiDailyContentScheduler> logger) : BackgroundService
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), time, stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15), time);
            do
            {
                try
                {
                    await TickAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "AI daily content scheduler tick failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // API đang dừng.
        }
    }

    public async Task<int> TickAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Ai.ApiKey))
        {
            return 0;
        }

        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        EditorialStandard? std = await db.Set<EditorialStandard>()
            .SingleOrDefaultAsync(s => s.Id == EditorialStandard.DefaultId, ct);
        if (std is null || !std.DailyEnabled)
        {
            return 0;
        }

        DateTimeOffset utcNow = time.GetUtcNow();
        DateTimeOffset vnNow = utcNow.ToOffset(VietnamOffset);
        if (vnNow.Hour < std.DailyHourVn)
        {
            return 0;
        }

        DateOnly vnToday = DateOnly.FromDateTime(vnNow.DateTime);
        DateTimeOffset vnStartOfDayUtc = new DateTimeOffset(vnToday.ToDateTime(TimeOnly.MinValue), VietnamOffset).ToUniversalTime();
        DateTimeOffset vnEndOfDayUtc = vnStartOfDayUtc.AddDays(1);

        int generatedToday = await db.Set<Post>().IgnoreQueryFilters()
            .CountAsync(p => p.Source == PostSource.AiDaily
                             && p.CreatedAt >= vnStartOfDayUtc
                             && p.CreatedAt < vnEndOfDayUtc, ct);

        int remaining = std.DailyQuota - generatedToday;
        if (remaining <= 0)
        {
            return 0;
        }

        GeminiContentGenerator generator = scope.ServiceProvider.GetRequiredService<GeminiContentGenerator>();
        int created = 0;

        for (int slot = 0; slot < remaining; slot++)
        {
            AiTopicItem? nextTopic = await db.Set<AiTopicItem>()
                .Where(x => x.Status == AiTopicStatus.Queued && (x.ScheduledFor == null || x.ScheduledFor <= vnToday))
                .OrderByDescending(x => x.Priority)
                .ThenBy(x => x.CreatedAt)
                .FirstOrDefaultAsync(ct);

            if (nextTopic is null && !std.AutoSuggestTopicWhenQueueEmpty)
            {
                break;
            }

            Result<GeneratedAiPostResult> res = await generator.GenerateAsync(
                new GenerateAiPostCommand(QueueItemId: nextTopic?.Id),
                triggeredByUserId: null,
                ct);

            if (res.IsFailure)
            {
                logger.LogWarning("AI daily generation stopped on slot {Slot}: {Error}", slot + 1, res.Error.Message);
                break;
            }

            created++;
        }

        if (created > 0)
        {
            std.LastDailyRunAt = time.GetUtcNow();
            await db.SaveChangesAsync(ct);
            logger.LogInformation("AI daily scheduler created {Count} pending_review article(s) for {Date}", created, vnToday);
        }

        return created;
    }
}
