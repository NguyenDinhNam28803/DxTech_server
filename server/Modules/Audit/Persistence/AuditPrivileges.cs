namespace server.Modules.Audit.Persistence;

/// <summary>
/// Nhật ký chỉ thêm (thiết kế PR-23 mục A4, ADR-009): role <c>dxtechs_app</c> không UPDATE/DELETE/TRUNCATE được
/// <c>audit.admin_actions</c> — kể cả khi API bị chiếm quyền cũng không xoá được dấu vết.
/// Chạy ở migration <c>Audit_AdminActions</c> (lần tạo bảng) VÀ ở <c>deploy/postgres/roles.sql</c> mục 5d (mỗi lần
/// deploy, vì mục 5 cấp lại quyền cho mọi bảng). Hai bản phải giống hệt — test so sánh.
/// </summary>
internal static class AuditPrivileges
{
    public const string Sql = """
        DO $audit$
        BEGIN
          IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dxtechs_app') THEN
            REVOKE UPDATE, DELETE, TRUNCATE ON audit.admin_actions FROM dxtechs_app;
          END IF;
        END
        $audit$;
        """;
}
