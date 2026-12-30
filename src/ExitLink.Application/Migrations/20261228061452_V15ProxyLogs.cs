using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V15ProxyLogs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ProxyLogEnabled",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ProxyLogLevel",
                table: "GatewayConfig",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "ProxyLogRetentionDays",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ProxyProbeMinutes",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "ProxyLogEvent",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EntryId = table.Column<long>(type: "INTEGER", nullable: true),
                    EntryName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Source = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Category = table.Column<string>(type: "TEXT", maxLength: 48, nullable: false),
                    Level = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    ClientIp = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ClientPort = table.Column<int>(type: "INTEGER", nullable: true),
                    TargetHost = table.Column<string>(type: "TEXT", maxLength: 255, nullable: true),
                    TargetPort = table.Column<int>(type: "INTEGER", nullable: true),
                    InboundTag = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    OutboundTag = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ConnectMs = table.Column<int>(type: "INTEGER", nullable: true),
                    TlsMs = table.Column<int>(type: "INTEGER", nullable: true),
                    TlsInfo = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                    Message = table.Column<string>(type: "TEXT", maxLength: 400, nullable: false),
                    Detail = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProxyLogEvent", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProxyLogEvent_CreatedAt",
                table: "ProxyLogEvent",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_ProxyLogEvent_EntryId_CreatedAt",
                table: "ProxyLogEvent",
                columns: new[] { "EntryId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ProxyLogEvent_Source_CreatedAt",
                table: "ProxyLogEvent",
                columns: new[] { "Source", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProxyLogEvent");

            migrationBuilder.DropColumn(
                name: "ProxyLogEnabled",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "ProxyLogLevel",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "ProxyLogRetentionDays",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "ProxyProbeMinutes",
                table: "GatewayConfig");
        }
    }
}
