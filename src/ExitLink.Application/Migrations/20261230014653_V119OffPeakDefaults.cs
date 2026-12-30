using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V119OffPeakDefaults : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {


            // 老库补默认值：AddColumn 给已有那一行填的是 0，会让「倍数 %」显示 0。
            migrationBuilder.Sql("UPDATE GatewayConfig SET OffPeakStartHour = 1 WHERE OffPeakStartHour < 0 OR OffPeakStartHour > 23;");
            migrationBuilder.Sql("UPDATE GatewayConfig SET OffPeakEndHour = 8 WHERE OffPeakEndHour <= 0 OR OffPeakEndHour > 24;");
            migrationBuilder.Sql("UPDATE GatewayConfig SET OffPeakMultiplierPercent = 200 WHERE OffPeakMultiplierPercent < 100 OR OffPeakMultiplierPercent > 1000;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
