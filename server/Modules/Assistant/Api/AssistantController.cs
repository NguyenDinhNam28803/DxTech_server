using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using server.Infrastructure.Http;
using server.Modules.Assistant.Features;
using server.Modules.Assistant.Features.Chat;
using server.Modules.Assistant.Features.Conversations;
using server.Modules.Identity.Contracts;
using server.Shared.Results;

namespace server.Modules.Assistant.Api;

/// <summary>Trạng thái trợ lý cho web: có hiện widget không. <c>RequiresLogin</c> luôn true (B22).</summary>
public sealed record AssistantStatus(bool Enabled, bool RequiresLogin, string Notice);

public sealed record ChatRequest(Guid? ConversationId, string? Message);

/// <summary>
/// Trợ lý AI tư vấn sản phẩm (ADR-016, AI-1b). Controller phải <c>public</c> để MVC tìm thấy, còn các dịch vụ bên dưới là <c>internal</c>
/// (không để lộ kiểu nội bộ ra ngoài module) nên được lấy từ <c>RequestServices</c> trong thân action thay vì qua hàm tạo.
/// Tính năng tắt, hoặc vai trò không được phép ⇒ <b>404</b> (giấu như thể không có), trừ <c>status</c> luôn trả 200.
/// </summary>
[ApiController]
[Route("api/assistant")]
public sealed class AssistantController : ControllerBase
{
    private T Svc<T>() where T : notnull => HttpContext.RequestServices.GetRequiredService<T>();

    /// <summary>
    /// Công khai. Có access token thì trả theo vai trò của người đó; không có thì chỉ báo "bật" khi mọi vai trò đều được dùng.
    /// Cố ý tự xác thực thay vì <c>[Authorize]</c>: khách chưa đăng nhập vẫn phải nhận được câu trả lời "không hiện" thay vì 401.
    /// </summary>
    [HttpGet("status")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(AssistantStatus), StatusCodes.Status200OK)]
    public async Task<IActionResult> Status()
    {
        var access = Svc<AssistantAccess>();
        AuthenticateResult auth = await HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
        bool enabled = auth.Succeeded ? access.Allows(auth.Principal) : access.EnabledForAnonymous;
        return Ok(new AssistantStatus(enabled, RequiresLogin: true, access.Notice()));
    }

    /// <summary>
    /// Gửi một tin, nhận <c>text/event-stream</c> (thiết kế mục 8). Lỗi TRƯỚC khi mở stream là JSON như mọi endpoint khác
    /// (400/404/409/429/503); lỗi SAU khi mở là sự kiện <c>error</c> trong stream (HTTP đã 200, không đổi được nữa).
    /// </summary>
    [HttpPost("chat")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Chat([FromBody] ChatRequest request, CancellationToken ct)
    {
        if (!Svc<AssistantAccess>().Allows(User))
        {
            return NotFound();
        }

        Guid userId = UserId;
        if (Svc<ChatRateLimiter>().TryAcquire(userId) is { } wait)
        {
            return this.ToProblem(Error.TooManyRequests("rate_limited", "Bạn nhắn hơi nhanh. Vui lòng đợi một chút rồi thử lại.", wait));
        }

        int ping = Svc<IOptions<AssistantOptions>>().Value.SsePingSeconds;
        await using var sink = new SseChatSink(Response, TimeSpan.FromSeconds(ping));
        try
        {
            Result<ChatOutcome> result = await Svc<ChatService>().ChatAsync(new ChatCommand(userId, request.ConversationId, request.Message ?? ""), sink, ct);
            if (result.IsFailure)
            {
                // ChatService chỉ trả lỗi trước khi lưu tin khách (chưa mở stream). Nếu vì lý do nào đó đã mở rồi thì báo trong stream.
                return sink.Started
                    ? await FinishWithErrorAsync(sink, result.Error.Code, result.Error.Message, null)
                    : this.ToProblem(result.Error);
            }

            ChatOutcome outcome = result.Value;
            if (outcome.Failed)
            {
                await sink.ErrorAsync(outcome.ErrorCode!, outcome.ErrorMessage ?? "Có lỗi xảy ra. Vui lòng thử lại.", outcome.RetryAfterSeconds, CancellationToken.None);
            }
            else
            {
                await sink.DoneAsync(outcome.AssistantMessageId, outcome.StopReason, CancellationToken.None);
            }

            return new EmptyResult();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Khách đóng tab/huỷ: ChatService đã bỏ lượt dở và nhả khoá; không còn ai để ghi cho.
            return new EmptyResult();
        }
        catch (Exception ex) when (sink.Started)
        {
            Svc<ILogger<AssistantController>>().LogError(ex, "Lỗi không lường trước sau khi đã mở stream chat");
            return await FinishWithErrorAsync(sink, "assistant.internal", "Có lỗi xảy ra. Vui lòng thử lại sau.", null);
        }
    }

    /// <summary>Lịch sử hiển thị của một hội thoại của chính mình (chữ, không có nội dung thô của model).</summary>
    [HttpGet("conversations/{id:guid}")]
    [Authorize]
    [ProducesResponseType(typeof(ConversationView), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Conversation(Guid id, CancellationToken ct)
        => Svc<AssistantAccess>().Allows(User)
            ? this.ToActionResult(await Svc<ConversationHistoryHandler>().HandleAsync(UserId, id, ct))
            : NotFound();

    /// <summary>👍/👎 cho một câu trả lời của mình; gửi lại thì ghi đè.</summary>
    [HttpPost("messages/{id:guid}/feedback")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Feedback(Guid id, [FromBody] FeedbackRequest request, CancellationToken ct)
        => Svc<AssistantAccess>().Allows(User)
            ? this.ToActionResult(await Svc<FeedbackHandler>().HandleAsync(UserId, id, request, ct))
            : NotFound();

    private async Task<IActionResult> FinishWithErrorAsync(SseChatSink sink, string code, string message, int? retryAfter)
    {
        try
        {
            await sink.ErrorAsync(code, message, retryAfter, CancellationToken.None);
        }
        catch (Exception)
        {
            // Kết nối đã đứt — không còn gì để báo.
        }

        return new EmptyResult();
    }

    private Guid UserId => CurrentUser.IdOf(User) ?? throw new InvalidOperationException("Thiếu claim sub sau [Authorize].");
}

/// <summary>Số liệu sử dụng/chi phí của trợ lý (admin). Chưa có xem nội dung hội thoại — cần quyết định riêng về quyền riêng tư (AI-P).</summary>
[ApiController]
[Authorize(Policy = Policies.Admin)]
[Route("api/admin/assistant")]
public sealed class AdminAssistantController : ControllerBase
{
    [HttpGet("usage")]
    [ProducesResponseType(typeof(UsageView), StatusCodes.Status200OK)]
    public async Task<IActionResult> Usage(CancellationToken ct)
        => Ok(await HttpContext.RequestServices.GetRequiredService<UsageHandler>().HandleAsync(ct));
}
