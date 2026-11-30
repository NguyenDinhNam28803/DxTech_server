using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using server.Infrastructure.Http;
using server.Modules.Identity.Contracts;
using server.Modules.Inventory.Features.Admin;

namespace server.Modules.Inventory.Api;

/// <summary>Kho license key cho admin (Phase 4). Không endpoint nào trả key rõ.</summary>
[ApiController]
[Authorize(Policy = Policies.Admin)]
[Route("api/admin/inventory")]
public sealed class AdminInventoryController(AdminInventoryHandler inventory) : ControllerBase
{
    /// <summary>Tồn kho theo gói giao bằng license key: còn / đang giữ / đã giao / thu hồi, ít hàng trước.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<StockLevel>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Stock(CancellationToken ct) => Ok(await inventory.StockAsync(ct));

    /// <summary>Các lô nhập gần nhất (CLI và web).</summary>
    [HttpGet("batches")]
    [ProducesResponseType(typeof(IReadOnlyList<ImportBatchView>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Batches([FromQuery] int take = 20, CancellationToken ct = default)
        => Ok(await inventory.BatchesAsync(take, ct));

    /// <summary>
    /// Nhập key dán từ web (mỗi dòng một key). <c>dryRun</c> = true để kiểm tra trước. Trả về số lượng và số thứ tự
    /// dòng lỗi — không bao giờ trả lại nội dung key. Lô ghi nguồn <c>admin</c> và người nhập.
    /// </summary>
    [HttpPost("import")]
    [RequestSizeLimit(AdminInventoryHandler.MaxKeysBytes + 64 * 1024)]
    [ProducesResponseType(typeof(ImportKeysResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Import([FromBody] ImportKeysRequest request, CancellationToken ct)
        => this.ToActionResult(await inventory.ImportAsync(CurrentUser.IdOf(User)!.Value, request, ct));
}
