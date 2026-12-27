using FluentAssertions;
using Izigo.Application.Features.CoRide.Commands;
using Izigo.Application.Features.Driver.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Xunit;

namespace Izigo.Application.Tests.Features.CoRide;

public class CoRideMoneyTests
{
    private static async Task<(CoRideListing Listing, CoRideBooking Booking, string DriverId)> SeedAsync(
        global::Izigo.Infrastructure.Persistence.ApplicationDbContext db, CoRideBookingStatus status,
        PaymentMethod payment, string listingStatus = "departed", DateTime? departure = null)
    {
        var driver = new User { Phone = "+224600000090", Role = UserRole.Driver, Status = UserStatus.Active };
        db.Users.Add(driver);
        db.DriverProfiles.Add(new DriverProfile
        {
            UserId = driver.Id, KycStatus = KycStatus.Approved, OnboardingComplete = true,
            LastLat = 9.5m, LastLng = -13.7m, LastLocationAt = DateTime.UtcNow,
        });
        db.Wallets.Add(new global::Izigo.Domain.Entities.Wallet { UserId = "rider-1", Balance = 50_000 });
        var listing = new CoRideListing
        {
            DriverId = driver.Id, ToLabel = "Dixinn", SeatsTotal = 3, SeatsTaken = 1,
            PricePerSeat = 10_000, ServiceFee = 1_000, Status = listingStatus,
            DepartureAt = departure ?? DateTime.UtcNow.AddMinutes(5),
        };
        var booking = new CoRideBooking
        {
            ListingId = listing.Id, RiderId = "rider-1", Seats = 1, PricePerSeat = 10_000,
            ServiceFee = 1_000, Total = 11_000, Status = status, PaymentMethod = payment, BoardingCode = "123",
        };
        db.CoRideListings.Add(listing);
        db.CoRideBookings.Add(booking);
        await db.SaveChangesAsync();
        return (listing, booking, driver.Id);
    }

    [Fact]
    public async Task WalletSeat_ChargesRiderAndPaysDriverLessCommission()
    {
        using var db = DbContextFactory.Create();
        var (_, booking, driverId) = await SeedAsync(db, CoRideBookingStatus.InRide, PaymentMethod.Wallet);

        await new AlightPassengerHandler(db, FakeServices.Realtime(), FakeServices.Push(), FakeServices.JobDispatcher())
            .Handle(new AlightPassengerCommand(driverId, booking.Id), CancellationToken.None);

        db.Wallets.Single().Balance.Should().Be(39_000);
        db.DriverWallets.Single().AvailableBalance.Should().Be(8_250);
        db.DriverWallets.Single().PendingCashSettlement.Should().Be(0);
    }

    [Fact]
    public async Task CashSeat_LeavesCommissionOwed_AndIsSettledOnce()
    {
        using var db = DbContextFactory.Create();
        var (listing, booking, driverId) = await SeedAsync(db, CoRideBookingStatus.InRide, PaymentMethod.Cash);
        var alight = new AlightPassengerHandler(db, FakeServices.Realtime(), FakeServices.Push(), FakeServices.JobDispatcher());

        await alight.Handle(new AlightPassengerCommand(driverId, booking.Id), CancellationToken.None);
        await alight.Handle(new AlightPassengerCommand(driverId, booking.Id), CancellationToken.None);
        await new CompleteCoRideListingHandler(db, FakeServices.Realtime(), FakeServices.Push(), FakeServices.JobDispatcher())
            .Handle(new CompleteCoRideListingCommand(driverId, listing.Id), CancellationToken.None);

        db.Wallets.Single().Balance.Should().Be(50_000);
        db.DriverWallets.Single().AvailableBalance.Should().Be(0);
        db.DriverWallets.Single().PendingCashSettlement.Should().Be(2_750);
        db.DriverWalletTransactions.Should().HaveCount(1);
    }

