namespace server.Modules.Identity.Contracts;

/// <summary>
/// Hỏi Identity xem trong một nhóm id có tài khoản nào đã <c>disabled</c> (ẩn danh hoá theo yêu cầu xoá dữ liệu, NĐ 13) hay không.
/// Dành cho các module giữ dữ liệu cá nhân của khách mà <c>ON DELETE CASCADE</c> không với tới — tài khoản không bị xoá cứng
/// (giữ id cho nhật ký/đơn hàng) nên khoá ngoại không bao giờ kích hoạt. Hỏi theo nhóm id thay vì trả mọi tài khoản đã khoá:
/// bên gọi chỉ mang theo id của chính mình, Identity không phải lộ danh sách.
/// </summary>
public interface IDisabledAccounts
{
    /// <summary>Tập con của <paramref name="userIds"/> gồm các tài khoản đang ở trạng thái <c>disabled</c>. Id không tồn tại thì không có trong kết quả.</summary>
    Task<IReadOnlyList<Guid>> FilterDisabledAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct);
}
