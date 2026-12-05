using System.ComponentModel.DataAnnotations;

namespace server.Modules.Sales.Features.Orders;

/// <summary>Giới hạn chống giữ kho (phase3-schema.md mục 4). Cấu hình <c>Sales:*</c>.</summary>
internal sealed class SalesOptions
{
    public const string SectionName = "Sales";

    /// <summary>Số đơn đang chờ thanh toán tối đa của một tài khoản.</summary>
    public int MaxPendingOrdersPerUser { get; set; } = 3;

    /// <summary>Số đơn tạo tối đa trong 24 giờ của một tài khoản.</summary>
    public int MaxOrdersPerUserPerDay { get; set; } = 20;

    /// <summary>Số dòng tối đa của một file xuất CSV (PR-25); vượt ⇒ 422, admin thu hẹp bộ lọc.</summary>
    [Range(1, 1_000_000)]
    public int MaxExportRows { get; set; } = 50_000;

    /// <summary>Số lần xuất CSV tối đa của một admin trong 1 giờ (đơn + khách cộng chung), đếm trên nhật ký admin.</summary>
    [Range(1, 1000)]
    public int ExportsPerAdminPerHour { get; set; } = 10;
}
