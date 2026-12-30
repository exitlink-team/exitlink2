using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V114MetricsHour : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MetricsHour",
                columns: table => new
                {
                    IpEntryId = table.Column<long>(type: "INTEGER", nullable: false),
                    Hour = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UplinkBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    DownlinkBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    PeakIps = table.Column<int>(type: "INTEGER", nullable: false),
                    LastIps = table.Column<int>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MetricsHour", x => new { x.IpEntryId, x.Hour });
                });

            migrationBuilder.CreateIndex(
                name: "IX_MetricsHour_Hour",
                table: "MetricsHour",
                column: "Hour");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MetricsHour");
        }
    }
}
