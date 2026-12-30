using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class V115AlertSubscriptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AlertSubscribeCert",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "AlertSubscribeCustomer",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "AlertSubscribeDigest",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "AlertSubscribeNode",
                table: "GatewayConfig",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AlertSubscribeCert",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "AlertSubscribeCustomer",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "AlertSubscribeDigest",
                table: "GatewayConfig");

            migrationBuilder.DropColumn(
                name: "AlertSubscribeNode",
                table: "GatewayConfig");
        }
    }
}
