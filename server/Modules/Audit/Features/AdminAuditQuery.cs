using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Modules.Audit.Contracts;
using server.Modules.Audit.Domain;
using server.Modules.Identity.Contracts;
using server.Shared.Paging;
using server.Shared.Results;

namespace server.Modules.Audit.Features;

/// <summary>Bộ lọc nhật ký — mọi trường tuỳ chọn, kết hợp bằng AND.</summary>
public sealed record AdminAuditFilter(string? EntityType, string? EntityId, Guid? ActorId, string? Action);

/// <param name="ActorName">Họ tên admin lúc xem (không chụp lúc ghi); <c>null</c> khi <paramref name="ActorId"/> là hệ thống.</param>
/// <param name="Before">Đối tượng JSON như lúc ghi (camelCase), hoặc <c>null</c>.</param>
public sealed record AdminActionView(
    Guid Id, Guid? ActorId, string? ActorName, string Action, string EntityType, string EntityId, string? Reason,
    JsonElement? Before, JsonElement? After, DateTimeOffset CreatedAt);

/// <summary>
/// <c>GET api/admin/audit</c> (thiết kế PR-23 mục A7). Mới nhất trước (UUID v7). Tên người làm lấy qua
/// <see cref="IUserDirectory"/> một lần cho cả trang. Không trả IP: chỉ dùng khi điều tra trực tiếp trên DB.
/// </summary>
public sealed class AdminAuditQueryHandler
{
    private readonly AppDbContext _db;
    private readonly IUserDirectory _users;

    internal AdminAuditQueryHandler(AppDbContext db, IUserDirectory users)
    {
        _db = db;
        _users = users;
    }

    public async Task<Result<PagedResult<AdminActionView>>> HandleAsync(AdminAuditFilter filter, PageRequest page, CancellationToken ct)
    {
        string? entityType = Blank(filter.EntityType);
        string? action = Blank(filter.Action);
        string? entityId = Blank(filter.EntityId);
        var errors = new Dictionary<string, string[]>();
        if (entityType is not null && !AuditEntityTypes.All.Contains(entityType))
        {
            errors["entityType"] = [$"Dùng một trong: {string.Join(", ", AuditEntityTypes.All)}."];
        }

        if (action is not null && !AuditActions.All.Contains(action))
        {
            errors["action"] = ["Thao tác không tồn tại."];
        }

        if (entityId is { Length: > AdminAction.EntityIdMaxLength })
        {
            errors["entityId"] = [$"Tối đa {AdminAction.EntityIdMaxLength} ký tự."];
        }

        if (errors.Count > 0)
        {
            return Error.Validation("audit.bad_filter", "Bộ lọc nhật ký không hợp lệ.", errors);
        }

        IQueryable<AdminAction> q = _db.Set<AdminAction>().AsNoTracking();
        if (entityType is not null)
        {
            q = q.Where(a => a.EntityType == entityType);
        }

        if (entityId is not null)
        {
            q = q.Where(a => a.EntityId == entityId);
        }

        if (filter.ActorId is Guid actor)
        {
            q = q.Where(a => a.ActorId == actor);
        }

        if (action is not null)
        {
            q = q.Where(a => a.Action == action);
        }

        int total = await q.CountAsync(ct);
        List<AdminAction> rows = await q.OrderByDescending(a => a.Id).Skip(page.Skip).Take(page.PageSize).ToListAsync(ct);

        Guid[] actorIds = rows.Where(r => r.ActorId is not null).Select(r => r.ActorId!.Value).Distinct().ToArray();
        IReadOnlyDictionary<Guid, string> names = actorIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await _users.GetNamesAsync(actorIds, ct);

        return new PagedResult<AdminActionView>(
            rows.Select(r => new AdminActionView(
                r.Id, r.ActorId, r.ActorId is Guid id && names.TryGetValue(id, out string? n) ? n : null,
                r.Action, r.EntityType, r.EntityId, r.Reason, Parse(r.Before), Parse(r.After), r.CreatedAt)).ToList(),
            page.Page, page.PageSize, total);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static JsonElement? Parse(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
