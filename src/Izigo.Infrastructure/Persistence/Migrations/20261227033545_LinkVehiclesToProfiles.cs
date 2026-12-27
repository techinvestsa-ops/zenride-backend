using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Izigo.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LinkVehiclesToProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Vehicles were saved under the driver's user id but never linked to
            // the profile, so riders were never shown the car or its plate.
            migrationBuilder.Sql(@"
UPDATE v
SET    v.DriverProfileId = dp.Id
FROM   Vehicles v
JOIN   DriverProfiles dp ON dp.UserId = v.DriverId OR dp.Id = v.DriverId
WHERE  v.DriverProfileId IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
