using System.Text.Json;
using FluentAssertions;
using Izigo.Application.Common.Json;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Izigo.Application.Tests.Features.Rides;

/// <summary>Found by riding with both apps side by side (26 December 2026).</summary>
public class RiderSeesTheCarTests
{
    [Fact]
    public async Task A_vehicle_saved_under_the_user_id_is_reachable_from_the_driver_profile()
    {
        var name = Guid.NewGuid().ToString();
        var user = new User { Phone = "+224600000002", FirstName = "Test", Role = UserRole.Driver, Status = UserStatus.Active };
        using (var db = DbContextFactory.Create(name))
        {
            db.Users.Add(user);
            db.DriverProfiles.Add(new DriverProfile { UserId = user.Id });
            await db.SaveChangesAsync();
            // The way onboarding and "add a vehicle" save it.
            db.Vehicles.Add(new Vehicle { DriverId = user.Id, Make = "Toyota", Model = "Corolla", Plate = "RC-1234", IsActive = true });
            await db.SaveChangesAsync();
        }

        using var fresh = DbContextFactory.Create(name);
        var profile = await fresh.DriverProfiles.Include(d => d.Vehicles.Where(v => v.IsActive)).SingleAsync();
        profile.Vehicles.Should().ContainSingle().Which.Plate.Should().Be("RC-1234");
    }

    [Fact]
    public async Task A_vehicle_added_before_the_profile_is_linked_when_it_is_approved()
    {
        using var db = DbContextFactory.Create();
        var vehicle = new Vehicle { DriverId = "usr_early", Plate = "RC-1", PendingReview = true };
        db.Vehicles.Add(vehicle);
        await db.SaveChangesAsync();
        var profile = new DriverProfile { UserId = "usr_early" };
        db.DriverProfiles.Add(profile);
        await db.SaveChangesAsync();

        vehicle.PendingReview = false;
        vehicle.IsActive = true;
        await db.SaveChangesAsync();

        db.Entry(vehicle).Property<string?>("DriverProfileId").CurrentValue.Should().Be(profile.Id);
    }

    [Fact]
    public void Times_leave_the_server_marked_as_utc()
    {
        var options = new JsonSerializerOptions { Converters = { new UtcDateTimeConverter() } };
        var stored = new DateTime(2026, 12, 27, 3, 30, 4, DateTimeKind.Unspecified);

        JsonSerializer.Serialize(new { at = stored, maybe = (DateTime?)stored, none = (DateTime?)null }, options)
            .Should().Be("""{"at":"2026-12-27T03:30:04Z","maybe":"2026-12-27T03:30:04Z","none":null}""");
    }
}
