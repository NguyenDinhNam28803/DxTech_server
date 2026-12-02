using System;
using System.Net;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace server.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// PR-23: schema <c>audit</c>, bảng <c>audit.admin_actions</c> (nhật ký thao tác quản trị, chỉ thêm) và thu hồi
    /// UPDATE/DELETE/TRUNCATE của <c>dxtechs_app</c> (roles.sql mục 5d lặp lại mỗi lần deploy). SQL thu hồi chép nguyên
    /// văn từ <c>AuditPrivileges.Sql</c> tại thời điểm tạo — migration đã chạy không được đổi theo code sau này; test so sánh.
    /// </summary>
    public partial class Audit_AdminActions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "audit");

            migrationBuilder.CreateTable(
                name: "admin_actions",
                schema: "audit",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    action = table.Column<string>(type: "text", nullable: false),
                    entity_type = table.Column<string>(type: "text", nullable: false),
                    entity_id = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: true),
                    before = table.Column<string>(type: "jsonb", nullable: true),
                    after = table.Column<string>(type: "jsonb", nullable: true),
                    ip = table.Column<IPAddress>(type: "inet", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_admin_actions", x => x.id);
                    table.CheckConstraint("ck_admin_actions_action", "action IN ('user.lock', 'user.unlock', 'product.create', 'product.update', 'product.activate', 'product.deactivate', 'product.delete', 'variant.create', 'variant.update', 'variant.price_change', 'variant.set_default', 'variant.activate', 'variant.deactivate', 'variant.delete', 'export.orders', 'export.customers', 'coupon.create', 'coupon.update', 'coupon.activate', 'coupon.deactivate', 'coupon.limit_raised_late')");
                    table.CheckConstraint("ck_admin_actions_after", "after IS NULL OR jsonb_typeof(after) = 'object'");
                    table.CheckConstraint("ck_admin_actions_before", "before IS NULL OR jsonb_typeof(before) = 'object'");
                    table.CheckConstraint("ck_admin_actions_entity_id", "char_length(entity_id) BETWEEN 1 AND 100");
                    table.CheckConstraint("ck_admin_actions_entity_type", "entity_type IN ('user', 'product', 'variant', 'export', 'coupon')");
                    table.CheckConstraint("ck_admin_actions_reason", "reason IS NULL OR char_length(reason) BETWEEN 3 AND 500");
                    table.ForeignKey(
                        name: "fk_admin_actions_users_actor_id",
                        column: x => x.actor_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_admin_actions_actor",
                schema: "audit",
                table: "admin_actions",
                columns: new[] { "actor_id", "id" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_admin_actions_entity",
                schema: "audit",
                table: "admin_actions",
                columns: new[] { "entity_type", "entity_id", "id" },
                descending: new[] { false, false, true });

            migrationBuilder.Sql("""
                DO $audit$
                BEGIN
                  IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dxtechs_app') THEN
                    REVOKE UPDATE, DELETE, TRUNCATE ON audit.admin_actions FROM dxtechs_app;
                  END IF;
                END
                $audit$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "admin_actions",
                schema: "audit");

            migrationBuilder.Sql("DROP SCHEMA IF EXISTS audit;");
        }
    }
}
