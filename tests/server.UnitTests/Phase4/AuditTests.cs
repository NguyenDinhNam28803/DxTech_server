using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using server.Infrastructure.Persistence;
using server.Modules.Audit.Contracts;
using server.Modules.Audit.Domain;
using server.Modules.Audit.Features;
using server.Modules.Audit.Persistence;

namespace server.UnitTests.Phase4;

/// <summary>PR-23: nhật ký thao tác admin — quy tắc ghi và quyền DB.</summary>
public class AuditTests
{
    private static string RepoRoot()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "server.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Không tìm thấy thư mục gốc repo.");
        }

        return root;
    }

    private static string Norm(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    /// <summary>
    /// roles.sql chạy lại ở mỗi lần deploy và mục 5 cấp lại UPDATE/DELETE cho mọi bảng ⇒ mục 5d phải thu hồi ĐÚNG như
    /// migration. Lệch nhau ⇒ lần deploy thứ hai âm thầm cho API quyền xoá dấu vết.
    /// </summary>
    [Fact]
    public void Audit_privileges_match_roles_sql_and_the_migration()
    {
        string root = RepoRoot();
        string rolesSql = File.ReadAllText(Path.Combine(root, "deploy", "postgres", "roles.sql"));
        string migration = File.ReadAllText(Directory.GetFiles(
            Path.Combine(root, "server", "Infrastructure", "Persistence", "Migrations"), "*_Audit_AdminActions.cs").Single());

        Assert.Contains(Norm(AuditPrivileges.Sql), Norm(rolesSql));
        Assert.Contains(Norm(AuditPrivileges.Sql), Norm(migration));
        Assert.Contains("REVOKE UPDATE, DELETE, TRUNCATE ON audit.admin_actions", AuditPrivileges.Sql);
    }

    [Fact]
    public void Record_only_adds_to_the_context_so_the_row_commits_with_the_callers_changes()
    {
        using AppDbContext db = Context();
        IAdminAudit audit = new AdminAudit(db, new HttpContextAccessor(), TimeProvider.System);

        audit.Record(Guid.NewGuid(), AuditActions.UserLock, AuditEntityTypes.User, Guid.NewGuid().ToString(), "  Gian lận  ",
            before: new { status = "active" }, after: new { status = "locked" });

        AdminAction row = Assert.Single(db.ChangeTracker.Entries<AdminAction>(), e => e.State == EntityState.Added).Entity;
        Assert.Equal("Gian lận", row.Reason);
        Assert.Equal("""{"status":"active"}""", row.Before);
        Assert.Equal("""{"status":"locked"}""", row.After);
        Assert.Null(row.Ip); // không có request (job) ⇒ không có IP
    }

    [Fact]
    public void Record_accepts_system_actor_and_no_reason()
    {
        using AppDbContext db = Context();
        new AdminAudit(db, new HttpContextAccessor(), TimeProvider.System)
            .Record(null, AuditActions.CouponLimitRaisedLate, AuditEntityTypes.Coupon, "TET2027");

        AdminAction row = Assert.Single(db.ChangeTracker.Entries<AdminAction>()).Entity;
        Assert.Null(row.ActorId);
        Assert.Null(row.Reason);
        Assert.Null(row.Before);
    }

    [Theory]
    [InlineData("user.delete", "user", "x", null)]          // thao tác không có trong danh sách
    [InlineData("user.lock", "invoice", "x", null)]           // loại đối tượng không có
    [InlineData("user.lock", "user", "", null)]             // thiếu id
    [InlineData("user.lock", "user", "x", "ab")]            // lý do < 3 ký tự
    [InlineData("user.lock", "user", "x", "   ")]
    public void Record_rejects_values_the_database_would_refuse(string action, string entityType, string entityId, string? reason)
    {
        using AppDbContext db = Context();
        var audit = new AdminAudit(db, new HttpContextAccessor(), TimeProvider.System);

        Assert.Throws<ArgumentException>(() => audit.Record(null, action, entityType, entityId, reason));
        Assert.Empty(db.ChangeTracker.Entries<AdminAction>());
    }

    [Fact]
    public void Record_rejects_before_after_that_are_not_json_objects()
    {
        using AppDbContext db = Context();
        var audit = new AdminAudit(db, new HttpContextAccessor(), TimeProvider.System);

        Assert.Throws<ArgumentException>(() => audit.Record(null, AuditActions.UserLock, AuditEntityTypes.User, "x", before: "active"));
        Assert.Throws<ArgumentException>(() => audit.Record(null, AuditActions.UserLock, AuditEntityTypes.User, "x", after: new[] { 1 }));
    }

    [Fact]
    public void Reason_is_trimmed_and_bounded()
    {
        Assert.Equal("abc", AuditReason.Normalize("  abc "));
        Assert.Null(AuditReason.Normalize(null));
        Assert.Null(AuditReason.Normalize("ab"));
        Assert.Null(AuditReason.Normalize(new string('a', 501)));
        Assert.NotNull(AuditReason.Normalize(new string('a', 500)));
    }

    [Fact]
    public void Action_and_entity_lists_have_no_duplicates()
    {
        Assert.Equal(AuditActions.All.Count, AuditActions.All.Distinct().Count());
        Assert.Equal(AuditEntityTypes.All.Count, AuditEntityTypes.All.Distinct().Count());
        // Mỗi thao tác bắt đầu bằng một loại đối tượng (hoặc 'export') — giữ tên nhất quán khi thêm mới.
        Assert.All(AuditActions.All, a => Assert.Contains(a.Split('.')[0], AuditEntityTypes.All));
    }

    private static AppDbContext Context()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=unused;Database=unused").Options);
}
