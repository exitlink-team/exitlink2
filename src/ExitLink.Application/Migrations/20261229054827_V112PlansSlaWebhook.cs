using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V112PlansSlaWebhook : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ScopeCustomers",
                table: "SystemUser",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UsageWebhookHour",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "UsageWebhookLastAt",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UsageWebhookSecret",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UsageWebhookUrl",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AfterJson",
                table: "AuditLog",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BeforeJson",
                table: "AuditLog",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "GroupSla",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GroupName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    TargetPercent = table.Column<double>(type: "REAL", nullable: false),
                    Note = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GroupSla", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanTemplate",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Days = table.Column<int>(type: "INTEGER", nullable: false),
                    QuotaGb = table.Column<int>(type: "INTEGER", nullable: false),
                    Price = table.Column<decimal>(type: "TEXT", nullable: false),
                    Note = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanTemplate", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GroupSla_GroupName",
                table: "GroupSla",
                column: "GroupName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlanTemplate_Name",
                table: "PlanTemplate",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GroupSla");

            migrationBuilder.DropTable(
                name: "PlanTemplate");

            migrationBuilder.DropColumn(
                name: "ScopeCustomers",
                table: "SystemUser");

            migrationBuilder.DropColumn(
                name: "UsageWebhookHour",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "UsageWebhookLastAt",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "UsageWebhookSecret",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "UsageWebhookUrl",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "AfterJson",
                table: "AuditLog");

            migrationBuilder.DropColumn(
                name: "BeforeJson",
                table: "AuditLog");
        }
    }
}