    [Fact]
    public async Task Rider_CannotCancelOnceOnBoard()
    {
        using var db = DbContextFactory.Create();
        var (_, booking, _) = await SeedAsync(db, CoRideBookingStatus.InRide, PaymentMethod.Cash);

        var act = () => new CancelBookingHandler(db, FakeServices.Realtime(), FakeServices.Push())
            .Handle(new CancelBookingCommand("rider-1", booking.Id, null), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already on this ride*");
    }

    [Fact]
    public async Task Driver_CannotCancelAStartedCoRide()
    {
        using var db = DbContextFactory.Create();
        var (listing, booking, driverId) = await SeedAsync(db, CoRideBookingStatus.InRide, PaymentMethod.Cash);

        var act = () => new DeleteListingHandler(db, FakeServices.Realtime(), FakeServices.Push())
            .Handle(new DeleteListingCommand(driverId, listing.Id, null), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already started*");
        booking.Status.Should().Be(CoRideBookingStatus.InRide);
    }

    [Fact]
    public async Task Complete_ReleasesPassengersWhoNeverBoarded_WithoutCharging()
    {
        using var db = DbContextFactory.Create();
        var (listing, booking, driverId) = await SeedAsync(db, CoRideBookingStatus.DriverArriving, PaymentMethod.Wallet);

        await new CompleteCoRideListingHandler(db, FakeServices.Realtime(), FakeServices.Push(), FakeServices.JobDispatcher())
            .Handle(new CompleteCoRideListingCommand(driverId, listing.Id), CancellationToken.None);

        booking.Status.Should().Be(CoRideBookingStatus.Cancelled);
        db.Wallets.Single().Balance.Should().Be(50_000);
    }

    [Fact]
    public async Task Start_LongBeforeDeparture_IsRefusedWhenSeatsAreBooked()
    {
        using var db = DbContextFactory.Create();
        var (listing, booking, driverId) = await SeedAsync(db, CoRideBookingStatus.Upcoming, PaymentMethod.Cash,
            "open", DateTime.UtcNow.AddHours(2));
        var start = new StartCoRideDepartureHandler(db, FakeServices.Realtime(), FakeServices.Push());

        var act = () => start.Handle(new StartCoRideDepartureCommand(driverId, listing.Id), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*30 minutes before*");

        listing.DepartureAt = DateTime.UtcNow.AddMinutes(20);
        await act();
        booking.Status.Should().Be(CoRideBookingStatus.DriverArriving);
    }

    [Fact]
    public async Task DriverCancelsListing_TellsTheBookedRider()
    {
        using var db = DbContextFactory.Create();
        var (listing, booking, driverId) = await SeedAsync(db, CoRideBookingStatus.Upcoming, PaymentMethod.Cash, "open");
        var realtime = new Moq.Mock<Izigo.Application.Common.Interfaces.IRealtimeService>();

        await new DeleteListingHandler(db, realtime.Object, FakeServices.Push())
            .Handle(new DeleteListingCommand(driverId, listing.Id, null), CancellationToken.None);

        booking.Status.Should().Be(CoRideBookingStatus.Cancelled);
        realtime.Verify(r => r.PublishToUserAsync("rider-1", "coride.booking_updated",
            Moq.It.IsAny<object>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once);
    }

    [Theory]
    [InlineData(1, 60)]  // someone has booked
    [InlineData(0, 2)]   // too soon
    public async Task Driver_CannotMoveDeparture(int seatsTaken, int minutesAhead)
    {
        using var db = DbContextFactory.Create();
        var (listing, _, driverId) = await SeedAsync(db, CoRideBookingStatus.Upcoming, PaymentMethod.Cash, "open");
        listing.SeatsTaken = seatsTaken;
        await db.SaveChangesAsync();
        var before = listing.DepartureAt;

        var act = () => new EditListingHandler(db, Microsoft.Extensions.Options.Options.Create(
                new global::Izigo.Application.Common.Settings.AppSettings()))
            .Handle(new EditListingCommand(driverId, listing.Id,
                new global::Izigo.Application.Features.CoRide.Dtos.EditListingRequest(
                    DateTime.UtcNow.AddMinutes(minutesAhead))), CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        listing.DepartureAt.Should().Be(before);
    }

    [Fact]
    public async Task PaidSeat_ShowsInTheDriversEarnings()
    {
        using var db = DbContextFactory.Create();
        var (_, booking, driverId) = await SeedAsync(db, CoRideBookingStatus.InRide, PaymentMethod.Cash);
        await new AlightPassengerHandler(db, FakeServices.Realtime(), FakeServices.Push(), FakeServices.JobDispatcher())
            .Handle(new AlightPassengerCommand(driverId, booking.Id), CancellationToken.None);

        var home = await new GetDriverHomeHandler(db).Handle(new GetDriverHomeQuery(driverId), CancellationToken.None);
        var week = await new GetEarningsHandler(db).Handle(new GetEarningsQuery(driverId, "week"), CancellationToken.None);
        var days = await new GetEarningsSeriesHandler(db)
            .Handle(new GetEarningsSeriesQuery(driverId, "day", 7), CancellationToken.None);
        var (items, total) = await new GetEarningsTripsHandler(db)
            .Handle(new GetEarningsTripsQuery(driverId, 1, 20), CancellationToken.None);

        home.Today.EarningsTotal.Should().Be(8_250);
        home.Today.TripsCompleted.Should().Be(1);
        week.CashEarnings.Should().Be(8_250);
        days.Series.Single().Earnings.Should().Be(8_250);
        total.Should().Be(1);
        items.Single().DriverEarnings.Should().Be(8_250);

        await new CompleteCoRideListingHandler(db, FakeServices.Realtime(), FakeServices.Push(), FakeServices.JobDispatcher())
            .Handle(new CompleteCoRideListingCommand(driverId, booking.ListingId), CancellationToken.None);
        var jobs = new GetJobsHandler(db);
        var (rides, _) = await jobs.Handle(new GetJobsQuery(driverId, "co_ride", null, null, 1, 20), CancellationToken.None);
        var (packages, _) = await jobs.Handle(new GetJobsQuery(driverId, "package", null, null, 1, 20), CancellationToken.None);
        rides.Single().DriverEarnings.Should().Be(8_250);
        packages.Should().BeEmpty();
    }
}
