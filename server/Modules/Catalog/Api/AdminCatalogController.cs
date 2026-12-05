using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using server.Infrastructure.Http;
using server.Modules.Catalog.Features.Admin;
using server.Modules.Identity.Contracts;
using server.Shared.Paging;

namespace server.Modules.Catalog.Api;

/// <summary>
/// Quản lý sản phẩm, gói, giá (PR-24). Chỉ admin — biên tập viên (editor) KHÔNG sửa được giá (thiết kế B6).
/// Mọi thao tác ghi nhật ký (<c>GET api/admin/audit?entityType=variant&amp;action=variant.price_change</c> = lịch sử giá).
/// </summary>
[ApiController]
[Authorize(Policy = Policies.Admin)]
[Route("api/admin/catalog")]
public sealed class AdminCatalogController(AdminCatalogHandler handler) : ControllerBase
{
    /// <summary>Mọi danh mục chưa xoá (kể cả đang tắt) — cho ô chọn danh mục.</summary>
    [HttpGet("categories")]
    [ProducesResponseType(typeof(IReadOnlyList<AdminCategoryOption>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Categories(CancellationToken ct) => Ok(await handler.CategoriesAsync(ct));

    /// <summary>Sản phẩm (kể cả đang tắt), theo tên. Mỗi dòng: số gói, khoảng giá, số key còn.</summary>
    [HttpGet("products")]
    [ProducesResponseType(typeof(PagedResult<AdminProductRow>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Products(
        [FromQuery] string? q, [FromQuery] Guid? categoryId, [FromQuery] bool? active,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
        => Ok(await handler.ListAsync(new AdminProductQuery(q, categoryId, active), new PageRequest(page, pageSize), ct));

    [HttpGet("products/{id:guid}")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Product(Guid id, CancellationToken ct) => this.ToActionResult(await handler.GetAsync(id, ct));

    /// <summary>Tạo sản phẩm; slug tự sinh từ tên nếu để trống.</summary>
    [HttpPost("products")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateProduct([FromBody] ProductInput input, CancellationToken ct)
        => this.ToCreatedResult(await handler.CreateProductAsync(AdminId, input, ct), nameof(Product), p => new { id = p.Id });

    /// <summary>Sửa sản phẩm (không đổi slug). Gửi kèm <c>version</c>; người lưu sau nhận 409.</summary>
    [HttpPut("products/{id:guid}")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateProduct(Guid id, [FromBody] ProductInput input, CancellationToken ct)
        => this.ToActionResult(await handler.UpdateProductAsync(AdminId, id, input, ct));

    [HttpPost("products/{id:guid}/activate")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status200OK)]
    public async Task<IActionResult> ActivateProduct(Guid id, CancellationToken ct)
        => this.ToActionResult(await handler.SetProductActiveAsync(AdminId, id, true, ct));

    /// <summary>Ẩn khỏi trang bán và giỏ hàng; đơn đã tạo vẫn thanh toán được.</summary>
    [HttpPost("products/{id:guid}/deactivate")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status200OK)]
    public async Task<IActionResult> DeactivateProduct(Guid id, CancellationToken ct)
        => this.ToActionResult(await handler.SetProductActiveAsync(AdminId, id, false, ct));

    /// <summary>Xoá mềm sản phẩm + mọi gói. 422 khi còn key trong kho hoặc đơn chờ thanh toán.</summary>
    [HttpDelete("products/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DeleteProduct(Guid id, CancellationToken ct)
        => this.ToActionResult(await handler.DeleteProductAsync(AdminId, id, ct));

    [HttpPost("products/{id:guid}/variants")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateVariant(Guid id, [FromBody] VariantInput input, CancellationToken ct)
        => this.ToActionResult(await handler.CreateVariantAsync(AdminId, id, input, ct));

    /// <summary>Sửa gói/giá. Giá đổi &gt; 50 % cần <c>confirmLargeChange: true</c> (422 <c>catalog.price_change_large</c>).</summary>
    [HttpPut("variants/{id:guid}")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateVariant(Guid id, [FromBody] VariantInput input, CancellationToken ct)
        => this.ToActionResult(await handler.UpdateVariantAsync(AdminId, id, input, ct));

    [HttpPost("variants/{id:guid}/default")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status200OK)]
    public async Task<IActionResult> SetDefault(Guid id, CancellationToken ct)
        => this.ToActionResult(await handler.SetDefaultVariantAsync(AdminId, id, ct));

    [HttpPost("variants/{id:guid}/activate")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status200OK)]
    public async Task<IActionResult> ActivateVariant(Guid id, CancellationToken ct)
        => this.ToActionResult(await handler.SetVariantActiveAsync(AdminId, id, true, ct));

    [HttpPost("variants/{id:guid}/deactivate")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status200OK)]
    public async Task<IActionResult> DeactivateVariant(Guid id, CancellationToken ct)
        => this.ToActionResult(await handler.SetVariantActiveAsync(AdminId, id, false, ct));

    [HttpDelete("variants/{id:guid}")]
    [ProducesResponseType(typeof(AdminProductDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DeleteVariant(Guid id, CancellationToken ct)
        => this.ToActionResult(await handler.DeleteVariantAsync(AdminId, id, ct));

    private Guid AdminId => CurrentUser.IdOf(User) ?? throw new InvalidOperationException("Thiếu claim sub sau [Authorize].");
}
