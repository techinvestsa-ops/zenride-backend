using FluentAssertions;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Admin.Growth.Commands;
using Izigo.Application.Features.Driver.Commands;
using Izigo.Application.Features.Profile.Queries;
using Izigo.Application.Features.Promotions.Commands;
using Izigo.Application.Features.Promotions.Dtos;
using Izigo.Application.Features.Promotions.Helpers;
using Izigo.Application.Features.Promotions.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Jobs.Processors;
using Izigo.Infrastructure.Persistence;
using Xunit;

namespace Izigo.Application.Tests.Features.Promotions;

public class TripRewardsTests
{
    private static async Task<(ApplicationDbContext Db, User Inviter, User Friend, User Driver)> Market(string? referral = null)
    {
        var db = DbContextFactory.Create();
        var inviter = new User { FirstName = "Awa", Phone = "+224600000101", Role = UserRole.Rider, Status = UserStatus.Active, ReferralCode = "AWA12345" };
        var friend = new User { FirstName = "Ibou", Phone = "+224600000102", Role = UserRole.Rider, Status = UserStatus.Active };
        var driver = new User { FirstName = "Drv", Phone = "+224600000103", Role = UserRole.Driver, Status = UserStatus.Active };
        db.Users.AddRange(inviter, friend, driver);
        db.Wallets.AddRange(new Izigo.Domain.Entities.Wallet { UserId = inviter.Id }, new Izigo.Domain.Entities.Wallet { UserId = friend.Id });
        db.DriverProfiles.Add(new DriverProfile { UserId = driver.Id, KycStatus = KycStatus.Approved });
        db.DriverWallets.Add(new DriverWallet { DriverId = driver.Id });
        db.PlatformConfigs.Add(new PlatformConfig { Market = "ci", Currency = "GNF", ReferralConfigJson = referral });
        await db.SaveChangesAsync();
        return (db, inviter, friend, driver);
    }

    /// <summary>The driver finishes a trip and the queued job runs, as in production.</summary>
    private static async Task Finish(ApplicationDbContext db, string riderId, string driverId, int runs = 1)
    {
        var trip = new Trip
        {
            RiderId = riderId, DriverId = driverId, JobState = JobState.ArrivedAtDropoff, Vertical = Vertical.Ride,
            Market = "ci", Currency = "GNF", PaymentMethod = PaymentMethod.Cash, FareGross = 10_000,
        };
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        await new CompleteJobHandler(db, FakeServices.Realtime(), FakeServices.Push(), FakeServices.JobDispatcher())
            .Handle(new CompleteJobCommand(driverId, trip.Id), default);
        var job = db.BackgroundJobs.Single(j => j.Type == TripRewards.JobPrefix + trip.Id);
        for (var i = 0; i < runs; i++)
        {
            job.Status = "queued";
            await new RewardsJobProcessor(db, FakeServices.Push(), FakeServices.Realtime(), FakeServices.AppSettings())
                .ProcessAsync(job.Id, default);
        }
        job.Status.Should().Be("completed");
    }

    private static Task Redeem(ApplicationDbContext db, User friend) =>
        new RedeemReferralHandler(db, FakeServices.AppSettings())
            .Handle(new RedeemReferralCommand(friend.Id, new RedeemReferralRequest("AWA12345")), default);

    private static long Wallet(ApplicationDbContext db, User u) => db.Wallets.Single(w => w.UserId == u.Id).Balance;

    [Fact]
    public async Task The_inviter_is_paid_once_after_the_friends_first_trip()
    {
        var (db, inviter, friend, driver) = await Market();
        using var _ = db;
        await Redeem(db, friend);
        Wallet(db, friend).Should().Be(10_000);
        Wallet(db, inviter).Should().Be(0);

        await Finish(db, friend.Id, driver.Id, runs: 2);
        await Finish(db, friend.Id, driver.Id);

        Wallet(db, inviter).Should().Be(500);
        db.Notifications.Count(n => n.UserId == inviter.Id).Should().Be(1);
        var page = await new GetReferralHandler(db, FakeServices.AppSettings()).Handle(new GetReferralQuery(inviter.Id), default);
        (page.InvitedCount, page.EarnedTotal, page.RewardPerInvite).Should().Be((1, 500L, 500L));
    }

