using System.Net;
using server.Shared.Ids;

namespace server.Modules.Audit.Domain;

/// <summary>
/// Một dòng nhật ký thao tác quản trị — bảng <c>audit.admin_actions</c> (thiết kế PR-23 mục A3).
/// Chỉ thêm: không có setter công khai, role <c>dxtechs_app</c> không có quyền UPDATE/DELETE (roles.sql mục 5d).
/// </summary>
internal sealed class AdminAction
{
    public const int EntityIdMaxLength = 100;

    /// <summary>Cho EF Core khi đọc từ database.</summary>
    private AdminAction()
    {
        Action = null!;
        EntityType = null!;
        EntityId = null!;
    }

    public AdminAction(Guid? actorId, string action, string entityType, string entityId, string? reason,
        string? beforeJson, string? afterJson, IPAddress? ip, DateTimeOffset createdAt)
    {
        Id = UuidV7.NewGuid(createdAt);
        ActorId = actorId;
        Action = action;
        EntityType = entityType;
        EntityId = entityId;
        Reason = reason;
        Before = beforeJson;
        After = afterJson;
        Ip = ip;
        CreatedAt = createdAt;
    }

    /// <summary>UUID v7 ⇒ sắp theo thời gian (mili-giây); phân trang theo <c>id DESC</c>.</summary>
    public Guid Id { get; private set; }

    /// <summary><c>null</c> = hệ thống (job, webhook).</summary>
    public Guid? ActorId { get; private set; }

    public string Action { get; private set; }

    public string EntityType { get; private set; }

    public string EntityId { get; private set; }

    public string? Reason { get; private set; }

    /// <summary>JSON (cột <c>jsonb</c>).</summary>
    public string? Before { get; private set; }

    /// <summary>JSON (cột <c>jsonb</c>).</summary>
    public string? After { get; private set; }

    public IPAddress? Ip { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}
