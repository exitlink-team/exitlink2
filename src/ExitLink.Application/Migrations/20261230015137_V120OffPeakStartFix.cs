using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V120OffPeakStartFix : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

            // 只动「从没配过」的那一行：开关关着、0/8/200，说明是加列时填的默认 0。
            migrationBuilder.Sql("UPDATE GatewayConfig SET OffPeakStartHour = 1 WHERE OffPeakEnabled = 0 AND OffPeakStartHour = 0 AND OffPeakEndHour = 8 AND OffPeakMultiplierPercent = 200;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
