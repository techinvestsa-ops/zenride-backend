using FluentAssertions;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Driver.Commands;
using Izigo.Application.Features.Quotes.Dtos;
using Izigo.Application.Features.Rides.Commands;
using Izigo.Application.Features.Rides.Dtos;
using Izigo.Application.Features.Rides.Helpers;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Rides;

/// <summary>Rules that keep a trip honest: status, cancelling, paying, and two people acting at once.</summary>
public class TripSafetyTests
{
    private static Trip NewTrip(JobState state, string? driver = "driver1") => new()
    {
        Code = "ZR-TEST", Vertical = Vertical.Ride, ServiceClass = ServiceClass.ZenCar,
        RiderId = "rider1", DriverId = driver, Market = "ci", Currency = "XOF", JobState = state,
        PickupLabel = "A", DropoffLabel = "B", PaymentMethod = PaymentMethod.Cash, FareGross = 1200,
    };

    private static CancelRideHandler Cancel(ApplicationDbContext db) =>
        new(db, FakeServices.Realtime(), FakeServices.Push());

    [Theory]
    [InlineData(JobState.PickedUp, "in_progress")]
    [InlineData(JobState.EnRouteToDropoff, "in_progress")]
    [InlineData(JobState.ArrivedAtDropoff, "arrived_at_dropoff")]
    public void RiderStatus_ArrivesOnlyAtTheDropoff(JobState state, string expected) =>
        RideProjector.ToRiderStatus(state).Should().Be(expected);

