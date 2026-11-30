using server.Shared.Paging;

namespace server.Modules.Identity.Contracts;

/// <summary>
/// Danh bạ tài khoản cho trang quản trị (Phase 4) — Sales ghép thêm số đơn/chi tiêu. Chỉ trả thông tin hiển thị,
/// không bao giờ trả hash mật khẩu, security stamp hay token.
/// </summary>
public interface IUserDirectory
{
    /// <summary>Mới đăng ký trước. <paramref name="query"/> khớp một phần email hoặc họ tên (không phân biệt hoa thường).</summary>
    Task<PagedResult<UserDirectoryEntry>> ListAsync(string? query, string? role, PageRequest page, CancellationToken ct);

    /// <summary>Số tài khoản khách hàng tạo trong [from, to).</summary>
    Task<int> CountCustomersCreatedAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

/// <param name="Role">customer | editor | admin.</param>
/// <param name="Status">active | locked | disabled.</param>
public sealed record UserDirectoryEntry(
    Guid Id, string Email, string FullName, string Role, string Status, string? CompanyName,
    DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt);
