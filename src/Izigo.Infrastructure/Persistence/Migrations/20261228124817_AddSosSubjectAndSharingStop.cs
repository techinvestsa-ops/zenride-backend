using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Izigo.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSosSubjectAndSharingStop : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RevokedByStaffId",
                table: "TripShares",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SubjectId",
                table: "SosIncidents",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SubjectType",
                table: "SosIncidents",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_TripSafetyChecks_CreatedAt",
                table: "TripSafetyChecks",
                column: "CreatedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TripSafetyChecks_CreatedAt",
                table: "TripSafetyChecks");

            migrationBuilder.DropColumn(
                name: "RevokedByStaffId",
                table: "TripShares");

            migrationBuilder.DropColumn(
                name: "SubjectId",
                table: "SosIncidents");

            migrationBuilder.DropColumn(
                name: "SubjectType",
                table: "SosIncidents");
        }
    }
}
