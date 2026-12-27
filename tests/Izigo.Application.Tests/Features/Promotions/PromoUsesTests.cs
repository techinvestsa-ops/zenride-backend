using FluentAssertions;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Admin.Growth.Queries;
using Izigo.Application.Features.Promotions.Commands;
using Izigo.Application.Features.Promotions.Dtos;
using Izigo.Application.Features.Promotions.Queries;
using Izigo.Application.Features.Quotes.Commands;
using Izigo.Application.Features.Quotes.Dtos;
using Izigo.Application.Features.Rides.Commands;
using Izigo.Application.Features.Rides.Dtos;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Promotions;

public class PromoUsesTests
{
    private static ApplicationDbContext Db(int perUser = 1, int cap = 0, bool firstOnly = false, string? name = null)
    {
        var db = DbContextFactory.Create(name);
        db.Users.AddRange(Rider("a"), Rider("b"));
        db.Coupons.Add(new Coupon
        {
            Code = "ZEN20", Title = "Twenty off", DiscountType = "percent", Value = 20, Market = "ci",
            PerUserLimit = perUser, TotalCap = cap, FirstTripOnly = firstOnly,
        });
        db.SaveChanges();
        return db;
    }

    private static User Rider(string n)
    {
        var u = new User { FirstName = n, Phone = $"+22460000000{n}", Role = UserRole.Rider, Status = UserStatus.Active };
        typeof(User).GetProperty("Id")!.SetValue(u, n);
        return u;
    }

    private static Task<QuoteDto> Quote(ApplicationDbContext db, string rider, string? code = "ZEN20", string vertical = "ride") =>
        new CreateQuoteHandler(db, FakeServices.Geo(), FakeServices.QuoteSettings()).Handle(new CreateQuoteCommand(rider,
            new CreateQuoteRequest(vertical, new QuoteLocationInput("Kaloum", 9.509, -13.712, null),
                new QuoteLocationInput("Ratoma", 9.58, -13.65, null), null, null, null, code)), default);

    private static Task<RideDetailDto> Book(ApplicationDbContext db, string rider, QuoteDto quote) =>
        new CreateRideHandler(db, new Mock<IIdempotencyService>().Object, FakeServices.AppSettings(),
                FakeServices.QuoteSettings(), FakeServices.JobDispatcher(), FakeServices.Realtime())
            .Handle(new CreateRideCommand(rider,
                new CreateRideRequest(quote.QuoteId, quote.Options[0].ClassCode, "cash", null, null, null, null), null), default);

    private static async Task Set(ApplicationDbContext db, string tripId, JobState state)
    {
        db.Trips.Single(t => t.Id == tripId).JobState = state;
        await db.SaveChangesAsync();
    }

    private static long Off(QuoteDto q) => q.Options[0].Fare.Discount;

    [Fact]
    public async Task A_promo_works_as_often_as_one_rider_may_use_it()
    {
        using var db = Db(perUser: 1);
        var first = await Quote(db, "a");
        Off(first).Should().BeGreaterThan(0);
        var ride = await Book(db, "a", first);
        await Set(db, ride.TripId, JobState.Completed);

        Off(await Quote(db, "a")).Should().Be(0);
        Off(await Quote(db, "b")).Should().BeGreaterThan(0);
        db.Coupons.Single().RedemptionCount.Should().Be(1);
        (await new GetCouponsHandler(db).Handle(new GetCouponsQuery("a"), default)).Should().BeEmpty();
        (await new GetCouponsHandler(db).Handle(new GetCouponsQuery("b"), default)).Should().HaveCount(1);

        var check = await new ValidateCouponHandler(db).Handle(new ValidateCouponCommand("a",
            new ValidateCouponRequest("zen20", "ride", (await Quote(db, "a", null)).QuoteId)), default);
        check.ErrorCode.Should().Be("COUPON_ALREADY_USED");
    }

    [Theory]
    [InlineData(JobState.CancelledByRider)]
    [InlineData(JobState.CancelledByDriver)]
    [InlineData(JobState.CancelledByAdmin)]
    [InlineData(JobState.Expired)]
    public async Task A_ride_that_never_happens_gives_the_use_back(JobState state)
    {
        using var db = Db(perUser: 1, cap: 1);
        var ride = await Book(db, "a", await Quote(db, "a"));
        await Set(db, ride.TripId, JobState.Accepted);
        Off(await Quote(db, "a")).Should().Be(0);
        Off(await Quote(db, "b")).Should().Be(0);

        await Set(db, ride.TripId, state);

        Off(await Quote(db, "a")).Should().BeGreaterThan(0);
        Off(await Quote(db, "b")).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task The_total_cap_holds_even_for_a_price_quoted_before_it_ran_out()
    {
        using var db = Db(perUser: 0, cap: 1);
        var (a, b) = (await Quote(db, "a"), await Quote(db, "b"));
        await Book(db, "a", a);

        await ((Func<Task>)(() => Book(db, "b", b))).Should().ThrowAsync<InvalidOperationException>().WithMessage("*run out*");
        db.Trips.Count().Should().Be(1);
    }

    [Fact]
    public async Task Searching_again_keeps_the_discount()
    {
        using var db = Db(perUser: 1, cap: 1);
        await Book(db, "a", await Quote(db, "a"));

        var again = await Quote(db, "a");
        Off(again).Should().BeGreaterThan(0);
        await Book(db, "a", again);

        db.Trips.Count(t => t.JobState == JobState.Broadcasting).Should().Be(1);
        db.Coupons.Single().RedemptionCount.Should().Be(1);
    }

    [Fact]
    public async Task Two_bookings_at_once_cannot_both_take_the_last_use()
    {
        var name = Guid.NewGuid().ToString();
        using var one = Db(perUser: 0, cap: 1, name: name);
        var (a, b) = (await Quote(one, "a"), await Quote(one, "b"));
        using var two = DbContextFactory.Create(name);
        await two.Coupons.SingleAsync();   // the second request has read the promo already

        await Book(one, "a", a);
        // Same instant: it still sees no trip, so only the save can refuse it.
        var coupon = two.Coupons.Local.Single();
        coupon.RedemptionCount = 1;
        coupon.UpdatedAt = DateTime.UtcNow;
        await ((Func<Task>)(() => two.SaveChangesAsync())).Should().ThrowAsync<DbUpdateConcurrencyException>();
        b.Should().NotBeNull();
    }

    [Fact]
    public async Task A_code_that_was_refused_is_not_counted_as_used()
    {
        using var db = Db(firstOnly: true);
        db.Trips.Add(new Trip { RiderId = "a", JobState = JobState.Completed });
        await db.SaveChangesAsync();

        var ride = await Book(db, "a", await Quote(db, "a"));

        db.Quotes.Single(q => q.Id == db.Trips.Single(t => t.Id == ride.TripId).QuoteId).PromoCode.Should().BeNull();
        db.Coupons.Single().RedemptionCount.Should().Be(0);
    }

    [Fact]
    public async Task The_dashboard_report_survives_a_rider_who_used_a_promo_twice()
    {
        using var db = Db(perUser: 0);
        for (var i = 0; i < 2; i++)
            await Set(db, (await Book(db, "a", await Quote(db, "a"))).TripId, JobState.Completed);

        var report = await new GetCouponPerformanceHandler(db).Handle(new GetCouponPerformanceQuery("ZEN20", "ci"), default);
        report!.TripsDriven.Should().Be(2);
        report.NewRidersAcquired.Should().Be(1);
    }
}
