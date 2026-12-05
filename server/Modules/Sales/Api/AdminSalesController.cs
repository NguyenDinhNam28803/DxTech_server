using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using server.Infrastructure.Http;
using server.Modules.Identity.Contracts;
using server.Modules.Sales.Features.Admin;
using server.Shared.Paging;

namespace server.Modules.Sales.Api;

/// <summary>Trang quản trị bán hàng (Phase 4): tổng quan, đơn hàng, khách hàng. Chỉ admin đang hoạt động.</summary>
[ApiController]
[Authorize(Policy = Policies.Admin)]
[Route("api/admin")]
public sealed class AdminSalesController(
    SalesOverviewHandler overview, AdminOrdersHandler orders, AdminCustomersHandler customers, AdminExportHandler exports) : ControllerBase
{
    /// <summary>Doanh thu, số đơn, khách mua, hoàn tiền của <c>days</c> ngày gần nhất (giờ Việt Nam) so với kỳ trước; chuỗi theo ngày; top sản phẩm.</summary>
    [HttpGet("sales/overview")]
    [ProducesResponseType(typeof(SalesOverview), StatusCodes.Status200OK)]
    public async Task<IActionResult> Overview([FromQuery] int days = 30, CancellationToken ct = default)
        => Ok(await overview.HandleAsync(days, ct));

    /// <summary>Đơn hàng mới nhất trước. <c>status</c> lọc trạng thái; <c>q</c> = mã đơn hoặc một phần email/tên khách;
    /// <c>from</c>/<c>to</c> (yyyy-MM-dd) = ngày tạo theo giờ Việt Nam, tính cả hai đầu.</summary>
    [HttpGet("orders")]
    [ProducesResponseType(typeof(PagedResult<AdminOrderSummary>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Orders(
        [FromQuery] string? status, [FromQuery] string? q, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
        => this.ToActionResult(await orders.ListAsync(new AdminOrderFilter(status, q, from, to), new PageRequest(page, pageSize), ct));

    /// <summary>Chi tiết đơn: dòng (key chỉ hiện 4 ký tự cuối), lịch sử, khoản tiền, thao tác được phép.</summary>
    [HttpGet("orders/{code}")]
    [ProducesResponseType(typeof(AdminOrderDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Order(string code, CancellationToken ct)
        => this.ToActionResult(await orders.GetAsync(code, ct));

    /// <summary>Huỷ đơn đang chờ thanh toán; key về kho.</summary>
    [HttpPost("orders/{code}/cancel")]
    [ProducesResponseType(typeof(AdminOrderDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Cancel(string code, [FromBody] AdminCancelRequest request, CancellationToken ct)
        => this.ToActionResult(await orders.CancelAsync(AdminId, code, request, ct));

    /// <summary>Ghi nhận đã hoàn tiền (lý do bắt buộc); tuỳ chọn thu hồi key đã giao.</summary>
    [HttpPost("orders/{code}/refund")]
    [ProducesResponseType(typeof(AdminOrderDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Refund(string code, [FromBody] AdminRefundRequest request, CancellationToken ct)
        => this.ToActionResult(await orders.RefundAsync(AdminId, code, request, ct));

    /// <summary>Xác nhận đã giao tay (gói account/manual) ⇒ đơn hoàn tất.</summary>
    [HttpPost("orders/{code}/fulfill")]
    [ProducesResponseType(typeof(AdminOrderDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Fulfill(string code, [FromBody] AdminFulfillRequest request, CancellationToken ct)
        => this.ToActionResult(await orders.FulfillAsync(AdminId, code, request, ct));

    /// <summary>Tài khoản (mới đăng ký trước) kèm số đơn đã trả, tổng chi tiêu. <c>role</c> = customer | editor | admin.</summary>
    [HttpGet("customers")]
    [ProducesResponseType(typeof(PagedResult<AdminCustomer>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Customers(
        [FromQuery] string? q, [FromQuery] string? role, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
        => this.ToActionResult(await customers.HandleAsync(q, role, new PageRequest(page, pageSize), ct));

    /// <summary>
    /// Tải file đơn hàng (mỗi dòng = một dòng hàng), cùng bộ lọc với <c>GET orders</c>. <c>format</c> = <c>csv</c> (mặc định) |
    /// <c>xlsx</c> (Excel: MST giữ số 0 đầu). Mỗi lần xuất ghi nhật ký admin. 429 kèm header <c>Retry-After</c>.
    /// 422 <c>sales.export_too_large</c> khi quá giới hạn dòng; 429 <c>sales.export_rate_limited</c> khi quá số lần/giờ.
    /// </summary>
    [HttpGet("orders/export")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK, "text/csv", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ExportOrders(
        [FromQuery] string? status, [FromQuery] string? q, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to,
        [FromQuery] string? format, CancellationToken ct = default)
        => this.ToExportResult(await exports.OrdersAsync(AdminId, new AdminOrderFilter(status, q, from, to), format, ct));

    /// <summary>Tải file tài khoản (<c>format</c> = csv | xlsx), cùng bộ lọc với <c>GET customers</c>. Cùng hạn mức với xuất đơn.</summary>
    [HttpGet("customers/export")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK, "text/csv", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ExportCustomers(
        [FromQuery] string? q, [FromQuery] string? role, [FromQuery] string? format, CancellationToken ct = default)
        => this.ToExportResult(await exports.CustomersAsync(AdminId, q, role, format, ct));

    private Guid AdminId => CurrentUser.IdOf(User) ?? throw new InvalidOperationException("Thiếu claim sub sau [Authorize].");
}
