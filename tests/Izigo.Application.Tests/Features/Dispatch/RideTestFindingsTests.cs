using FluentAssertions;
using Hangfire;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Driver.Queries;
using Izigo.Application.Features.Realtime.Dtos;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Jobs.Processors;
using Izigo.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using DomainBackgroundJob = Izigo.Domain.Entities.BackgroundJob;

namespace Izigo.Application.Tests.Features.Dispatch;

/// <summary>Problems found by the first full ride on staging (26 December 2026).</summary>
public class RideTestFindingsTests
{
    private static async Task<(ApplicationDbContext db, Trip trip, string driverId)> Setup(
        VehicleType vehicle = VehicleType.Car, bool online = true)
    {
        var db = DbContextFactory.Create();
        var user = new User { Phone = "+224600000002", Role = UserRole.Driver, Status = UserStatus.Active };
        db.Users.Add(user);
        db.DriverProfiles.Add(new DriverProfile
        {
            UserId = user.Id, User = user, IsOnline = online, KycStatus = KycStatus.Approved, OnboardingComplete = true,
            VerticalsAllowed = [Vertical.Ride], LastLat = 9.5072m, LastLng = -13.7122m, LastLocationAt = DateTime.UtcNow,
        });
        db.Vehicles.Add(new Vehicle { DriverId = user.Id, Type = vehicle, IsActive = true, Make = "T", Model = "T", Plate = "T" });
        var trip = new Trip
        {
            RiderId = "usr_rider", JobState = JobState.Broadcasting, Vertical = Vertical.Ride, Market = "ci",
            Currency = "GNF", ServiceClass = ServiceClass.ZenCar, StartOtp = "4321",
            PickupLat = 9.5092m, PickupLng = -13.7122m, DropoffLat = 9.537m, DropoffLng = -13.6773m,
        };
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        return (db, trip, user.Id);
    }

    private static Task<Izigo.Application.Features.Driver.Dtos.JobOfferDto?> AskForOffer(ApplicationDbContext db, string driverId) =>
        new GetJobOfferHandler(db, new Mock<IJobDispatcher>().Object, FakeServices.DispatchSettings())
            .Handle(new GetJobOfferQuery(driverId), default);

    private static async Task Dispatch(ApplicationDbContext db, Trip trip, IRealtimeService? live = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["DispatchDefaults:BatchWindowSeconds"] = "0" }).Build();
        var job = new DomainBackgroundJob { Type = $"dispatch:{trip.Id}", Status = "queued" };
        db.BackgroundJobs.Add(job);
        await db.SaveChangesAsync();
        await new DispatchJobProcessor(db, live ?? FakeServices.Realtime(), FakeServices.Push(), FakeServices.Geo(),
            new Mock<IBackgroundJobClient>().Object, config, NullLogger<DispatchJobProcessor>.Instance)
            .ProcessAsync(job.Id, default);
    }

    [Fact]
    public async Task The_live_offer_names_the_stops_and_the_vehicle()
    {
        var (db, trip, _) = await Setup();
        using var _db = db;
        trip.StopsJson = TripStops.Write([new TripStop("Market", 9.516, -13.704)]);
        await db.SaveChangesAsync();
        var live = new Mock<IRealtimeService>();

        await Dispatch(db, trip, live.Object);

        var offer = live.Invocations.SelectMany(i => i.Arguments).OfType<JobOfferedEvent>().Should().ContainSingle().Subject;
        offer.Stops!.Single().Label.Should().Be("Market");
        offer.ClassCode.Should().Be("zencar");
    }

    [Fact]
    public async Task A_driver_who_cancelled_is_not_given_the_same_trip_again()
    {
        var (db, trip, driverId) = await Setup();
        using var _ = db;
        db.TripStateHistories.Add(new TripStateHistory
            { TripId = trip.Id, State = JobState.RejectedByDriver, Actor = "driver", ActorId = driverId, OccurredAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        (await AskForOffer(db, driverId)).Should().BeNull();
        trip.JobState.Should().Be(JobState.Broadcasting);
    }

    [Theory]
    [InlineData(VehicleType.Car, true)]
    [InlineData(VehicleType.Bike, false)]
    public async Task Only_a_car_is_sent_for_a_car_ride(VehicleType vehicle, bool offered)
    {
        var (db, trip, driverId) = await Setup(vehicle);
        using var _ = db;
        await Dispatch(db, trip);
        trip.JobState.Should().Be(offered ? JobState.Offered : JobState.Broadcasting);

        var (db2, _, driver2) = await Setup(vehicle);
        using var __ = db2;
        ((await AskForOffer(db2, driver2)) != null).Should().Be(offered);
    }

    [Fact]
    public async Task The_search_goes_on_for_a_while_when_nobody_is_free_then_ends()
    {
        var (db, trip, _) = await Setup(online: false);
        using var _ = db;
        await Dispatch(db, trip);
        trip.JobState.Should().Be(JobState.Broadcasting);

        db.TripStateHistories.Add(new TripStateHistory
            { TripId = trip.Id, State = JobState.Broadcasting, Actor = "system", OccurredAt = DateTime.UtcNow.AddSeconds(-50) });
        await db.SaveChangesAsync();
        await Dispatch(db, trip);
        trip.JobState.Should().Be(JobState.Expired);
    }

    [Fact]
    public async Task Home_shows_the_drivers_share_not_the_whole_cash_fare()
    {
        var (db, trip, driverId) = await Setup();
        using var _ = db;
        trip.DriverId = driverId; trip.JobState = JobState.Completed; trip.CompletedAt = DateTime.UtcNow;
        trip.FareGross = 16_757; trip.DriverEarnings = 12_568; trip.PaymentMethod = PaymentMethod.Cash;
        await db.SaveChangesAsync();

        (await new GetDriverHomeHandler(db).Handle(new GetDriverHomeQuery(driverId), default))
            .Today.EarningsTotal.Should().Be(12_568);
    }

    [Fact]
    public async Task The_driver_is_never_sent_the_start_code()
    {
        var (db, trip, driverId) = await Setup();
        using var _ = db;
        trip.DriverId = driverId; trip.JobState = JobState.ArrivedAtPickup;
        await db.SaveChangesAsync();

        (await new GetActiveJobHandler(db).Handle(new GetActiveJobQuery(driverId), default))!.StartOtp.Should().BeNull();
    }
}