    [Fact]
    public async Task Staff_settings_decide_the_amounts_the_trips_and_the_ceiling()
    {
        var (db, inviter, friend, driver) = await Market(
            """{"reward_referrer":3000,"reward_referred":7000,"qualification_trips":2,"cap":4000}""");
        using var _ = db;
        await Redeem(db, friend);
        Wallet(db, friend).Should().Be(7_000);

        await Finish(db, friend.Id, driver.Id);
        Wallet(db, inviter).Should().Be(0);
        await Finish(db, friend.Id, driver.Id);
        Wallet(db, inviter).Should().Be(3_000);

        var second = new User { FirstName = "Sira", Phone = "+224600000104", Role = UserRole.Rider, Status = UserStatus.Active, ReferredByUserId = inviter.Id };
        db.Users.Add(second);
        await db.SaveChangesAsync();
        await Finish(db, second.Id, driver.Id);
        await Finish(db, second.Id, driver.Id);
        Wallet(db, inviter).Should().Be(3_000);   // 6,000 would pass the ceiling
    }

    private static Incentive Bonus(string condition = """{"trips":2}""", long? budget = null, DateTime? from = null, DateTime? to = null) => new()
    {
        Title = "Weekend push", Audience = "driver", ConditionJson = condition, Reward = 25_000, Currency = "GNF",
        BudgetCap = budget, StartsAt = from ?? DateTime.UtcNow.AddHours(-1), EndsAt = to, Market = "ci",
    };

    [Fact]
    public async Task A_driver_sees_progress_and_is_paid_once_at_the_target()
    {
        var (db, _, friend, driver) = await Market();
        using var _1 = db;
        db.Incentives.Add(Bonus());
        db.Trips.Add(new Trip { DriverId = driver.Id, JobState = JobState.Completed, CompletedAt = DateTime.UtcNow.AddDays(-2) });
        await db.SaveChangesAsync();
        async Task<IncentiveDto> Seen() => (await new GetIncentivesHandler(db).Handle(new GetIncentivesQuery(driver.Id), default)).Single();

        await Finish(db, friend.Id, driver.Id);
        var half = await Seen();
        (half.Progress, half.Target, half.IsPaid).Should().Be((1, 2, false));
        db.DriverWallets.Single().AvailableBalance.Should().Be(0);

        await Finish(db, friend.Id, driver.Id, runs: 2);
        await Finish(db, friend.Id, driver.Id);
        var full = await Seen();
        (full.Progress, full.Target, full.IsPaid).Should().Be((2, 2, true));
        db.DriverWallets.Single().AvailableBalance.Should().Be(25_000);
        db.Incentives.Single().BudgetUsed.Should().Be(25_000);
        db.DriverWalletTransactions.Single(t => t.Type == "bonus").Amount.Should().Be(25_000);
    }

    [Fact]
    public async Task Shared_rides_count_once_each_however_many_seats()
    {
        var (db, _, friend, driver) = await Market();
        using var _1 = db;
        var bonus = Bonus();
        var listing = new CoRideListing { DriverId = driver.Id };
        db.AddRange(bonus, listing);
        for (var i = 0; i < 3; i++)
            db.CoRideBookings.Add(new CoRideBooking { ListingId = listing.Id, RiderId = friend.Id, Status = CoRideBookingStatus.Completed, AlightedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        (await IncentiveProgress.TripsAsync(db, bonus, driver.Id, default)).Should().Be(1);
    }

    [Fact]
    public async Task A_bonus_out_of_money_over_or_uncheckable_is_neither_shown_nor_paid()
    {
        var (db, _, friend, driver) = await Market();
        using var _1 = db;
        db.Incentives.AddRange(
            Bonus("""{"trips":1}""", budget: 20_000),
            Bonus("""{"trips":1,"zone":"Kaloum"}"""), Bonus("{}"),
            Bonus("""{"trips":1}""", from: DateTime.UtcNow.AddDays(-3), to: DateTime.UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();

        await Finish(db, friend.Id, driver.Id);

        db.DriverWallets.Single().AvailableBalance.Should().Be(0);
        (await new GetIncentivesHandler(db).Handle(new GetIncentivesQuery(driver.Id), default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Staff_cannot_create_a_driver_bonus_nothing_would_pay()
    {
        var (db, _, _, _) = await Market();
        using var _1 = db;
        Task<GrowthResult> Create(object condition) => new CreateIncentiveHandler(db, FakeServices.Audit()).Handle(
            new CreateIncentiveCommand("Push", "driver", condition, 5_000, "GNF", null, null, null, "ci", "s", "s"), default);

        (await Create(new { hours = 5 })).ErrorCode.Should().Be("TRIPS_CONDITION_REQUIRED");
        (await Create(new { trips = 5 })).Success.Should().BeTrue();
    }
}
