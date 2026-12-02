using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using server.Infrastructure.Http;
using server.Modules.Audit.Features;
using server.Modules.Identity.Contracts;
using server.Shared.Paging;

namespace server.Modules.Audit.Api;

/// <summary>Nhật ký thao tác quản trị (PR-23). Chỉ đọc — không có endpoint sửa/xoá. Chỉ admin đang hoạt động.</summary>
[ApiController]
[Authorize(Policy = Policies.Admin)]
[Route("api/admin/audit")]
public sealed class AdminAuditController(AdminAuditQueryHandler handler) : ControllerBase
{
    /// <summary>
    /// Mới nhất trước. Lọc theo <c>entityType</c> + <c>entityId</c> (lịch sử một đối tượng), <c>actorId</c>
    /// (một admin đã làm gì), <c>action</c>.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResult<AdminActionView>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> List(
        [FromQuery] string? entityType, [FromQuery] string? entityId, [FromQuery] Guid? actorId, [FromQuery] string? action,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
        => this.ToActionResult(await handler.HandleAsync(
            new AdminAuditFilter(entityType, entityId, actorId, action), new PageRequest(page, pageSize), ct));
}
