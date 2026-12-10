using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using server.Modules.Assistant.Features.Tools;

namespace server.Modules.Assistant.Features.Chat;

/// <summary>
/// Ghi các sự kiện của một lượt chat ra response dạng <c>text/event-stream</c> (thiết kế mục 8). Header chỉ được gửi ở sự kiện
/// <c>meta</c> đầu tiên — trước đó mọi lỗi vẫn trả JSON/ProblemDetails bình thường. Mọi lần ghi đi qua một khoá vì có thêm tác vụ gửi
/// <c>: ping</c> định kỳ chạy song song với vòng lặp chat.
/// </summary>
internal sealed class SseChatSink(HttpResponse response, TimeSpan pingInterval) : IChatSink, IAsyncDisposable
{
    // Tiếng Việt giữ nguyên chữ thay vì \uXXXX — ngắn hơn và dễ đọc khi gỡ lỗi; vẫn là JSON hợp lệ. JSON một dòng nên không phá khung SSE.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource pingStop = new();
    private Task? pinger;

    public bool Started { get; private set; }

    public async Task StartedAsync(Guid conversationId, Guid userMessageId, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "text/event-stream; charset=utf-8";
            response.Headers.CacheControl = "no-cache";
            response.Headers["X-Accel-Buffering"] = "no"; // lớp bảo vệ thứ hai nếu Nginx thiếu location riêng
            response.HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            Started = true;
            await WriteLockedAsync("meta", new { conversationId, messageId = userMessageId }, ct);
        }
        finally
        {
            gate.Release();
        }

        pinger = PingAsync(pingStop.Token);
    }

    public Task StatusAsync(string text, CancellationToken ct) => WriteAsync("status", new { text }, ct);

    public Task DeltaAsync(string text, CancellationToken ct) => WriteAsync("delta", new { text }, ct);

    public Task CardAsync(ProductCard card, CancellationToken ct) => WriteAsync("card", card, ct);

    public Task HandoffAsync(string summary, CancellationToken ct) => WriteAsync("handoff", new { summary }, ct);

    public Task NoticeAsync(string code, string text, CancellationToken ct) => WriteAsync("notice", new { code, text }, ct);

    public Task DoneAsync(Guid? messageId, string stopReason, CancellationToken ct) => WriteAsync("done", new { messageId, stopReason }, ct);

    public Task ErrorAsync(string code, string message, int? retryAfterSeconds, CancellationToken ct)
        => WriteAsync("error", new { code, message, retryAfterSeconds }, ct);

    private async Task WriteAsync(string name, object data, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            await WriteLockedAsync(name, data, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task WriteLockedAsync(string name, object data, CancellationToken ct)
    {
        await response.WriteAsync($"event: {name}\ndata: {JsonSerializer.Serialize(data, Json)}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

    private async Task PingAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(pingInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await gate.WaitAsync(ct);
                try
                {
                    await response.WriteAsync(": ping\n\n", ct);
                    await response.Body.FlushAsync(ct);
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Khách đã ngắt: vòng chat sẽ tự thấy qua RequestAborted; ping không có gì phải báo.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await pingStop.CancelAsync();
        if (pinger is not null)
        {
            await pinger;
        }

        pingStop.Dispose();
        gate.Dispose();
    }
}
