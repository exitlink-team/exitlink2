using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class OpsCenter : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "TotpEnabled",
                table: "SystemUser",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TotpSecret",
                table: "SystemUser",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutoDisabledReason",
                table: "IpEntry",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AutoRemoveOnFailure",
                table: "IpEntry",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "ExpiresAt",
                table: "IpEntry",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HealthError",
                table: "IpEntry",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "HealthFailures",
                table: "IpEntry",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastHealthAt",
                table: "IpEntry",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "QuotaBytes",
                table: "IpEntry",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AdminIpAllowList",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AlertWebhookUrl",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SinglePortEnabled",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "EntryTrafficDaily",
                columns: table => new
                {
                    IpEntryId = table.Column<long>(type: "INTEGER", nullable: false),
                    Date = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    UplinkBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    DownlinkBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EntryTrafficDaily", x => new { x.IpEntryId, x.Date });
                });

            migrationBuilder.CreateTable(
                name: "SubscriptionToken",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Token = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    IpEntryId = table.Column<long>(type: "INTEGER", nullable: true),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    Hits = table.Column<int>(type: "INTEGER", nullable: false),
                    LastUsedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SubscriptionToken", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EntryTrafficDaily_Date",
                table: "EntryTrafficDaily",
                column: "Date");

            migrationBuilder.CreateIndex(
                name: "IX_SubscriptionToken_IpEntryId",
                table: "SubscriptionToken",
                column: "IpEntryId");

            migrationBuilder.CreateIndex(
                name: "IX_SubscriptionToken_Token",
                table: "SubscriptionToken",
                column: "Token",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EntryTrafficDaily");

            migrationBuilder.DropTable(
                name: "SubscriptionToken");

            migrationBuilder.DropColumn(
                name: "TotpEnabled",
                table: "SystemUser");

            migrationBuilder.DropColumn(
                name: "TotpSecret",
                table: "SystemUser");

            migrationBuilder.DropColumn(
                name: "AutoDisabledReason",
                table: "IpEntry");

            migrationBuilder.DropColumn(
                name: "AutoRemoveOnFailure",
                table: "IpEntry");

            migrationBuilder.DropColumn(
                name: "ExpiresAt",
                table: "IpEntry");

            migrationBuilder.DropColumn(
                name: "HealthError",
                table: "IpEntry");

            migrationBuilder.DropColumn(
                name: "HealthFailures",
                table: "IpEntry");

            migrationBuilder.DropColumn(
                name: "LastHealthAt",
                table: "IpEntry");

            migrationBuilder.DropColumn(
                name: "QuotaBytes",
                table: "IpEntry");

            migrationBuilder.DropColumn(
                name: "AdminIpAllowList",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "AlertWebhookUrl",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "SinglePortEnabled",
                table: "GatewayConfig");
        }
    }
}
