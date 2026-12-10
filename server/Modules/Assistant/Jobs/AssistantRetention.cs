using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Modules.Assistant.Features;
using server.Modules.Identity.Contracts;

namespace server.Modules.Assistant.Jobs;

/// <summary>
/// Xoá hội thoại không có tin mới quá <see cref="AssistantOptions.RetentionDays"/> ngày (ADR-016 §10), mỗi ngày một lần, theo
/// lô 500 hội thoại. Chỉ xoá ở <c>conversations</c>; messages / tool_calls / feedback đi theo <c>ON DELETE CASCADE</c> — role
/// <c>dxtechs_app</c> không có quyền DELETE trên hai bảng chỉ-thêm, và không cần (test quyền trong CI chứng minh).
/// <c>usage_daily</c> là số tổng hợp, không xoá. Lần đầu chạy sau 15 phút kể từ khi API khởi động.
/// <para>
/// Bước thứ hai: xoá hội thoại của tài khoản đã <c>disabled</c> (ẩn danh hoá theo NĐ 13). Tài khoản không bị xoá cứng nên
/// <c>ON DELETE CASCADE</c> không chạy; hội thoại là dữ liệu cá nhân nên không được ở lại tới hết hạn 90 ngày. Job duyệt các
/// <c>user_id</c> đang có hội thoại theo lô (keyset) và hỏi Identity qua <see cref="IDisabledAccounts"/> — không đọc thẳng
/// <c>identity.users</c>. Chi phí: một lượt quét <c>DISTINCT user_id</c> mỗi ngày, chấp nhận ở quy mô này.
/// </para>
/// </summary>
internal sealed class AssistantRetention(
    IServiceScopeFactory scopes, TimeProvider time, IOptions<AssistantOptions> options, ILogger<AssistantRetention> logger)
    : BackgroundService
{
    internal int BatchSize { get; init; } = 500;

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

    public async Task<int> RunOnceAsync(CancellationToken ct) =>
        await DeleteExpiredAsync(ct) + await DeleteOfDisabledAccountsAsync(ct);

    private async Task<int> DeleteExpiredAsync(CancellationToken ct)
    {
        DateTimeOffset cutoff = time.GetUtcNow() - TimeSpan.FromDays(options.Value.RetentionDays);
        int total = 0;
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

    private async Task<int> DeleteOfDisabledAccountsAsync(CancellationToken ct)
    {
        int total = 0;
        Guid after = Guid.Empty; // UUID toàn số 0 nhỏ nhất và không bao giờ là id thật (UUIDv7).
        while (true)
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            List<Guid> owners = await db.Database.SqlQuery<Guid>($"""
                SELECT DISTINCT user_id AS "Value"
                  FROM assistant.conversations
                 WHERE user_id > {after}
                 ORDER BY user_id
                 LIMIT {BatchSize}
                """).ToListAsync(ct);
            if (owners.Count == 0)
            {
                return total;
            }

            IReadOnlyList<Guid> disabled = await scope.ServiceProvider.GetRequiredService<IDisabledAccounts>()
                .FilterDisabledAsync(owners, ct);
            if (disabled.Count > 0)
            {
                Guid[] ids = [.. disabled];
                total += await db.Database.ExecuteSqlAsync($"DELETE FROM assistant.conversations WHERE user_id = ANY({ids})", ct);
            }

            if (owners.Count < BatchSize)
            {
                return total;
            }

            after = owners[^1];
        }
    }
}
