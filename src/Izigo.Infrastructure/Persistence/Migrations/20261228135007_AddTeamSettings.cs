using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Izigo.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTeamSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DriverAndroidStoreUrl",
                table: "PlatformConfigs",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DriverIosStoreUrl",
                table: "PlatformConfigs",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DriverLatestAppVersionAndroid",
                table: "PlatformConfigs",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DriverLatestAppVersionIos",
                table: "PlatformConfigs",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DriverMinAppVersionAndroid",
                table: "PlatformConfigs",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DriverMinAppVersionIos",
                table: "PlatformConfigs",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SafetyRulesJson",
                table: "PlatformConfigs",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "TextMessages",
                columns: table => new
                {
                    Id = table.Column<string>(type: "nvarchar(450)", nullable: false),
                    Sent = table.Column<bool>(type: "bit", nullable: false),
                    Error = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TextMessages", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TextMessages");

            migrationBuilder.DropColumn(
                name: "DriverAndroidStoreUrl",
                table: "PlatformConfigs");

            migrationBuilder.DropColumn(
                name: "DriverIosStoreUrl",
                table: "PlatformConfigs");

            migrationBuilder.DropColumn(
                name: "DriverLatestAppVersionAndroid",
                table: "PlatformConfigs");

            migrationBuilder.DropColumn(
                name: "DriverLatestAppVersionIos",
                table: "PlatformConfigs");

            migrationBuilder.DropColumn(
                name: "DriverMinAppVersionAndroid",
                table: "PlatformConfigs");

            migrationBuilder.DropColumn(
                name: "DriverMinAppVersionIos",
                table: "PlatformConfigs");

            migrationBuilder.DropColumn(
                name: "SafetyRulesJson",
                table: "PlatformConfigs");
        }
    }
}
