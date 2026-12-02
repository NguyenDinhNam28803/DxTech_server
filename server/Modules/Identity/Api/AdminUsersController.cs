using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using server.Infrastructure.Http;
using server.Modules.Identity.Contracts;
using server.Modules.Identity.Features.Admin;

namespace server.Modules.Identity.Api;

/// <summary>Quản lý tài khoản từ trang quản trị (PR-23). Chỉ admin đang hoạt động. Mọi thao tác ghi nhật ký.</summary>
[ApiController]
[Authorize(Policy = Policies.Admin)]
[Route("api/admin/users")]
public sealed class AdminUsersController(AccountLockHandler handler) : ControllerBase
{
    /// <summary>Khoá tài khoản: mất quyền admin ngay, mọi phiên bị thu hồi, không đặt đơn mới được. Lý do bắt buộc.</summary>
    [HttpPost("{id:guid}/lock")]
    [ProducesResponseType(typeof(UserDirectoryEntry), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Lock(Guid id, [FromBody] AccountLockRequest request, CancellationToken ct)
        => this.ToActionResult(await handler.LockAsync(AdminId, id, request, ct));

    /// <summary>Mở khoá tài khoản đang bị khoá. Không đổi mật khẩu; người dùng tự đăng nhập lại. Lý do bắt buộc.</summary>
    [HttpPost("{id:guid}/unlock")]
    [ProducesResponseType(typeof(UserDirectoryEntry), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Unlock(Guid id, [FromBody] AccountLockRequest request, CancellationToken ct)
        => this.ToActionResult(await handler.UnlockAsync(AdminId, id, request, ct));

    private Guid AdminId => CurrentUser.IdOf(User) ?? throw new InvalidOperationException("Thiếu claim sub sau [Authorize].");
}
