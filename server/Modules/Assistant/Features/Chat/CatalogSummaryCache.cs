using System.Collections.Concurrent;

namespace server.Modules.Assistant.Features.Chat;

/// <summary>
/// Tóm tắt catalog đặt trong system prompt (thiết kế mục 7). Hai quy tắc, đều để GIỮ NGUYÊN tiền tố giữa các lượt của một hội thoại:
/// <list type="number">
/// <item>Sinh lại tối đa mỗi 10 phút — mỗi lần đổi nội dung là một lần ghi cache mới (×1,25 giá input).</item>
/// <item>Hội thoại đang mở dùng tiếp bản tóm tắt đã dùng ở lượt đầu, dù catalog vừa đổi — tiền tố không đổi giữa chừng.</item>
/// </list>
/// Hạn chế đã biết: bản ghim nằm trong bộ nhớ tiến trình. Khởi động lại (deploy) làm hội thoại đang mở nhận bản tóm tắt hiện hành,
/// có thể khác bản cũ — chỉ tốn một lần miss cache (và khối thinking cũ có thể bị bỏ), không sai dữ liệu vì giá luôn lấy từ tool.
/// Muốn chặt hơn thì lưu hash tóm tắt vào <c>conversations</c> (cần migration) — để AI-P quyết theo số liệu.
/// </summary>
internal sealed class CatalogSummaryCache(TimeProvider time)
{
    public static readonly TimeSpan Refresh = TimeSpan.FromMinutes(10);
    public const int MaxPinned = 2000;

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, Pinned> pinned = new();
    private string? current;
    private DateTimeOffset loadedAt;

    private sealed record Pinned(string Summary, DateTimeOffset At);

    public async Task<string> GetAsync(Guid conversationId, Func<CancellationToken, Task<string>> load, CancellationToken ct)
    {
        if (pinned.TryGetValue(conversationId, out Pinned? existing))
        {
            return existing.Summary;
        }

        string summary = await CurrentAsync(load, ct);
        DateTimeOffset now = time.GetUtcNow();
        if (pinned.Count >= MaxPinned)
        {
            // Bỏ nửa số bản ghim cũ nhất: hội thoại bị bỏ chỉ mất một lần miss cache, không sai gì.
            foreach (Guid key in pinned.OrderBy(kv => kv.Value.At).Take(MaxPinned / 2).Select(kv => kv.Key).ToList())
            {
                pinned.TryRemove(key, out _);
            }
        }

        return pinned.GetOrAdd(conversationId, new Pinned(summary, now)).Summary;
    }

    private async Task<string> CurrentAsync(Func<CancellationToken, Task<string>> load, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            DateTimeOffset now = time.GetUtcNow();
            if (current is null || now - loadedAt >= Refresh)
            {
                current = await load(ct);
                loadedAt = now;
            }

            return current;
        }
        finally
        {
            gate.Release();
        }
    }
}
