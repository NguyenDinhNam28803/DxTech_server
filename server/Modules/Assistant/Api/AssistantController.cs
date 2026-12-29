using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using server.Infrastructure.Http;
using server.Modules.Assistant.Features;
using server.Modules.Assistant.Features.Chat;
using server.Modules.Identity.Contracts;
using server.Shared.Results;

namespace server.Modules.Assistant.Api;

/// <summary>
/// API công khai & người dùng đăng nhập của module Assistant (ADR-016, thiết kế mục 3).
/// Bắt buộc đăng nhập cho chat/lịch sử/feedback; khi cờ <c>Assistant:Enabled</c> tắt hoặc role không được phép ⇒ trả 404.
/// </summary>
[ApiController]
[Route("api/assistant")]
public sealed class AssistantController : ControllerBase
{
    private static readonly TimeSpan MaxRequestDuration = TimeSpan.FromSeconds(90);

    private readonly ChatService chat;
    private readonly AssistantQueries queries;
    private readonly AssistantRateLimiter rateLimiter;
    private readonly IOptions<AssistantOptions> options;

    public AssistantController(
        ChatService chat,
        AssistantQueries queries,
        AssistantRateLimiter rateLimiter,
        IOptions<AssistantOptions> options)
    {
        this.chat = chat;
        this.queries = queries;
        this.rateLimiter = rateLimiter;
        this.options = options;
    }

    /// <summary>Web gọi để quyết định có hiển thị widget trợ lý hay không.</summary>
    [HttpGet("status")]
    [AllowAnonymous]
    public ActionResult<AssistantStatusResponse> Status()
    {
        AssistantOptions cfg = options.Value;
        bool visible = cfg.Enabled && IsRoleAllowedForStatus(cfg);
        return Ok(new AssistantStatusResponse(visible, RequiresLogin: true, cfg.Notice));
    }

    /// <summary>Gửi tin nhắn và nhận luồng SSE (<c>text/event-stream</c>).</summary>
    [HttpPost("chat")]
    [Authorize]
    public async Task<IActionResult> Chat([FromBody] AssistantChatRequest request, CancellationToken ct)
    {
        if (!IsAllowedForAuthenticatedUser())
        {
            return NotFound();
        }

        Guid? userId = CurrentUser.IdOf(User);
        if (userId is null)
        {
            return Unauthorized();
        }

        if (!rateLimiter.TryAcquire(userId.Value, out TimeSpan retryAfter))
        {
            return this.ToProblem(Error.TooManyRequests(
                "rate_limited",
                "Bạn đang gửi tin nhắn quá nhanh. Vui lòng thử lại sau ít phút.",
                retryAfter));
        }

        Result<PreparedChatSession> prepared = await chat.PrepareAsync(
            userId.Value, request.ConversationId, request.Message, ct);

        if (prepared.IsFailure)
        {
            if (prepared.Error.Code == "assistant.paused")
            {
                ProblemDetails problem = ProblemDetailsFactory.CreateProblemDetails(
                    HttpContext, StatusCodes.Status503ServiceUnavailable, detail: prepared.Error.Message);
                problem.Extensions["code"] = prepared.Error.Code;
                return new ObjectResult(problem)
                {
                    StatusCode = StatusCodes.Status503ServiceUnavailable,
                    ContentTypes = { ResultHttpExtensions.ProblemJsonContentType },
                };
            }

            return this.ToProblem(prepared.Error);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(MaxRequestDuration);

        await using var sse = new SseWriter(Response);
        await chat.ExecuteStreamAsync(prepared.Value, sse, timeoutCts.Token);
        return new EmptyResult();
    }

    /// <summary>Đọc lại lịch sử hiển thị của chính chủ hội thoại (không trả <c>content</c> JSON thô).</summary>
    [HttpGet("conversations/{id:guid}")]
    [Authorize]
    public async Task<IActionResult> GetConversation(Guid id, CancellationToken ct)
    {
        if (!IsAllowedForAuthenticatedUser())
        {
            return NotFound();
        }

        Guid? userId = CurrentUser.IdOf(User);
        if (userId is null)
        {
            return Unauthorized();
        }

        return this.ToActionResult(await queries.GetMyConversationAsync(userId.Value, id, ct));
    }

    /// <summary>Đánh giá 👍 (1) hoặc 👎 (-1) cho một câu trả lời của trợ lý.</summary>
    [HttpPost("messages/{id:guid}/feedback")]
    [Authorize]
    public async Task<IActionResult> Feedback(Guid id, [FromBody] AssistantFeedbackRequest request, CancellationToken ct)
    {
        if (!IsAllowedForAuthenticatedUser())
        {
            return NotFound();
        }

        Guid? userId = CurrentUser.IdOf(User);
        if (userId is null)
        {
            return Unauthorized();
        }

        return this.ToActionResult(await queries.SubmitFeedbackAsync(userId.Value, id, request, ct));
    }

    private bool IsAllowedForAuthenticatedUser()
    {
        AssistantOptions cfg = options.Value;
        if (!cfg.Enabled)
        {
            return false;
        }

        string[] roles = cfg.AllowedRoles.Where(r => !string.IsNullOrWhiteSpace(r)).ToArray();
        if (roles.Length == 0)
        {
            return true;
        }

        string? role = User.FindFirstValue(ClaimTypes.Role) ?? User.FindFirstValue("role");
        return role is not null && roles.Contains(role, StringComparer.OrdinalIgnoreCase);
    }

    private bool IsRoleAllowedForStatus(AssistantOptions cfg)
    {
        // Khi AllowedRoles rỗng (đã mở cho mọi khách đăng nhập): hiển thị widget cho cả khách chưa đăng nhập
        // (widget sẽ hiện nút "Đăng nhập để hỏi trợ lý"). Khi đang Pilot (AllowedRoles không rỗng): chỉ hiện cho đúng role.
        string[] roles = cfg.AllowedRoles.Where(r => !string.IsNullOrWhiteSpace(r)).ToArray();
        if (roles.Length == 0)
        {
            return true;
        }

        if (User.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        string? role = User.FindFirstValue(ClaimTypes.Role) ?? User.FindFirstValue("role");
        return role is not null && roles.Contains(role, StringComparer.OrdinalIgnoreCase);
    }
}
