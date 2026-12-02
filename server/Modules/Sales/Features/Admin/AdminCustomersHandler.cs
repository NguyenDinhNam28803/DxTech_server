using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Modules.Identity.Contracts;
using server.Modules.Sales.Domain;
using server.Shared.Paging;
using server.Shared.Results;

namespace server.Modules.Sales.Features.Admin;

/// <summary>
/// Danh sách khách hàng cho admin: tài khoản lấy từ Identity (qua <see cref="IUserDirectory"/>), số đơn/chi tiêu
/// tính ở Sales cho đúng các tài khoản của trang hiện tại — mỗi module chỉ đọc bảng của mình (ADR-001).
/// </summary>
public sealed class AdminCustomersHandler
{
    private readonly AppDbContext _db;
    private readonly IUserDirectory _users;

    internal AdminCustomersHandler(AppDbContext db, IUserDirectory users)
    {
        _db = db;
        _users = users;
    }

    public async Task<Result<PagedResult<AdminCustomer>>> HandleAsync(string? query, string? role, PageRequest page, CancellationToken ct)
    {
        Result<PagedResult<UserDirectoryEntry>> listed = await _users.ListAsync(query, role, page, ct);
        if (listed.IsFailure)
        {
            return listed.Error;
        }

        PagedResult<UserDirectoryEntry> users = listed.Value;
        Guid[] ids = users.Items.Select(u => u.Id).ToArray();
        var stats = await _db.Set<Order>().AsNoTracking()
            .Where(o => ids.Contains(o.UserId))
            .GroupBy(o => o.UserId)
            .Select(g => new
            {
                UserId = g.Key,
                Paid = g.Count(o => o.Status == OrderStatus.Paid || o.Status == OrderStatus.Fulfilled),
                Spent = g.Sum(o => o.Status == OrderStatus.Paid || o.Status == OrderStatus.Fulfilled ? o.TotalVnd : 0),
                Last = g.Max(o => o.CreatedAt),
            })
            .ToDictionaryAsync(x => x.UserId, ct);

        return new PagedResult<AdminCustomer>(
            users.Items.Select(u =>
            {
                bool has = stats.TryGetValue(u.Id, out var s);
                return new AdminCustomer(
                    u.Id, u.Email, u.FullName, u.Role, u.Status, u.CompanyName, u.CreatedAt, u.LastLoginAt,
                    has ? s!.Paid : 0, has ? s!.Spent : 0, has ? s!.Last : null);
            }).ToList(),
            users.Page, users.PageSize, users.Total);
    }
}
