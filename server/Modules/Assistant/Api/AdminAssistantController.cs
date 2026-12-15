using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using server.Infrastructure.Http;
using server.Modules.Assistant.Features;
using server.Modules.Identity.Contracts;

namespace server.Modules.Assistant.Api;

/// <summary>API quản trị trợ lý AI (ADR-016, AI-P): danh sách hội thoại, lọc 👎, và thống kê chi phí theo ngày.</summary>
[ApiController]
[Authorize(Policy = Policies.Admin)]
[Route("api/admin/assistant")]
public sealed class AdminAssistantController(AssistantQueries queries) : ControllerBase
{
    [HttpGet("conversations")]
    public async Task<ActionResult<IReadOnlyList<AdminAssistantConversationItem>>> ListConversations(
        [FromQuery] bool onlyDisliked = false,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
        => Ok(await queries.AdminListConversationsAsync(onlyDisliked, limit, ct));

    [HttpGet("conversations/{id:guid}")]
    public async Task<IActionResult> GetConversation(Guid id, CancellationToken ct)
        => this.ToActionResult(await queries.AdminGetConversationAsync(id, ct));

    [HttpGet("usage")]
    public async Task<ActionResult<AdminAssistantUsageResponse>> GetUsage(
        [FromQuery] int days = 30,
        CancellationToken ct = default)
        => Ok(await queries.AdminGetUsageAsync(days, ct));
}
