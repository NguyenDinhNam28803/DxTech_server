using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Modules.Audit.Contracts;
using server.Modules.Identity.Auth;
using server.Modules.Identity.Contracts;
using server.Modules.Identity.Domain;
using server.Modules.Identity.Features.Directory;
using server.Shared.Results;

namespace server.Modules.Identity.Features.Admin;

/// <summary>Body của <c>POST api/admin/users/{id}/lock|unlock</c>. Lý do bắt buộc, 3–500 ký tự — ghi vào nhật ký.</summary>
public sealed record AccountLockRequest(string? Reason);

/// <summary>
/// Admin khoá / mở tài khoản (thiết kế PR-23 mục A6). Mỗi thao tác chạy trong MỘT transaction:
/// advisory lock dùng chung với <see cref="SetRoleHandler"/> → kiểm tra → đổi trạng thái → thu hồi phiên → nhật ký → commit.
/// Không có trường hợp "đã khoá nhưng phiên còn sống" hay "đã khoá nhưng thiếu nhật ký".
/// </summary>
public sealed class AccountLockHandler
{
    private readonly AppDbContext _db;
    private readonly SessionService _sessions;
    private readonly IAdminAudit _audit;

    internal AccountLockHandler(AppDbContext db, SessionService sessions, IAdminAudit audit)
    {
        _db = db;
        _sessions = sessions;
        _audit = audit;
    }

    /// <summary>
    /// Khoá: <c>Status = Locked</c> + đổi security stamp (mọi endpoint admin/editor từ chối ngay ở request kế tiếp vì
    /// policy đọc DB) + thu hồi mọi refresh token (không làm mới phiên được nữa). Endpoint của khách dựa vào JWT nên
    /// access token còn hạn (≤ 15 phút) vẫn xem được đơn cũ; riêng tạo đơn kiểm tra trạng thái trong DB.
    /// Đơn đang chờ thanh toán KHÔNG tự huỷ: tiền đã chuyển thì vẫn phải giao hàng.
    /// </summary>
    public async Task<Result<UserDirectoryEntry>> LockAsync(Guid adminId, Guid userId, AccountLockRequest request, CancellationToken ct)
    {
        string? reason = AuditReason.Normalize(request.Reason);
        if (reason is null)
        {
            return ReasonRequired();
        }

        if (userId == adminId)
        {
            return Error.Conflict("identity.cannot_lock_self", "Không thể tự khoá tài khoản của mình.");
        }

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        // Cùng khoá với --set-role: khoá tài khoản và đổi role xếp hàng với nhau ⇒ phép kiểm tra "còn admin khác"
        // không bị hai luồng song song cùng vượt qua (hai admin khoá lẫn nhau ⇒ người sau là admin cuối, bị chặn).
        await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('identity.set_role'))", ct);

        Result actor = await EnsureActorStillAdminAsync(adminId, ct);
        if (actor.IsFailure)
        {
            return actor.Error;
        }

        User? user = await _db.Set<User>().SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
        {
            return Error.NotFound("identity.user_not_found", "Không tìm thấy tài khoản.");
        }

        switch (user.Status)
        {
            case UserStatus.Disabled:
                return UserDisabled();
            case UserStatus.Locked:
                return Error.Conflict("identity.already_locked", "Tài khoản đã bị khoá (có thể bởi admin khác vừa thao tác).");
        }

        // Phòng thủ nhiều lớp: với "không tự khoá" + "người thao tác vẫn là admin active (kiểm tra sau khi giữ khoá)",
        // luôn còn ít nhất người thao tác ⇒ nhánh này hiện không thể xảy ra qua HTTP. Giữ lại vì rẻ (1 truy vấn) và
        // bảo vệ khi sau này có đường khoá không qua admin (job, lệnh CLI).
        if (user.Role == UserRole.Admin)
        {
            bool otherActiveAdmin = await _db.Set<User>()
                .AnyAsync(u => u.Id != user.Id && u.Role == UserRole.Admin && u.Status == UserStatus.Active, ct);
            if (!otherActiveAdmin)
            {
                return Error.Conflict("identity.last_admin", "Đây là admin đang hoạt động cuối cùng — không thể khoá.");
            }
        }

