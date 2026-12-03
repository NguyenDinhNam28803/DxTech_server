using System.ComponentModel.DataAnnotations;

namespace server.Modules.Payments.Features.Admin;

/// <summary>
/// Cấu hình trang Đối soát của admin, mục <c>Payments:*</c> (PR-25b, review PR #25 mục N2). Kiểm tra khi khởi động: giá trị sai
/// ⇒ API không chạy (thay vì mọi request trả 500 như khi đọc thẳng <c>IConfiguration</c>).
/// </summary>
public sealed class AdminPaymentsOptions
{
    public const string SectionName = "Payments";

    /// <summary>Số khoản lệch tối đa trả về một lần, cũ nhất trước (S6). Test đặt nhỏ để không phải tạo 200 khoản lệch.</summary>
    [Range(1, 1000)]
    public int UnresolvedPageSize { get; set; } = 200;
}
