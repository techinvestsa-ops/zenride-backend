using FluentAssertions;
using Izigo.Application.Features.Driver.Commands;
using Izigo.Application.Features.Packages.Commands;
using Izigo.Application.Features.Packages.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Xunit;

namespace Izigo.Application.Tests.Features.Packages;

/// <summary>
/// Found on both phones (26 December 2026): no code was ever made for a package,
/// so the courier could type any four digits at pickup and at drop-off.
/// </summary>
public class PackageCodeTests
{
    private static async Task<(global::Izigo.Infrastructure.Persistence.ApplicationDbContext Db, Package Pkg, Trip Trip)> Seed(
        JobState state, PackageStatus status, string? deliveryCode = "4321")
    {
        var db = DbContextFactory.Create();
        var courier = new User { Phone = "+224600000002", FirstName = "Test", LastName = "Driver", Role = UserRole.Driver };
        db.Users.Add(courier);
        db.DriverProfiles.Add(new DriverProfile { UserId = courier.Id });
        var pkg = new Package
        {
            TrackingId = "ZD-1", SenderId = "sender", CourierId = courier.Id, QuoteId = "q1",
            RecipientName = "Awa", RecipientPhone = "+224600000003", Status = status,
            DeliveryCode = deliveryCode, FareTotal = 13901, RecipientPays = true, Market = "ci",
        };
        var trip = new Trip
        {
            Code = "ZD-1", Vertical = Vertical.Package, RiderId = "sender", DriverId = courier.Id, QuoteId = "q1",
            JobState = state, StartOtp = "1234", FareGross = 13901, PaymentMethod = PaymentMethod.Cash, Market = "ci",
        };
        db.Packages.Add(pkg);
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        return (db, pkg, trip);
    }

    private static UploadProofHandler Proof(global::Izigo.Infrastructure.Persistence.ApplicationDbContext db) => new(db, FakeServices.Realtime());

    [Fact]
    public async Task The_sender_sees_the_pickup_code_only_while_the_courier_waits()
    {
        var (db, pkg, trip) = await Seed(JobState.EnRouteToPickup, PackageStatus.Matched);
        var get = new GetPackageHandler(db);
        (await get.Handle(new GetPackageQuery("sender", pkg.Id), default)).StartOtp.Should().BeNull();

        trip.JobState = JobState.ArrivedAtPickup;
        await db.SaveChangesAsync();
        var waiting = await get.Handle(new GetPackageQuery("sender", pkg.Id), default);
        waiting.StartOtp.Should().Be("1234");
        waiting.DeliveryCode.Should().Be("4321");
    }

    [Fact]
    public async Task A_wrong_delivery_code_does_not_deliver()
    {
        var (db, pkg, trip) = await Seed(JobState.ArrivedAtDropoff, PackageStatus.InTransit);

        var wrong = () => Proof(db).Handle(new UploadProofCommand(trip.DriverId!, trip.Id, "2222", null), default);
        await wrong.Should().ThrowAsync<ArgumentException>().WithMessage("Wrong delivery code*");
        var nothing = () => Proof(db).Handle(new UploadProofCommand(trip.DriverId!, trip.Id, " ", null), default);
        await nothing.Should().ThrowAsync<ArgumentException>();
        pkg.Status.Should().Be(PackageStatus.InTransit);

        await Proof(db).Handle(new UploadProofCommand(trip.DriverId!, trip.Id, "4321", null), default);
        pkg.Status.Should().Be(PackageStatus.Delivered);
    }

    [Fact]
    public async Task A_photo_is_accepted_when_the_recipient_cannot_give_the_code()
    {
        var (db, pkg, trip) = await Seed(JobState.ArrivedAtDropoff, PackageStatus.InTransit);
        await Proof(db).Handle(new UploadProofCommand(trip.DriverId!, trip.Id, null, "https://photo"), default);
        pkg.Status.Should().Be(PackageStatus.Delivered);
    }

    [Fact]
    public async Task It_cannot_be_delivered_before_reaching_the_drop_off()
    {
        var (db, _, trip) = await Seed(JobState.PickedUp, PackageStatus.PickedUp);
        var act = () => Proof(db).Handle(new UploadProofCommand(trip.DriverId!, trip.Id, "4321", null), default);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task The_job_cannot_be_completed_without_proof_and_counts_once()
    {
        var (db, _, trip) = await Seed(JobState.ArrivedAtDropoff, PackageStatus.InTransit);
        var complete = new CompleteJobHandler(db, FakeServices.Realtime(), FakeServices.Push(), FakeServices.JobDispatcher());

        var act = () => complete.Handle(new CompleteJobCommand(trip.DriverId!, trip.Id), default);
        await act.Should().ThrowAsync<InvalidOperationException>();

        await Proof(db).Handle(new UploadProofCommand(trip.DriverId!, trip.Id, "4321", null), default);
        var job = await complete.Handle(new CompleteJobCommand(trip.DriverId!, trip.Id), default);
        db.DriverProfiles.Single().TotalTripsCompleted.Should().Be(1);
        job.Delivery!.RecipientPays.Should().BeTrue();
    }

    [Fact]
    public async Task Cancelling_tells_the_courier_on_the_way()
    {
        var (db, pkg, trip) = await Seed(JobState.EnRouteToPickup, PackageStatus.Matched);
        var realtime = new Moq.Mock<Izigo.Application.Common.Interfaces.IRealtimeService>();

        await new CancelPackageHandler(db, realtime.Object, FakeServices.Push())
            .Handle(new CancelPackageCommand("sender", pkg.Id, "changed_mind"), default);

        trip.JobState.Should().Be(JobState.CancelledByRider);
        realtime.Verify(r => r.PublishToDriverAsync(trip.DriverId!, "job.updated",
            Moq.It.IsAny<object>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once);
    }
}
