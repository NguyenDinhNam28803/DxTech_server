using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using server.Modules.Assistant.Features.Tools;

namespace server.Modules.Assistant.Features.Chat;

/// <summary>
/// Ghi luồng Server-Sent Events (SSE) cho <c>POST /api/assistant/chat</c> (ADR-016 §9, thiết kế mục 8).
/// Có khoá tuần tự hoá ghi và timer <c>: ping</c> mỗi 15 giây để Nginx/proxy không ngắt kết nối khi chờ tool.
/// </summary>
internal sealed class SseWriter : IChatStreamSink, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    private readonly HttpResponse response;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly CancellationTokenSource pingCts = new();
    private readonly Task pingTask;

    public SseWriter(HttpResponse response)
    {
        this.response = response;
        this.response.StatusCode = StatusCodes.Status200OK;
        this.response.ContentType = "text/event-stream; charset=utf-8";
        this.response.Headers.CacheControl = "no-cache";
        this.response.Headers["X-Accel-Buffering"] = "no";

        pingTask = RunKeepAliveAsync(pingCts.Token);
    }

    public Task OnMetaAsync(Guid conversationId, Guid userMessageId, CancellationToken ct)
        => WriteEventAsync("meta", new { conversationId, messageId = userMessageId }, ct);

    public Task OnStatusAsync(string text, CancellationToken ct)
        => WriteEventAsync("status", new { text }, ct);

    public Task OnDeltaAsync(string text, CancellationToken ct)
        => WriteEventAsync("delta", new { text }, ct);

    public Task OnCardAsync(AssistantProductCard card, CancellationToken ct)
        => WriteEventAsync("card", card, ct);

    public Task OnHandoffAsync(string summary, CancellationToken ct)
        => WriteEventAsync("handoff", new { summary }, ct);

    public Task OnNoticeAsync(string code, string text, CancellationToken ct)
        => WriteEventAsync("notice", new { code, text }, ct);

    public Task OnDoneAsync(Guid? assistantMessageId, string stopReason, CancellationToken ct)
        => WriteEventAsync("done", new { messageId = assistantMessageId, stopReason }, ct);

    public Task OnErrorAsync(string code, string message, int? retryAfterSeconds, CancellationToken ct)
        => WriteEventAsync("error", new { code, message, retryAfterSeconds }, ct);

    private async Task WriteEventAsync(string eventName, object data, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(data, JsonOptions);
        string payload = $"event: {eventName}\ndata: {json}\n\n";

        await writeLock.WaitAsync(ct);
        try
        {
            await response.WriteAsync(payload, ct);
            await response.Body.FlushAsync(ct);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private async Task RunKeepAliveAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(ct))
            {
                await writeLock.WaitAsync(ct);
                try
                {
                    await response.WriteAsync(": ping\n\n", ct);
                    await response.Body.FlushAsync(ct);
                }
                finally
                {
                    writeLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stream đã kết thúc.
        }
        catch
        {
            // Kết nối client đã đóng.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await pingCts.CancelAsync();
        try
        {
            await pingTask;
        }
        catch
        {
            // Bỏ qua lỗi khi đóng.
        }

        pingCts.Dispose();
        writeLock.Dispose();
    }
}
