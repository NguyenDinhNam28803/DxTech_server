using server.Infrastructure.Persistence;
using server.Modules.Audit.Features;
using server.Modules.Identity.Contracts;

namespace server.Modules.Audit;

/// <summary>
/// Module Audit (PR-23): nhật ký thao tác quản trị — schema PostgreSQL <c>audit</c>, một bảng chỉ thêm.
/// Module khác ghi qua <see cref="Contracts.IAdminAudit"/> (cùng transaction với thay đổi của chúng); admin đọc qua
/// <c>GET api/admin/audit</c>.
/// </summary>
public static class AuditModule
{
    public const string Schema = "audit";

    public static IServiceCollection AddAuditModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpContextAccessor();
        services.AddScoped<Contracts.IAdminAudit, AdminAudit>();
        services.AddScoped(sp => new AdminAuditQueryHandler(sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IUserDirectory>()));
        return services;
    }
}
