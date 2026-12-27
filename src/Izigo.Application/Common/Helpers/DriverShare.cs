using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Common.Helpers;

/// <summary>
/// How a fare is divided. Promos are ZenRide's cost: the driver is paid on the
/// full fare, whatever discount the rider was given.
/// </summary>
public static class DriverShare
{
    /// <summary>The fare before any promo.</summary>
    public static long FullFare(Trip trip) => trip.FareGross + trip.FareWaiting + trip.FareServiceFee + trip.FareTip;

    /// <summary>What the rider hands over, in cash or from the wallet.</summary>
    public static long RiderPays(Trip trip) => FullFare(trip) - trip.FareDiscount;

    public static (long Commission, long Earnings) Split(Trip trip, decimal rate)
    {
        var full = FullFare(trip);
        var commission = (long)(full * rate);
        return (commission, full - commission);
    }

    /// <summary>What the driver will earn, worked out exactly as when the trip completes.</summary>
    public static async Task<long> EstimateAsync(IApplicationDbContext db, Trip trip, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var rate = await db.CommissionConfigs
            .Where(c => c.Market == trip.Market && c.EffectiveFrom <= now)
            .OrderByDescending(c => c.EffectiveFrom)
            .Select(c => (decimal?)c.CommissionRate)
            .FirstOrDefaultAsync(ct) ?? 0.25m;
        return Split(trip, rate).Earnings;
    }
}
