using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace server.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Audit_OrderPaymentInventoryActions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_admin_actions_action",
                schema: "audit",
                table: "admin_actions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_admin_actions_entity_type",
                schema: "audit",
                table: "admin_actions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_admin_actions_action",
                schema: "audit",
                table: "admin_actions",
                sql: "action IN ('user.lock', 'user.unlock', 'product.create', 'product.update', 'product.activate', 'product.deactivate', 'product.delete', 'variant.create', 'variant.update', 'variant.price_change', 'variant.set_default', 'variant.activate', 'variant.deactivate', 'variant.delete', 'export.orders', 'export.customers', 'coupon.create', 'coupon.update', 'coupon.activate', 'coupon.deactivate', 'coupon.limit_raised_late', 'order.cancel', 'order.refund', 'order.fulfill', 'payment.resolve', 'inventory.import')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_admin_actions_entity_type",
                schema: "audit",
                table: "admin_actions",
                sql: "entity_type IN ('user', 'product', 'variant', 'export', 'coupon', 'order', 'payment', 'inventory')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_admin_actions_action",
                schema: "audit",
                table: "admin_actions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_admin_actions_entity_type",
                schema: "audit",
                table: "admin_actions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_admin_actions_action",
                schema: "audit",
                table: "admin_actions",
                sql: "action IN ('user.lock', 'user.unlock', 'product.create', 'product.update', 'product.activate', 'product.deactivate', 'product.delete', 'variant.create', 'variant.update', 'variant.price_change', 'variant.set_default', 'variant.activate', 'variant.deactivate', 'variant.delete', 'export.orders', 'export.customers', 'coupon.create', 'coupon.update', 'coupon.activate', 'coupon.deactivate', 'coupon.limit_raised_late')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_admin_actions_entity_type",
                schema: "audit",
                table: "admin_actions",
                sql: "entity_type IN ('user', 'product', 'variant', 'export', 'coupon')");
        }
    }
}
