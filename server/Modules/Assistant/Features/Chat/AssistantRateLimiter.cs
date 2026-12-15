using System.Collections.Concurrent;

namespace server.Modules.Assistant.Features.Chat;

/// <summary>
/// Giới hạn tần suất chat theo tài khoản (ADR-016 §8): 10 tin/phút và 60 tin/giờ.
/// Dùng <see cref="TimeProvider"/> để kiểm thử ổn định không cần chờ thời gian thật.
/// </summary>
public sealed class AssistantRateLimiter
{
    public const int MaxPerMinute = 10;
    public const int MaxPerHour = 60;

    private readonly TimeProvider time;
    private readonly ConcurrentDictionary<Guid, UserWindow> windows = new();

    internal AssistantRateLimiter(TimeProvider time)
    {
        this.time = time;
    }

    public bool TryAcquire(Guid userId, out TimeSpan retryAfter)
    {
        DateTimeOffset now = time.GetUtcNow();
        UserWindow window = windows.GetOrAdd(userId, _ => new UserWindow());

        lock (window)
        {
            DateTimeOffset hourAgo = now - TimeSpan.FromHours(1);
            while (window.Timestamps.Count > 0 && window.Timestamps.Peek() <= hourAgo)
            {
                window.Timestamps.Dequeue();
            }

            if (window.Timestamps.Count >= MaxPerHour)
            {
                DateTimeOffset oldest = window.Timestamps.Peek();
                retryAfter = oldest + TimeSpan.FromHours(1) - now;
                if (retryAfter < TimeSpan.FromSeconds(1))
                {
                    retryAfter = TimeSpan.FromSeconds(1);
                }

                return false;
            }

            DateTimeOffset minuteAgo = now - TimeSpan.FromMinutes(1);
            int inLastMinute = 0;
            DateTimeOffset? oldestInMinute = null;
            foreach (DateTimeOffset ts in window.Timestamps)
            {
                if (ts > minuteAgo)
                {
                    inLastMinute++;
                    oldestInMinute ??= ts;
                }
            }

            if (inLastMinute >= MaxPerMinute)
            {
                retryAfter = oldestInMinute!.Value + TimeSpan.FromMinutes(1) - now;
                if (retryAfter < TimeSpan.FromSeconds(1))
                {
                    retryAfter = TimeSpan.FromSeconds(1);
                }

                return false;
            }

            window.Timestamps.Enqueue(now);
            retryAfter = TimeSpan.Zero;
            return true;
        }
    }

    private sealed class UserWindow
    {
        public Queue<DateTimeOffset> Timestamps { get; } = new();
    }
}