    [Theory]
    [InlineData(JobState.PickedUp)]
    [InlineData(JobState.EnRouteToDropoff)]
    [InlineData(JobState.ArrivedAtDropoff)]
    public async Task Rider_CannotCancelOnceOnBoard(JobState state)
    {
        using var db = DbContextFactory.Create();
        var trip = NewTrip(state);
        db.Trips.Add(trip);
        await db.SaveChangesAsync();

        var act = () => Cancel(db).Handle(new CancelRideCommand("rider1", trip.Id, "x", null), default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("CONFLICT: The trip has started*");
        trip.JobState.Should().Be(state);
    }

    [Theory]
    [InlineData(5000, true, 3000)]
    [InlineData(100, false, 100)]
    public async Task CancellationFee_IsTakenOnlyWhenTheWalletCoversIt(long balance, bool charged, long left)
    {
        using var db = DbContextFactory.Create();
        var trip = NewTrip(JobState.ArrivedAtPickup);
        db.Trips.Add(trip);
        db.Wallets.Add(new Izigo.Domain.Entities.Wallet { UserId = "rider1", Balance = balance });
        await db.SaveChangesAsync();

        var result = await Cancel(db).Handle(new CancelRideCommand("rider1", trip.Id, "x", null), default);

        result.CancellationFee.Should().Be(2_000);
        result.Charged.Should().Be(charged);
        db.Wallets.Single().Balance.Should().Be(left);
        db.WalletTransactions.Count().Should().Be(charged ? 1 : 0);
    }

    [Theory]
    [InlineData(JobState.Accepted)]
    [InlineData(JobState.EnRouteToPickup)]
    public async Task DriverCancellingBeforePickup_SearchesAgainForTheRider(JobState state)
    {
        using var db = DbContextFactory.Create();
        var trip = NewTrip(state);
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        var jobs = new Mock<IJobDispatcher>();

        await new CancelJobHandler(db, FakeServices.Realtime(), FakeServices.Push(), jobs.Object)
            .Handle(new CancelJobCommand("driver1", trip.Id, "vehicle_issue"), default);

        trip.JobState.Should().Be(JobState.Broadcasting);
        trip.DriverId.Should().BeNull();
        db.TripStateHistories.Should().Contain(h => h.State == JobState.RejectedByDriver && h.ActorId == "driver1");
        jobs.Verify(j => j.Enqueue(It.IsAny<string>(), $"dispatch:{trip.Id}"), Times.Once);
    }

    [Fact]
    public async Task DriverCancellingAtPickup_EndsTheTrip()
    {
        using var db = DbContextFactory.Create();
        var trip = NewTrip(JobState.ArrivedAtPickup);
        db.Trips.Add(trip);
        await db.SaveChangesAsync();

        await new CancelJobHandler(db, FakeServices.Realtime(), FakeServices.Push(), FakeServices.JobDispatcher())
            .Handle(new CancelJobCommand("driver1", trip.Id, "no_show"), default);

        trip.JobState.Should().Be(JobState.CancelledByDriver);
    }

    [Theory]
    [InlineData("cash", PaymentMethod.Cash)]
    [InlineData("wallet", PaymentMethod.Wallet)]
    public void TripsTakeCashOrWallet(string value, PaymentMethod expected) =>
        TripPayments.Parse(value).Should().Be(expected);

    [Theory]
    [InlineData("orange_money")]
    [InlineData("card")]
    [InlineData("wave")]
    [InlineData("nonsense")]
    [InlineData(null)]
    public void TripsRefuseMethodsNothingCharges(string? value)
    {
        var act = () => TripPayments.Parse(value);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task SwitchingToWallet_NeedsTheMoneyInIt()
    {
        using var db = DbContextFactory.Create();
        var trip = NewTrip(JobState.EnRouteToDropoff);
        db.Trips.Add(trip);
        db.Wallets.Add(new Izigo.Domain.Entities.Wallet { UserId = "rider1", Balance = 10 });
        await db.SaveChangesAsync();

        var act = () => new ChangePaymentMethodHandler(db)
            .Handle(new ChangePaymentMethodCommand("rider1", trip.Id, "wallet"), default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Insufficient*");
        trip.PaymentMethod.Should().Be(PaymentMethod.Cash);
    }

    [Fact]
    public async Task AcceptAndCancelAtOnce_OnlyOneWins()
    {
        var name = Guid.NewGuid().ToString();
        string id;
        using (var seed = DbContextFactory.Create(name))
        {
            var trip = NewTrip(JobState.Offered);
            seed.Trips.Add(trip);
            await seed.SaveChangesAsync();
            id = trip.Id;
        }

        using var driver = DbContextFactory.Create(name);
        using var rider = DbContextFactory.Create(name);
        var seenByDriver = await driver.Trips.SingleAsync(t => t.Id == id);
        var seenByRider = await rider.Trips.SingleAsync(t => t.Id == id);

        seenByRider.JobState = JobState.CancelledByRider;
        await rider.SaveChangesAsync();
        seenByDriver.JobState = JobState.Accepted;
        var accept = () => driver.SaveChangesAsync();

        await accept.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [Fact]
    public async Task TwoSpendsOfOneBalance_OnlyOneWins()
    {
        var name = Guid.NewGuid().ToString();
        using (var seed = DbContextFactory.Create(name))
        {
            seed.Wallets.Add(new Izigo.Domain.Entities.Wallet { UserId = "rider1", Balance = 1000 });
            await seed.SaveChangesAsync();
        }

        using var a = DbContextFactory.Create(name);
        using var b = DbContextFactory.Create(name);
        (await a.Wallets.SingleAsync()).Balance -= 1000;
        (await b.Wallets.SingleAsync()).Balance -= 1000;
        await a.SaveChangesAsync();
        var second = () => b.SaveChangesAsync();

        await second.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    private static async Task<(ApplicationDbContext Db, CreateRideCommand Command)> ReadyToBook()
    {
        var db = DbContextFactory.Create();
        var quote = new Quote
        {
            RiderId = "rider1", Vertical = Vertical.Ride, PickupLabel = "A", DropoffLabel = "B", Currency = "GNF",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5),
            OptionsJson = System.Text.Json.JsonSerializer.Serialize(new[]
            {
                new Izigo.Application.Features.Quotes.Dtos.QuoteOptionDto("zen_car", "Zen Car", "", 4, 3, 10, true,
                    new QuoteFareDto(17_000, 2_000, 15_000, 0, 0, 0)),
            }),
        };
        db.Quotes.Add(quote);
        await db.SaveChangesAsync();
        return (db, new CreateRideCommand("rider1",
            new CreateRideRequest(quote.Id, "zen_car", "cash", null, null, null, null), null));
    }

    private static CreateRideHandler Book(ApplicationDbContext db) => new(db, new Mock<IIdempotencyService>().Object,
        FakeServices.AppSettings(), FakeServices.QuoteSettings(),
        FakeServices.JobDispatcher(), FakeServices.Realtime());

    [Theory]
    [InlineData(JobState.Broadcasting)]
    [InlineData(JobState.Offered)]
    public async Task BookingAgain_ClosesTheRequestNobodyTook(JobState state)
    {
        var (db, command) = await ReadyToBook();
        using var _ = db;
        var old = NewTrip(state, driver: null);
        db.Trips.Add(old);
        await db.SaveChangesAsync();

        var booked = await Book(db).Handle(command, default);

        old.JobState.Should().Be(JobState.CancelledByRider);
        booked.Status.Should().Be("searching");
        db.Trips.Count(t => t.JobState == JobState.Broadcasting).Should().Be(1);
    }

    [Theory]
    [InlineData(JobState.Accepted)]
    [InlineData(JobState.EnRouteToDropoff)]
    public async Task BookingAgain_IsRefusedWhileARideIsUnderWay(JobState state)
    {
        var (db, command) = await ReadyToBook();
        using var _ = db;
        db.Trips.Add(NewTrip(state));
        await db.SaveChangesAsync();

        await FluentActions.Awaiting(() => Book(db).Handle(command, default)).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("*already have a ride*");
        db.Trips.Should().HaveCount(1);
    }

    [Fact]
    public async Task BookingNow_LeavesARideBookedForLaterAlone()
    {
        var (db, command) = await ReadyToBook();
        using var _ = db;
        var later = NewTrip(JobState.Broadcasting, driver: null);
        later.ScheduledAt = DateTime.UtcNow.AddHours(8);
        db.Trips.Add(later);
        await db.SaveChangesAsync();

        await Book(db).Handle(command, default);

        later.JobState.Should().Be(JobState.Broadcasting);
    }

    [Fact]
    public async Task MarketMoney_FollowsTheDashboardSettings()
    {
        using var db = DbContextFactory.Create();
        (await MarketMoney.CurrencyAsync(db, default)).Should().Be("GNF");
        (await MarketMoney.CashCapAsync(db, default)).Should().Be(150_000);

        db.PlatformConfigs.Add(new PlatformConfig { Market = "ci", Currency = "XOF" });
        db.CommissionConfigs.AddRange(
            new CommissionConfig { Market = "ci", Version = 1, CashSettlementCap = 1, EffectiveFrom = DateTime.UtcNow.AddDays(-2) },
            new CommissionConfig { Market = "ci", Version = 2, CashSettlementCap = 80_000, EffectiveFrom = DateTime.UtcNow.AddDays(-1) },
            new CommissionConfig { Market = "ci", Version = 3, CashSettlementCap = 5, EffectiveFrom = DateTime.UtcNow.AddDays(3) },
            new CommissionConfig { Market = "ng", Version = 9, CashSettlementCap = 7, EffectiveFrom = DateTime.UtcNow.AddDays(-1) });
        await db.SaveChangesAsync();
        (await MarketMoney.CurrencyAsync(db, default)).Should().Be("XOF");
        (await MarketMoney.CashCapAsync(db, default)).Should().Be(80_000);
    }

    [Fact]
    public void Model_HasNoChangesWithoutAMigration()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=unused;Database=unused").Options);
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }
}
