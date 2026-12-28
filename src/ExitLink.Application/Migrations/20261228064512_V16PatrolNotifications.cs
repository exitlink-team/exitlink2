using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V16PatrolNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "PatrolEnabled",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                // 老库升级上来也要保持「巡检默认开」
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "PanelNotification",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Level = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Message = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    IpEntryId = table.Column<long>(type: "INTEGER", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ReadAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PanelNotification", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PanelNotification_CreatedAt",
                table: "PanelNotification",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_PanelNotification_ReadAt",
                table: "PanelNotification",
                column: "ReadAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PanelNotification");

            migrationBuilder.DropColumn(
                name: "PatrolEnabled",
                table: "GatewayConfig");
        }
    }
}
