using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class ProxyLogDetailAndAi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AiApiKey",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AiBaseUrl",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AiModel",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AiApiKey",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "AiBaseUrl",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "AiModel",
                table: "GatewayConfig");
        }
    }
}
