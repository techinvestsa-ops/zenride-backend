using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.CoRide.Helpers;

internal readonly record struct DriverFix(decimal Lat, decimal Lng);

internal static class CoRidePresence
{
    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);

    public static string NewBoardingCode(IReadOnlyCollection<string> taken)
    {
        for (var i = 0; i < 50; i++)
        {
            var code = Random.Shared.Next(100, 1000).ToString();
            if (!taken.Contains(code)) return code;
        }
        throw new InvalidOperationException("CONFLICT: No boarding code is free on this trip.");
    }

    public static async Task<DriverFix> RequireFixAsync(
        IApplicationDbContext db, string driverId, CancellationToken ct)
    {
        var fix = await LatestFixAsync(db, driverId, ct);
        if (fix is null)
            throw new InvalidOperationException(
                "CONFLICT: Share your live location before confirming this passenger.");
        return fix.Value;
    }

    public static async Task<DriverFix?> LatestFixAsync(
        IApplicationDbContext db, string driverId, CancellationToken ct)
    {
        var dp = await db.DriverProfiles.AsNoTracking()
            .FirstOrDefaultAsync(d => d.UserId == driverId, ct);
        if (dp?.LastLat is not decimal lat || dp.LastLng is not decimal lng) return null;
        if (dp.LastLocationAt is null || dp.LastLocationAt < DateTime.UtcNow - FreshFor) return null;
        return new DriverFix(lat, lng);
    }

    public static async Task AlightAsync(
        IApplicationDbContext db,
        CoRideBooking booking,
        CoRideListing listing,
        DriverFix? fix,
        CancellationToken ct)
    {
        if (booking.AlightedAt == null)
        {
            booking.AlightedAt = DateTime.UtcNow;
            if (fix is DriverFix point)
            {
                booking.AlightLat = point.Lat;
                booking.AlightLng = point.Lng;
            }
        }

        booking.Status = CoRideBookingStatus.Completed;
        if (booking.PaymentMethod == PaymentMethod.Wallet)
            await RiderWalletPayments.DebitAsync(db, booking.RiderId, booking.Total,
                $"Co-ride to {listing.ToLabel}", listing.Id, booking.Id, ct);

        await SettleDriverAsync(db, booking, listing, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Pays the driver for a seat the way a normal trip does: wallet fares are
    /// credited less commission, cash fares leave the commission owed.
    /// </summary>
    private static async Task SettleDriverAsync(
        IApplicationDbContext db, CoRideBooking booking, CoRideListing listing, CancellationToken ct)
    {
        var dp = await db.DriverProfiles
            .Include(d => d.DriverWallet)
            .FirstOrDefaultAsync(d => d.UserId == listing.DriverId, ct);
        if (dp is null) return;

        var market = await db.PlatformConfigs.Select(c => c.Market).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(market)) market = "ci";
        var config = await db.CommissionConfigs
            .Where(c => c.Market == market && c.EffectiveFrom <= DateTime.UtcNow)
            .OrderByDescending(c => c.EffectiveFrom)
            .FirstOrDefaultAsync(ct);
        var commission = (long)(booking.Total * (config?.CommissionRate ?? 0.25m));
        var wallet = await DriverWallets.ForAsync(db, dp, ct);

        booking.DriverEarnings = booking.Total - commission;

        var isCash = booking.PaymentMethod == PaymentMethod.Cash;
        if (isCash) wallet.PendingCashSettlement += commission;
        else wallet.AvailableBalance += booking.Total - commission;

        db.DriverWalletTransactions.Add(new DriverWalletTransaction
        {
            DriverWalletId = wallet.Id,
            Type           = isCash ? "cash_trip" : "trip_earning",
            Amount         = isCash ? booking.Total : booking.Total - commission,
            BalanceAfter   = wallet.AvailableBalance,
            Status         = PaymentStatus.Succeeded,
            ReferenceId    = booking.Id,
            Reason         = isCash
                ? $"Cash co-ride to {listing.ToLabel} — commission {commission} owed"
                : $"Co-ride to {listing.ToLabel}",
        });
    }
}