        user.Status = UserStatus.Locked;
        user.RotateSecurityStamp();
        _audit.Record(adminId, AuditActions.UserLock, AuditEntityTypes.User, user.Id.ToString(), reason,
            before: new { status = "active" }, after: new { status = "locked" });

        Result saved = await SaveAsync(ct);
        if (saved.IsFailure)
        {
            return saved.Error;
        }

        // ExecuteUpdate chạy trên cùng kết nối + transaction ⇒ rollback cùng nhau nếu commit thất bại.
        await _sessions.RevokeAllAsync(user.Id, RefreshTokenRevokedReason.Admin, ct);
        await tx.CommitAsync(ct);
        return UserDirectory.ToEntry(user);
    }

    /// <summary>
    /// Mở khoá: <c>Status = Active</c>, xoá bộ đếm đăng nhập sai. Không đổi mật khẩu, không cấp lại phiên (người dùng tự
    /// đăng nhập). Tài khoản <c>disabled</c> (đã ẩn danh hoá theo NĐ 13) không mở được: dữ liệu đã xoá.
    /// </summary>
    public async Task<Result<UserDirectoryEntry>> UnlockAsync(Guid adminId, Guid userId, AccountLockRequest request, CancellationToken ct)
    {
        string? reason = AuditReason.Normalize(request.Reason);
        if (reason is null)
        {
            return ReasonRequired();
        }

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('identity.set_role'))", ct);

        Result actor = await EnsureActorStillAdminAsync(adminId, ct);
        if (actor.IsFailure)
        {
            return actor.Error;
        }

        User? user = await _db.Set<User>().SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
        {
            return Error.NotFound("identity.user_not_found", "Không tìm thấy tài khoản.");
        }

        switch (user.Status)
        {
            case UserStatus.Disabled:
                return UserDisabled();
            case UserStatus.Active:
                return Error.Conflict("identity.not_locked", "Tài khoản đang hoạt động (có thể admin khác vừa mở khoá).");
        }

        user.Status = UserStatus.Active;
        user.FailedLoginCount = 0;
        user.LockoutUntil = null;
        _audit.Record(adminId, AuditActions.UserUnlock, AuditEntityTypes.User, user.Id.ToString(), reason,
            before: new { status = "locked" }, after: new { status = "active" });

        Result saved = await SaveAsync(ct);
        if (saved.IsFailure)
        {
            return saved.Error;
        }

        await tx.CommitAsync(ct);
        return UserDirectory.ToEntry(user);
    }

    /// <summary>
    /// Policy Admin đã kiểm tra lúc request vào, nhưng TRƯỚC khi chờ advisory lock. Admin B vừa bị A khoá trong lúc
    /// request của B đang xếp hàng thì không được đi tiếp — kiểm tra lại sau khi giữ khoá.
    /// </summary>
    private async Task<Result> EnsureActorStillAdminAsync(Guid adminId, CancellationToken ct)
    {
        bool ok = await _db.Set<User>().AnyAsync(u => u.Id == adminId && u.Role == UserRole.Admin && u.Status == UserStatus.Active, ct);
        return ok ? Result.Success() : Error.Forbidden("identity.actor_inactive", "Tài khoản quản trị của bạn không còn hoạt động.");
    }

    private async Task<Result> SaveAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return Result.Success();
        }
        catch (DbUpdateConcurrencyException)
        {
            // Ghi đồng thời từ luồng không giữ advisory lock (đăng nhập sai, đổi mật khẩu) ⇒ xmin chặn, không ghi đè lặng lẽ.
            return Error.Conflict("identity.user_changed", "Tài khoản vừa được cập nhật ở nơi khác — tải lại rồi thử lại.");
        }
    }

    private static Error ReasonRequired() => Error.Validation("identity.reason_required", "Cần ghi lý do.",
        new Dictionary<string, string[]> { ["reason"] = [$"Lý do {AuditReason.MinLength}–{AuditReason.MaxLength} ký tự."] });

    private static Error UserDisabled() => Error.BusinessRule("identity.user_disabled",
        "Tài khoản đã bị vô hiệu hoá theo yêu cầu xoá dữ liệu — không khoá/mở được.");
}
