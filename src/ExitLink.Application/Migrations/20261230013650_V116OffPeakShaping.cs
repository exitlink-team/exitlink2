using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V116OffPeakShaping : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "OffPeakEnabled",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "OffPeakEndHour",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "OffPeakMultiplierPercent",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "OffPeakStartHour",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OffPeakEnabled",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "OffPeakEndHour",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "OffPeakMultiplierPercent",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "OffPeakStartHour",
                table: "GatewayConfig");
        }
    }
}
