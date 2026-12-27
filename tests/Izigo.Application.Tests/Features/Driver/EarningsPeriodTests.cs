using FluentAssertions;
using Izigo.Application.Features.Driver.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Xunit;

namespace Izigo.Application.Tests.Features.Driver;

/// <summary>The earnings page splits a calendar week by how trips were paid, before and after commission.</summary>
public class EarningsPeriodTests
{
    private static DateTime Monday()
    {
        var today = DateTime.UtcNow.Date;
        return today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
    }

    private static Trip Done(DateTime at, PaymentMethod pay, Vertical vertical, long earned, long commission) => new()
    {
        RiderId = "usr_rdr", DriverId = "usr_drv", JobState = JobState.Completed, Vertical = vertical,
        Market = "gn", Currency = "GNF", ServiceClass = ServiceClass.ZenCar, PaymentMethod = pay,
        DriverEarnings = earned, CommissionAmount = commission, CompletedAt = at,
    };

    [Fact]
    public async Task Weeks_do_not_overlap_and_the_parts_add_up()
    {
        using var db = DbContextFactory.Create();
        var monday = Monday();
        db.Trips.AddRange(
            Done(monday, PaymentMethod.Cash, Vertical.Ride, 7_500, 2_500),
            Done(monday, PaymentMethod.Wallet, Vertical.Ride, 3_000, 1_000),
            Done(monday, PaymentMethod.Wallet, Vertical.Package, 1_500, 500),
            Done(monday.AddSeconds(-1), PaymentMethod.Cash, Vertical.Ride, 750, 250));
        await db.SaveChangesAsync();
        var handler = new GetEarningsHandler(db);

        var now = await handler.Handle(new GetEarningsQuery("usr_drv", "current_week"), default);
        var last = await handler.Handle(new GetEarningsQuery("usr_drv", "last_week"), default);

        now.TotalEarnings.Should().Be(12_000);
        now.Commission.Should().Be(4_000);
        now.CashTripFares.Should().Be(10_000);
        now.InAppTripFares.Should().Be(6_000);
        (now.CashTripFares + now.InAppTripFares + now.SeatFares).Should().Be(now.TotalEarnings + now.Commission);
        now.WalletRideEarnings.Should().Be(3_000);
        now.WalletRides.Should().Be(1);
        now.WalletDeliveryEarnings.Should().Be(1_500);
        now.WalletDeliveries.Should().Be(1);
        last.TotalEarnings.Should().Be(750);
        last.TotalTrips.Should().Be(1);
    }

    [Fact]
    public async Task Each_day_also_says_what_the_commission_was()
    {
        using var db = DbContextFactory.Create();
        db.Trips.Add(Done(DateTime.UtcNow, PaymentMethod.Cash, Vertical.Ride, 7_500, 2_500));
        await db.SaveChangesAsync();

        var days = await new GetEarningsSeriesHandler(db).Handle(new GetEarningsSeriesQuery("usr_drv", "day", 7), default);

        days.Series.Single().Commission.Should().Be(2_500);
    }
}
