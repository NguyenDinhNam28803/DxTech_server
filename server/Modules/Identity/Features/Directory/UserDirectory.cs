using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Identity.Contracts;
using server.Modules.Identity.Domain;
using server.Shared.Paging;
using server.Shared.Results;
using server.Shared.Text;

namespace server.Modules.Identity.Features.Directory;

/// <summary>
/// Danh bạ tài khoản cho admin (Phase 4). Phân trang offset: số tài khoản nhỏ (nghìn), admin cần tổng số và số trang.
/// Tìm bằng ILIKE '%q%' — quét bảng, chấp nhận ở quy mô này; khi quá ~100 nghìn tài khoản thì thêm index pg_trgm.
/// </summary>
internal sealed class UserDirectory(AppDbContext db) : IUserDirectory
{
    public async Task<Result<PagedResult<UserDirectoryEntry>>> ListAsync(string? query, string? role, PageRequest page, CancellationToken ct)
    {
        Result<IQueryable<User>> filtered = Filter(query, role);
        if (filtered.IsFailure)
        {
            return filtered.Error;
        }

        IQueryable<User> q = filtered.Value;
        int total = await q.CountAsync(ct);
        List<Row> rows = await Project(Ordered(q).Skip(page.Skip).Take(page.PageSize)).ToListAsync(ct);
        return new PagedResult<UserDirectoryEntry>(rows.Select(ToEntry).ToList(), page.Page, page.PageSize, total);
    }

    public async IAsyncEnumerable<UserDirectoryEntry> StreamAsync(string? query, string? role, [EnumeratorCancellation] CancellationToken ct)
    {
        Result<IQueryable<User>> filtered = Filter(query, role);
        if (filtered.IsFailure)
        {
            throw new ArgumentException(filtered.Error.Message, nameof(role));
        }

        await foreach (Row u in Project(Ordered(filtered.Value)).AsAsyncEnumerable().WithCancellation(ct))
        {
            yield return ToEntry(u);
        }
    }

    /// <summary>Bộ lọc dùng chung cho trang danh sách và file xuất ⇒ "xuất đúng những gì đang thấy" được bảo đảm bằng code.</summary>
    private Result<IQueryable<User>> Filter(string? query, string? role)
    {
        IQueryable<User> q = db.Set<User>().AsNoTracking();
        if (!string.IsNullOrWhiteSpace(role))
        {
            if (!UserRoles.TryParse(role, out UserRole r))
            {
                string allowed = string.Join(" | ", Enum.GetValues<UserRole>().Select(UserRoles.Name));
                return Error.Validation("identity.bad_role", $"Role không hợp lệ — dùng một trong: {allowed}.",
                    new Dictionary<string, string[]> { ["role"] = [$"Dùng một trong: {allowed}."] });
            }

            q = q.Where(u => u.Role == r);
        }

        string? term = query?.Trim();
        if (!string.IsNullOrEmpty(term))
        {
            string pattern = "%" + Like.Escape(term[..Math.Min(term.Length, 100)]) + "%";
            q = q.Where(u => EF.Functions.ILike(u.Email, pattern, Like.EscapeChar) || EF.Functions.ILike(u.FullName, pattern, Like.EscapeChar));
        }

        return Result.Success(q);
    }

    private static IOrderedQueryable<User> Ordered(IQueryable<User> q) => q.OrderByDescending(u => u.CreatedAt).ThenByDescending(u => u.Id);

    /// <summary>
    /// Chỉ đọc các cột hiển thị — KHÔNG nạp <c>password_hash</c>, security stamp… vào bộ nhớ khi liệt kê hay xuất file
    /// (review PR #25 mục N3; trước PR-25 danh sách cũng chiếu cột như vậy).
    /// </summary>
    private static IQueryable<Row> Project(IQueryable<User> q)
        => q.Select(u => new Row(u.Id, u.Email, u.FullName, u.Role, u.Status, u.CompanyName, u.CreatedAt, u.LastLoginAt, u.TaxCode));

    private sealed record Row(
        Guid Id, string Email, string FullName, UserRole Role, UserStatus Status, string? CompanyName,
        DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, string? TaxCode);

    private static UserDirectoryEntry ToEntry(Row u)
        => new(u.Id, u.Email, u.FullName, UserRoles.Name(u.Role), SnakeCaseEnumConverter<UserStatus>.ToProvider(u.Status),
            u.CompanyName, u.CreatedAt, u.LastLoginAt, u.TaxCode);

    public async Task<IReadOnlyDictionary<Guid, string>> GetNamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        Guid[] list = ids.Distinct().ToArray();
        return await db.Set<User>().AsNoTracking().Where(u => list.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
    }

    /// <summary>Cùng hình dạng với một dòng của <see cref="ListAsync"/> — handler khoá/mở trả về dòng vừa đổi.</summary>
    internal static UserDirectoryEntry ToEntry(User u)
        => new(u.Id, u.Email, u.FullName, UserRoles.Name(u.Role), SnakeCaseEnumConverter<UserStatus>.ToProvider(u.Status),
            u.CompanyName, u.CreatedAt, u.LastLoginAt, u.TaxCode);

    public Task<int> CountCustomersCreatedAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        => db.Set<User>().CountAsync(u => u.Role == UserRole.Customer && u.CreatedAt >= from && u.CreatedAt < to, ct);

    public async Task<IReadOnlyList<Guid>> GetDisabledUserIdsAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        if (userIds.Count == 0)
        {
            return [];
        }

        Guid[] distinct = userIds.Distinct().ToArray();
        return await db.Set<User>()
            .AsNoTracking()
            .Where(u => distinct.Contains(u.Id) && u.Status == UserStatus.Disabled)
            .Select(u => u.Id)
            .ToListAsync(ct);
    }
}
