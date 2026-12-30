using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V17NodeProbe : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastProbeAt",
                table: "IpEntry",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastProbeError",
                table: "IpEntry",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LastProbeLatencyMs",
                table: "IpEntry",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "LastProbeOk",
                table: "IpEntry",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastProbeAt",
                table: "IpEntry");

            migrationBuilder.DropColumn(
                name: "LastProbeError",
                table: "IpEntry");

            migrationBuilder.DropColumn(
                name: "LastProbeLatencyMs",
                table: "IpEntry");

            migrationBuilder.DropColumn(
                name: "LastProbeOk",
                table: "IpEntry");
        }
    }
}
