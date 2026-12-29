using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V110AccountsAndOps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AvatarBase64",
                table: "SystemUser",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Enabled",
                table: "SystemUser",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "Role",
                table: "SystemUser",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "admin");

            migrationBuilder.AddColumn<int>(
                name: "AlertSilenceMinutes",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "BackupEnabled",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "BackupHour",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "BackupKeep",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "BackupPassword",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CustomerExpiryRemind",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "MaintenanceUntil",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SmtpFrom",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SmtpHost",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SmtpPassword",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SmtpPort",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "SmtpSsl",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SmtpTo",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SmtpUser",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GroupName",
                table: "Customer",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Scopes",
                table: "ApiToken",
                type: "TEXT",
                maxLength: 128,
                nullable: false,
                defaultValue: "summary,nodes,customers,usage");

            migrationBuilder.CreateTable(
                name: "PanelRole",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    IsSystem = table.Column<bool>(type: "INTEGER", nullable: false),
                    Permissions = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false, defaultValue: ""),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PanelRole", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PanelRole_Name",
                table: "PanelRole",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PanelRole");

            migrationBuilder.DropColumn(
                name: "AvatarBase64",
                table: "SystemUser");

            migrationBuilder.DropColumn(
                name: "Enabled",
                table: "SystemUser");

            migrationBuilder.DropColumn(
                name: "Role",
                table: "SystemUser");

            migrationBuilder.DropColumn(
                name: "AlertSilenceMinutes",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "BackupEnabled",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "BackupHour",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "BackupKeep",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "BackupPassword",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "CustomerExpiryRemind",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "MaintenanceUntil",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "SmtpFrom",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "SmtpHost",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "SmtpPassword",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "SmtpPort",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "SmtpSsl",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "SmtpTo",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "SmtpUser",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "GroupName",
                table: "Customer");

            migrationBuilder.DropColumn(
                name: "Scopes",
                table: "ApiToken");
        }
    }
}
