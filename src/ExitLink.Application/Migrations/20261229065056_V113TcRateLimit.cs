using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V113TcRateLimit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "TcAutoApplyEnabled",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                // 老库升级上来也要默认开着：填了限速就该真的限，不要静默失效。
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TcAutoApplyEnabled",
                table: "GatewayConfig");
        }
    }
}
