using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace server.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// PR-24: map cột hệ thống <c>xmin</c> của <c>catalog.products</c> làm concurrency token (hai admin sửa cùng sản phẩm ⇒ 409).
    /// Npgsql không sinh SQL cho <c>xmin</c> (cột có sẵn ở mọi bảng) ⇒ migration này KHÔNG đổi database, chỉ đồng bộ
    /// model snapshot; <c>dotnet ef migrations script</c> chỉ ra một dòng INSERT vào <c>__EFMigrationsHistory</c>.
    /// </summary>
    public partial class Catalog_ProductVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                schema: "catalog",
                table: "products",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "xmin",
                schema: "catalog",
                table: "products");
        }
    }
}
