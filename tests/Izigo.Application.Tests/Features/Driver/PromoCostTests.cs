using FluentAssertions;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Features.Driver.Commands;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Xunit;

namespace Izigo.Application.Tests.Features.Driver;

/// <summary>ZenRide pays for promos: the driver earns 15,000 on a 20,000 fare whatever the rider was let off.</summary>
public class PromoCostTests
{
    [Theory]
    //          method                discount  owes   credit  wallet after
    [InlineData(PaymentMethod.Cash,        0,   5_000,     0,      0)]
    [InlineData(PaymentMethod.Cash,    4_000,   1_000,     0,      0)]
    [InlineData(PaymentMethod.Cash,    5_000,       0,     0,      0)]
    [InlineData(PaymentMethod.Cash,    8_000,       0, 3_000,  3_000)]
    [InlineData(PaymentMethod.Cash,   20_000,       0, 15_000, 15_000)]
    [InlineData(PaymentMethod.Wallet,      0,       0,     0, 15_000)]
    [InlineData(PaymentMethod.Wallet,  4_000,       0,     0, 15_000)]
    [InlineData(PaymentMethod.Wallet,  8_000,       0,     0, 15_000)]
    public async Task The_driver_earns_the_same_with_or_without_a_promo(
        PaymentMethod pay, long discount, long owes, long credit, long walletAfter)
    {
        using var db = DbContextFactory.Create();
        db.DriverProfiles.Add(new DriverProfile { UserId = "drv", KycStatus = KycStatus.Approved });
        db.DriverWallets.Add(new DriverWallet { DriverId = "drv" });
        db.Wallets.Add(new Izigo.Domain.Entities.Wallet { UserId = "rdr", Balance = 50_000 });
        var trip = new Trip
        {
            RiderId = "rdr", DriverId = "drv", JobState = JobState.ArrivedAtDropoff, Vertical = Vertical.Ride,
            Market = "ci", Currency = "GNF", PaymentMethod = pay, FareGross = 20_000, FareDiscount = discount,
        };
        db.Trips.Add(trip);
        await db.SaveChangesAsync();
        (await DriverShare.EstimateAsync(db, trip, default)).Should().Be(15_000);   // what the offer promised

        await new CompleteJobHandler(db, FakeServices.Realtime(), FakeServices.Push(), FakeServices.JobDispatcher())
            .Handle(new CompleteJobCommand("drv", trip.Id), default);

        var paid = 20_000 - discount;
        var wallet = db.DriverWallets.Single();
        (trip.DriverEarnings, trip.CommissionAmount).Should().Be((15_000L, 5_000L));
        (wallet.PendingCashSettlement, wallet.AvailableBalance).Should().Be((owes, walletAfter));
        (trip.CashToRemit, trip.WalletCredit).Should().Be((owes, credit));
        db.Wallets.Single().Balance.Should().Be(pay == PaymentMethod.Wallet ? 50_000 - paid : 50_000);
        if (pay == PaymentMethod.Cash)
        {
            trip.CashCollected.Should().Be(paid);
            (paid - owes + credit).Should().Be(15_000);   // cash kept plus credit
        }
        db.DriverWalletTransactions.Count(t => t.Type == "promo_credit").Should().Be(credit > 0 ? 1 : 0);
    }
}
