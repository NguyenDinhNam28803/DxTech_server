using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Modules.Assistant.Domain;

namespace server.Modules.Assistant.Features.Chat;

/// <summary>Giờ Việt Nam (UTC+7, không có giờ mùa hè) — "ngày" của trần chi phí và <c>usage_daily</c>. Offset cố định, không cần tzdata trong container.</summary>
internal static class VietnamDay
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(7);

    public static DateOnly Of(DateTimeOffset instant) => DateOnly.FromDateTime(instant.ToOffset(Offset).DateTime);

    /// <summary>Thời điểm bắt đầu ngày kế tiếp (giờ VN) — khi trần ngày được đặt lại.</summary>
    public static DateTimeOffset NextStart(DateTimeOffset instant)
    {
        DateTimeOffset local = instant.ToOffset(Offset);
        return new DateTimeOffset(local.Date.AddDays(1), Offset);
    }
}

/// <summary>
/// Trần chi phí ngày (ADR-016 §8): tổng <c>cost_micro_usd</c> của <c>usage_daily</c> hôm nay (giờ VN) ≥ <c>DailyBudgetUsd</c> ⇒ tạm ngưng
/// tới hết ngày. Có thể vượt trần một chút (bằng số request đang chạy song song) — chấp nhận để khỏi cần khoá toàn cục.
/// </summary>
internal sealed class DailyBudget(AppDbContext db, IOptions<AssistantOptions> options, TimeProvider time)
{
    public async Task<bool> IsExhaustedAsync(CancellationToken ct)
    {
        DateOnly today = VietnamDay.Of(time.GetUtcNow());
        long spent = await db.Set<UsageDaily>().AsNoTracking()
            .Where(u => u.Day == today)
            .SumAsync(u => u.CostMicroUsd, ct);
        return spent >= (long)(options.Value.DailyBudgetUsd * 1_000_000m);
    }
}

/// <summary>
/// Giới hạn tin nhắn theo tài khoản: <c>MessagesPerMinute</c> và <c>MessagesPerHour</c> (cửa sổ trượt, trong bộ nhớ).
/// Bắt buộc đăng nhập (B22) nên khoá theo user id — không cần IP. Một process duy nhất (VPS hiện tại); nếu sau này chạy nhiều
/// instance thì chuyển sang kho dùng chung.
/// </summary>
internal sealed class ChatRateLimiter(IOptions<AssistantOptions> options, TimeProvider time)
{
    private readonly ConcurrentDictionary<Guid, Queue<DateTimeOffset>> hits = new();

    /// <summary>Ghi nhận một tin. Trả <c>null</c> nếu được phép; ngược lại là thời gian phải chờ.</summary>
    public TimeSpan? TryAcquire(Guid userId)
    {
        DateTimeOffset now = time.GetUtcNow();
        Queue<DateTimeOffset> q = hits.GetOrAdd(userId, _ => new Queue<DateTimeOffset>());
        lock (q)
        {
            while (q.Count > 0 && now - q.Peek() >= TimeSpan.FromHours(1))
            {
                q.Dequeue();
            }

            AssistantOptions o = options.Value;
            if (q.Count >= o.MessagesPerHour)
            {
                return TimeSpan.FromHours(1) - (now - q.Peek());
            }

            DateTimeOffset[] recent = q.Where(t => now - t < TimeSpan.FromMinutes(1)).ToArray();
            if (recent.Length >= o.MessagesPerMinute)
            {
                return TimeSpan.FromMinutes(1) - (now - recent[0]);
            }

            q.Enqueue(now);
            return null;
        }
    }

    /// <summary>Dọn người dùng không còn dấu vết (gọi định kỳ hoặc khi khởi động lại là đủ — bộ nhớ nhỏ).</summary>
    public int Prune()
    {
        DateTimeOffset now = time.GetUtcNow();
        int removed = 0;
        foreach (KeyValuePair<Guid, Queue<DateTimeOffset>> kv in hits)
        {
            bool empty;
            lock (kv.Value)
            {
                empty = kv.Value.Count == 0 || (now - kv.Value.Peek() >= TimeSpan.FromHours(1) && now - kv.Value.Last() >= TimeSpan.FromHours(1));
            }

            if (empty && hits.TryRemove(kv.Key, out _))
            {
                removed++;
            }
        }

        return removed;
    }
}
