using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Common.Helpers;

public static class DriverShare
{
    /// <summary>What the driver will earn, worked out exactly as when the trip completes.</summary>
    public static async Task<long> EstimateAsync(IApplicationDbContext db, Trip trip, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var rate = await db.CommissionConfigs
            .Where(c => c.Market == trip.Market && c.EffectiveFrom <= now)
            .OrderByDescending(c => c.EffectiveFrom)
            .Select(c => (decimal?)c.CommissionRate)
            .FirstOrDefaultAsync(ct) ?? 0.25m;
        var gross = trip.FareGross + trip.FareServiceFee - trip.FareDiscount;
        return gross - (long)(gross * rate);
    }
}
