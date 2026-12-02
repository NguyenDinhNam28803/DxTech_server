using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Identity.Contracts;
using server.Modules.Payments.Domain;
using server.Infrastructure.Http;
using server.Modules.Payments.Features.Admin;
using server.Modules.Payments.Features.Sepay;

namespace server.Modules.Payments.Api;

/// <summary>
/// Webhook của nhà cung cấp thanh toán (ADR-013 §3). Không đăng nhập — xác thực bằng chữ ký HMAC trên raw body.
/// Gọi server-to-server nên không qua CORS. Body tối đa 64 KB.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/payments/webhooks")]
public sealed class PaymentWebhooksController(SepayWebhookHandler sepay) : ControllerBase
{
    public const int MaxBodyBytes = 64 * 1024;

    /// <summary>SePay: 200 <c>{"success":true}</c> khi đã nhận (kể cả trùng); 401 sai chữ ký/timestamp/IP; 500 ⇒ SePay gửi lại.</summary>
    [HttpPost("sepay")]
    [RequestSizeLimit(MaxBodyBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Sepay(CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        WebhookOutcome outcome = await sepay.HandleAsync(
            buffer.ToArray(),
            Request.Headers[SepaySignature.SignatureHeader].FirstOrDefault(),
            Request.Headers[SepaySignature.TimestampHeader].FirstOrDefault(),
            HttpContext.Connection.RemoteIpAddress,
            Request.Headers.UserAgent.FirstOrDefault(),
            ct);

        return outcome switch
        {
            WebhookOutcome.Accepted => Ok(new { success = true }),
            WebhookOutcome.NotEnabled => NotFound(),
            WebhookOutcome.BadRequest => BadRequest(new { success = false }),
            WebhookOutcome.Rejected => Unauthorized(new { success = false }),
            _ => StatusCode(StatusCodes.Status500InternalServerError, new { success = false }),
        };
    }
}

public sealed record UnresolvedPayment(
    Guid Id, string Provider, string ProviderTxnId, string? BankReference, string TransferContent, long AmountVnd,
    string MatchStatus, Guid? OrderId, DateTimeOffset PaidAt, DateTimeOffset CreatedAt);

/// <summary>Hàng chờ đối soát cho admin và đánh dấu đã xử lý (Phase 4).</summary>
[ApiController]
[Authorize(Policy = Policies.Admin)]
[Route("api/admin/payments")]
public sealed class AdminPaymentsController(AppDbContext db, ResolvePaymentHandler resolve, IConfiguration configuration) : ControllerBase
{
    /// <summary>
    /// Số khoản lệch tối đa trả về một lần (cũ nhất trước — xử lý theo thứ tự đến). Cấu hình <c>Payments:UnresolvedPageSize</c>
    /// (test đặt nhỏ để không phải tạo 200 khoản lệch trong DB dùng chung).
    /// </summary>
    public const int DefaultUnresolvedPageSize = 200;

    private int UnresolvedPageSize => Math.Clamp(configuration.GetValue("Payments:UnresolvedPageSize", DefaultUnresolvedPageSize), 1, 1000);

    /// <summary>Ghi nhận đã xử lý khoản lệch (ghi chú bắt buộc). 409 nếu đã có người xử lý trước.</summary>
    [HttpPost("{id:guid}/resolve")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Resolve(Guid id, [FromBody] ResolvePaymentRequest request, CancellationToken ct)
        => this.ToActionResult(await resolve.HandleAsync(CurrentUser.IdOf(User)!.Value, id, request, ct));

    /// <summary>
    /// Khoản tiền lệch chưa xử lý (thiếu/thừa tiền, không mã đơn, mã lạ, đơn không nhận tiền, đến muộn hết key), cũ nhất trước,
    /// tối đa <see cref="DefaultUnresolvedPageSize"/> dòng; header <c>X-Total-Count</c> = tổng số chưa xử lý.
    /// </summary>
    [HttpGet("unresolved")]
    [ProducesResponseType(typeof(IReadOnlyList<UnresolvedPayment>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Unresolved(CancellationToken ct)
    {
        // S6 (code review Phase 4): tối đa UnresolvedPageSize dòng; tổng thật ở header X-Total-Count. Giữ kiểu trả về là
        // mảng để web đang chạy không hỏng. Ai biết số tài khoản cũng tạo được một dòng lệch (chuyển 1.000 ₫ nội dung lạ).
        IQueryable<Payment> q = db.Set<Payment>().AsNoTracking()
            .Where(p => p.MatchStatus != PaymentMatchStatus.Matched && p.ResolvedAt == null);
        Response.Headers["X-Total-Count"] = (await q.CountAsync(ct)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var rows = await q.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).Take(UnresolvedPageSize).ToListAsync(ct);
        return Ok(rows.Select(p => new UnresolvedPayment(
            p.Id, SnakeCaseEnumConverter<PaymentProvider>.ToProvider(p.Provider), p.ProviderTxnId, p.BankReference, p.TransferContent,
            p.AmountVnd, SnakeCaseEnumConverter<PaymentMatchStatus>.ToProvider(p.MatchStatus), p.OrderId, p.PaidAt, p.CreatedAt)).ToList());
    }
}
