using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using server.Modules.Audit.Contracts;
using server.Modules.Audit.Domain;
using server.Modules.Identity.Domain;

namespace server.Modules.Audit.Persistence;

internal sealed class AdminActionConfiguration : IEntityTypeConfiguration<AdminAction>
{
    public void Configure(EntityTypeBuilder<AdminAction> builder)
    {
        static string InList(string column, IEnumerable<string> values)
            => $"{column} IN ({string.Join(", ", values.Select(v => $"'{v}'"))})";

        builder.ToTable("admin_actions", AuditModule.Schema, table =>
        {
            table.HasCheckConstraint("ck_admin_actions_action", InList("action", AuditActions.All));
            table.HasCheckConstraint("ck_admin_actions_entity_type", InList("entity_type", AuditEntityTypes.All));
            table.HasCheckConstraint("ck_admin_actions_entity_id", $"char_length(entity_id) BETWEEN 1 AND {AdminAction.EntityIdMaxLength}");
            table.HasCheckConstraint("ck_admin_actions_reason",
                $"reason IS NULL OR char_length(reason) BETWEEN {AuditReason.MinLength} AND {AuditReason.MaxLength}");
            table.HasCheckConstraint("ck_admin_actions_before", "before IS NULL OR jsonb_typeof(before) = 'object'");
            table.HasCheckConstraint("ck_admin_actions_after", "after IS NULL OR jsonb_typeof(after) = 'object'");
        });

        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).ValueGeneratedNever();
        builder.Property(a => a.Before).HasColumnType("jsonb");
        builder.Property(a => a.After).HasColumnType("jsonb");
        builder.Property(a => a.Ip).HasColumnType("inet");
        builder.Property(a => a.CreatedAt).HasDefaultValueSql("now()");

        // Restrict: tài khoản không bao giờ bị xoá cứng (ẩn danh hoá giữ id) ⇒ nhật ký không mồ côi.
        builder.HasOne<User>().WithMany().HasForeignKey(a => a.ActorId).OnDelete(DeleteBehavior.Restrict);

        // "Lịch sử của đối tượng X" (trang chi tiết khách, lịch sử giá) và "admin Y đã làm gì".
        builder.HasIndex(a => new { a.EntityType, a.EntityId, a.Id }).IsDescending(false, false, true)
            .HasDatabaseName("ix_admin_actions_entity");
        builder.HasIndex(a => new { a.ActorId, a.Id }).IsDescending(false, true)
            .HasDatabaseName("ix_admin_actions_actor");
    }
}
