using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Modules.Assistant.Domain;
using server.Modules.Assistant.Features;
using server.Modules.Identity.Contracts;

namespace server.Modules.Assistant.Jobs;

/// <summary>
/// Xoá hội thoại không có tin mới quá <see cref="AssistantOptions.RetentionDays"/> ngày (ADR-016 §10), mỗi ngày một lần, theo
/// lô 500 hội thoại. Chỉ xoá ở <c>conversations</c>; messages / tool_calls / feedback đi theo <c>ON DELETE CASCADE</c> — role
/// <c>dxtechs_app</c> không có quyền DELETE trên hai bảng chỉ-thêm, và không cần (test quyền trong CI chứng minh).
/// <c>usage_daily</c> là số tổng hợp, không xoá. Lần đầu chạy sau 15 phút kể từ khi API khởi động.
/// </summary>
internal sealed class AssistantRetention(
    IServiceScopeFactory scopes, TimeProvider time, IOptions<AssistantOptions> options, ILogger<AssistantRetention> logger)
    : BackgroundService
{
    private const int BatchSize = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(15), time, stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromDays(1), time);
            do
            {
                try
                {
                    int deleted = await RunOnceAsync(stoppingToken);
                    if (deleted > 0)
                    {
                        logger.LogInformation("Assistant retention: deleted {Count} conversation(s)", deleted);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Assistant retention failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // API đang dừng.
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        DateTimeOffset cutoff = now - TimeSpan.FromDays(options.Value.RetentionDays);

        // Nhả khoá busy_until bị treo quá hạn nếu process dừng đột ngột giữa chừng (thiết kế mục 5).
        await using (AsyncServiceScope unlockScope = scopes.CreateAsyncScope())
        {
            AppDbContext unlockDb = unlockScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await unlockDb.Database.ExecuteSqlAsync($"""
                UPDATE assistant.conversations
                   SET busy_until = NULL
                 WHERE busy_until IS NOT NULL AND busy_until < {now}
                """, ct);
        }

        int total = 0;

        // Xoá hội thoại của tài khoản đã bị ẩn danh hoá (status = disabled — không xoá cứng nên CASCADE không chạy, thiết kế mục 2.7).
        await using (AsyncServiceScope disabledScope = scopes.CreateAsyncScope())
        {
            AppDbContext disabledDb = disabledScope.ServiceProvider.GetRequiredService<AppDbContext>();
            IUserDirectory users = disabledScope.ServiceProvider.GetRequiredService<IUserDirectory>();

            List<Guid> ownerIds = await disabledDb.Set<Conversation>()
                .AsNoTracking()
                .Select(c => c.UserId)
                .Distinct()
                .ToListAsync(ct);

            if (ownerIds.Count > 0)
            {
                IReadOnlyList<Guid> disabledIds = await users.GetDisabledUserIdsAsync(ownerIds, ct);
                if (disabledIds.Count > 0)
                {
                    Guid[] disabledArray = disabledIds.ToArray();
                    while (true)
                    {
                        int removed = await disabledDb.Database.ExecuteSqlAsync($"""
                            DELETE FROM assistant.conversations
                             WHERE id IN (SELECT id FROM assistant.conversations
                                           WHERE user_id = ANY({disabledArray})
                                           LIMIT {BatchSize})
                            """, ct);
                        total += removed;
                        if (removed < BatchSize)
                        {
                            break;
                        }
                    }
                }
            }
        }

        while (true)
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            int n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM assistant.conversations
                 WHERE id IN (SELECT id FROM assistant.conversations
                               WHERE last_message_at < {cutoff}
                               LIMIT {BatchSize})
                """, ct);
            total += n;
            if (n < BatchSize)
            {
                return total;
            }
        }
    }
}
