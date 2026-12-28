using System.Text.Json;
using FluentAssertions;
using Izigo.Application.Features.Admin.Drivers.Queries;
using Izigo.Application.Features.Admin.Finance.Commands;
using Izigo.Application.Features.Admin.Finance.Queries;
using Izigo.Application.Features.Admin.Ops.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Persistence;
using Xunit;

namespace Izigo.Application.Tests.Features.Admin;

/// The apps save a driver's wallet, vehicle, papers and trips under the user id, while the
/// dashboard asks with the profile id. Both must lead to the same driver.
public class DriverIdTests
{
    private static async Task<DriverProfile> SeedAsync(ApplicationDbContext db)
    {
        var user = new User { FirstName = "Mamadou", LastName = "Camara", Phone = "+224600000002", Role = UserRole.Driver, PhoneVerified = true, Rating = 4.8m };
        var profile = new DriverProfile { UserId = user.Id, User = user, KycStatus = KycStatus.Approved, IsOnline = true, LastLat = 9.5m, LastLng = -13.7m, VerticalsAllowed = [Vertical.Ride] };
        var method = new PayoutMethod { DriverId = user.Id, Method = "mobile_money", Provider = "Orange Money", MobilePhone = user.Phone, IsDefault = true };
        db.AddRange(user, profile, method,
            new DriverWallet { DriverId = user.Id, AvailableBalance = 250_000, PendingCashSettlement = 32_000 },
            new Vehicle { DriverId = user.Id, Make = "Toyota", Model = "Corolla", Plate = "RC-1", IsActive = true },
            new DriverDocument { DriverId = user.Id, Type = DocumentType.Insurance, Status = OnboardingStepStatus.Approved, ExpiresAt = DateTime.UtcNow.AddDays(9) },
            new Trip { Code = "ZR-1", RiderId = "usr_r", DriverId = user.Id, Market = "ci", JobState = JobState.PickedUp },
            new Payout { DriverId = user.Id, PayoutMethodId = method.Id, Market = "ci", GrossAmount = 60_000, Fee = 2_000, NetAmount = 58_000, Status = PaymentStatus.Succeeded });
        await db.SaveChangesAsync();
        return profile;
    }

    private static JsonElement First(object response) =>
        JsonSerializer.SerializeToElement(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("data")[0];

    [Fact]
    public async Task DriverList_ShowsWallet_Vehicle_Rating_AndPapersRunningOut()
    {
        using var db = DbContextFactory.Create();
        var driver = await SeedAsync(db);

        var row = First(await new GetAdminDriversHandler(db).Handle(
            new GetAdminDriversQuery("ci", null, null, null, null, null, null, null, null, null, 1, 25), default));

        row.GetProperty("id").GetString().Should().Be(driver.Id);
        row.GetProperty("walletBalance").GetInt64().Should().Be(250_000);
        row.GetProperty("cashOwed").GetInt64().Should().Be(32_000);
        row.GetProperty("vehicle").GetString().Should().Be("Toyota Corolla");
        row.GetProperty("plate").GetString().Should().Be("RC-1");
        row.GetProperty("rating").GetDecimal().Should().Be(4.8m);
        row.GetProperty("docsExpiringDays").GetInt32().Should().Be(9);
    }

    [Fact]
    public async Task PayoutList_NamesTheDriver_AndTheirCashOwed()
    {
        using var db = DbContextFactory.Create();
        await SeedAsync(db);

        var row = First(await new GetAdminPayoutsHandler(db).Handle(
            new GetAdminPayoutsQuery("ci", null, null, null, null, null, null, 1, 25), default));

        row.GetProperty("driverName").GetString().Should().Be("Mamadou Camara");
        row.GetProperty("driverCashOwed").GetInt64().Should().Be(32_000);
        row.GetProperty("bank").GetString().Should().Be("Orange Money");
        row.GetProperty("status").GetString().Should().Be("succeeded");
    }

    [Fact]
    public async Task LiveMap_KnowsTheDriverIsOnATrip()
    {
        using var db = DbContextFactory.Create();
        await SeedAsync(db);

        var json = JsonSerializer.Serialize(await new GetDriversOnlineHandler(db).Handle(new GetDriversOnlineQuery("ci", null, null, null), default));

        json.Should().Contain("on_trip").And.Contain("RC-1");
    }

    [Fact]
    public async Task RecordingCash_WithTheProfileId_SettlesTheWallet()
    {
        using var db = DbContextFactory.Create();
        var driver = await SeedAsync(db);

        var result = await new RecordCashSettlementHandler(db, FakeServices.Audit()).Handle(
            new RecordCashSettlementCommand(driver.Id, 32_000, "mobile_money", "R1", "stf_1", "Ada", "ci"), default);

        result.Success.Should().BeTrue();
        db.DriverWallets.Single().PendingCashSettlement.Should().Be(0);
    }
}
