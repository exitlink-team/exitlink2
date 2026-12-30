using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class OpsV12Finish : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CloudflareToken",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PanelLanOnly",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ProxyCertDomain",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TelegramBotToken",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TelegramChatId",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CloudflareToken",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "PanelLanOnly",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "ProxyCertDomain",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "TelegramBotToken",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "TelegramChatId",
                table: "GatewayConfig");
        }
    }
}
