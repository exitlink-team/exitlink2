using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ExitLink.Application.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GatewayConfig",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    RealityPrivateKey = table.Column<string>(type: "TEXT", nullable: false),
                    RealityPublicKey = table.Column<string>(type: "TEXT", nullable: false),
                    RealityShortIds = table.Column<string>(type: "TEXT", nullable: false),
                    RealityDest = table.Column<string>(type: "TEXT", nullable: false),
                    RealityServerNames = table.Column<string>(type: "TEXT", nullable: false),
                    RealityFlow = table.Column<string>(type: "TEXT", nullable: false),
                    RealitySpx = table.Column<string>(type: "TEXT", nullable: false),
                    PublicHost = table.Column<string>(type: "TEXT", nullable: true),
                    BootstrapTemplate = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GatewayConfig", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IpEntry",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Address = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                    Port = table.Column<int>(type: "INTEGER", nullable: false),
                    SocksUser = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    SocksPass = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    OutboundMode = table.Column<int>(type: "INTEGER", nullable: false),
                    Uuid = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    InboundPassword = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    AppliedState = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    AppliedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FailureCount = table.Column<int>(type: "INTEGER", nullable: false),
                    LastError = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    Remark = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IpEntry", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Protocol",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Code = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    InboundTag = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    InboundPort = table.Column<int>(type: "INTEGER", nullable: false),
                    LinkTemplate = table.Column<string>(type: "TEXT", nullable: false),
                    SettingsJson = table.Column<string>(type: "TEXT", nullable: false, defaultValue: "{}"),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Protocol", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SystemUser",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Username = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", nullable: false),
                    LastLoginAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SystemUser", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IpEntryProtocol",
                columns: table => new
                {
                    IpEntryId = table.Column<long>(type: "INTEGER", nullable: false),
                    ProtocolId = table.Column<long>(type: "INTEGER", nullable: false),
                    AppliedState = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    AppliedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IpEntryProtocol", x => new { x.IpEntryId, x.ProtocolId });
                    table.ForeignKey(
                        name: "FK_IpEntryProtocol_IpEntry_IpEntryId",
                        column: x => x.IpEntryId,
                        principalTable: "IpEntry",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_IpEntryProtocol_Protocol_ProtocolId",
                        column: x => x.ProtocolId,
                        principalTable: "Protocol",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IpEntry_Address",
                table: "IpEntry",
                column: "Address");

            migrationBuilder.CreateIndex(
                name: "IX_IpEntry_Status",
                table: "IpEntry",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_IpEntry_Uuid",
                table: "IpEntry",
                column: "Uuid",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IpEntryProtocol_ProtocolId",
                table: "IpEntryProtocol",
                column: "ProtocolId");

            migrationBuilder.CreateIndex(
                name: "IX_Protocol_Code",
                table: "Protocol",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SystemUser_Username",
                table: "SystemUser",
                column: "Username",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GatewayConfig");

            migrationBuilder.DropTable(
                name: "IpEntryProtocol");

            migrationBuilder.DropTable(
                name: "SystemUser");

            migrationBuilder.DropTable(
                name: "IpEntry");

            migrationBuilder.DropTable(
                name: "Protocol");
        }
    }
}
