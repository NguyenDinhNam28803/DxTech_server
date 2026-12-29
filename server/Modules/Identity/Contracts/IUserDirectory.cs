using server.Shared.Paging;
using server.Shared.Results;

namespace server.Modules.Identity.Contracts;

/// <summary>
/// Danh bạ tài khoản cho trang quản trị (Phase 4) — Sales ghép thêm số đơn/chi tiêu. Chỉ trả thông tin hiển thị,
/// không bao giờ trả hash mật khẩu, security stamp hay token.
/// </summary>
public interface IUserDirectory
{
    /// <summary>
    /// Mới đăng ký trước. <paramref name="query"/> khớp một phần email hoặc họ tên (không phân biệt hoa thường).
    /// <paramref name="role"/> rỗng = mọi role; khác rỗng mà không phải customer | editor | admin ⇒ 400 <c>identity.bad_role</c>
    /// (trước đây bị bỏ qua lặng lẽ và trả mọi tài khoản — code review Phase 4, S5).
    /// </summary>
    Task<Result<PagedResult<UserDirectoryEntry>>> ListAsync(string? query, string? role, PageRequest page, CancellationToken ct);

    /// <summary>Họ tên theo id, một truy vấn cho cả lô (nhật ký admin hiển thị "ai đã làm"). Id không tồn tại thì không có trong kết quả.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetNamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>
    /// Mọi tài khoản khớp bộ lọc của <see cref="ListAsync"/>, cùng thứ tự, đọc theo luồng (xuất CSV — PR-25).
    /// Gọi <see cref="ListAsync"/> trước để kiểm tra <paramref name="role"/> và lấy tổng số; role sai ở đây ném
    /// <see cref="ArgumentException"/>.
    /// </summary>
    IAsyncEnumerable<UserDirectoryEntry> StreamAsync(string? query, string? role, CancellationToken ct);

    /// <summary>Số tài khoản khách hàng tạo trong [from, to).</summary>
    Task<int> CountCustomersCreatedAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);

    /// <summary>Lọc ra các tài khoản đang ở trạng thái <c>disabled</c> (đã ẩn danh hoá) trong danh sách truyền vào.</summary>
    Task<IReadOnlyList<Guid>> GetDisabledUserIdsAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct);
}

/// <param name="Role">customer | editor | admin.</param>
/// <param name="Status">active | locked | disabled.</param>
public sealed record UserDirectoryEntry(
    Guid Id, string Email, string FullName, string Role, string Status, string? CompanyName,
    DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, string? TaxCode = null);
