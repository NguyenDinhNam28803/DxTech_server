using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Modules.Audit.Contracts;
using server.Modules.Audit.Domain;

namespace server.Modules.Audit.Features;

/// <summary>
/// Cài đặt <see cref="IAdminAudit"/>: <c>db.Add</c> một dòng, không <c>SaveChanges</c> (xem chú thích contract).
/// IP lấy từ request hiện tại (sau <c>UseForwardedHeaders</c> ⇒ IP thật do Nginx ghi), không có request (job) ⇒ <c>null</c>.
/// </summary>
internal sealed class AdminAudit(AppDbContext db, IHttpContextAccessor http, TimeProvider time) : IAdminAudit
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<DateTimeOffset>> RecentAsync(
        Guid actorId, IReadOnlyCollection<string> actions, DateTimeOffset since, int take, CancellationToken ct)
    {
        string[] list = actions.ToArray();
        return await db.Set<AdminAction>().AsNoTracking()
            .Where(a => a.ActorId == actorId && list.Contains(a.Action) && a.CreatedAt >= since)
            .OrderByDescending(a => a.CreatedAt)
            .Take(take)
            .Select(a => a.CreatedAt)
            .ToListAsync(ct);
    }

    public void Record(Guid? actorId, string action, string entityType, string entityId,
                       string? reason = null, object? before = null, object? after = null)
    {
        // Sai ở đây là lỗi lập trình (hằng số gõ sai, quên kiểm tra lý do ở handler) ⇒ ném ngay, không để DB báo
        // lỗi CHECK khó hiểu lúc SaveChanges.
        if (!AuditActions.All.Contains(action))
        {
            throw new ArgumentException($"Thao tác '{action}' không có trong AuditActions.", nameof(action));
        }

        if (!AuditEntityTypes.All.Contains(entityType))
        {
            throw new ArgumentException($"Loại đối tượng '{entityType}' không có trong AuditEntityTypes.", nameof(entityType));
        }

        if (string.IsNullOrEmpty(entityId) || entityId.Length > AdminAction.EntityIdMaxLength)
        {
            throw new ArgumentException($"entityId phải có 1–{AdminAction.EntityIdMaxLength} ký tự.", nameof(entityId));
        }

        string? normalizedReason = null;
        if (reason is not null)
        {
            normalizedReason = AuditReason.Normalize(reason)
                ?? throw new ArgumentException($"Lý do phải có {AuditReason.MinLength}–{AuditReason.MaxLength} ký tự — kiểm tra ở handler trước.", nameof(reason));
        }

        IPAddress? ip = http.HttpContext?.Connection.RemoteIpAddress;
        if (ip is { IsIPv4MappedToIPv6: true })
        {
            ip = ip.MapToIPv4();
        }

        db.Add(new AdminAction(actorId, action, entityType, entityId, normalizedReason,
            ToJson(before, nameof(before)), ToJson(after, nameof(after)), ip, time.GetUtcNow()));
    }

    private static string? ToJson(object? value, string name)
    {
        if (value is null)
        {
            return null;
        }

        string json = JsonSerializer.Serialize(value, Json);
        // CHECK ck_admin_actions_before/after: phải là object — để trang admin hiển thị dạng "trường: cũ → mới".
        return json.StartsWith('{')
            ? json
            : throw new ArgumentException("before/after phải là một đối tượng (anonymous type hoặc record).", name);
    }
}
