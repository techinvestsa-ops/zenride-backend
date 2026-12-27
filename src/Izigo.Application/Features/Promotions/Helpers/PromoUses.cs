using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Promotions.Helpers;

/// <summary>
/// How often a promo has been used. Counted from the trips that carry its discount,
/// so a trip that is cancelled or finds no driver gives the use back by itself.
/// </summary>
public static class PromoUses
{
    public readonly record struct Uses(int Total, int Mine);

    /// <summary>Uses one rider may have; 0 means no limit.</summary>
    public static int PerRider(Coupon c) => c.FirstTripOnly ? 1 : c.PerUserLimit;

    /// <summary>The promos this rider can still use.</summary>
    /// <param name="replacesSearch">A new ride closes the rider's unanswered search, so that one does not count.</param>
    public static async Task<List<Coupon>> UsableAsync(
        IApplicationDbContext db, IReadOnlyCollection<Coupon> coupons, string riderId, bool replacesSearch, CancellationToken ct)
    {
        // The stored count is refreshed at each booking and trips only drop out later,
        // so it is never too low: a full count is needed only once it reaches the cap.
        var capped = coupons.Where(c => c.TotalCap > 0 && c.RedemptionCount >= c.TotalCap).Select(c => c.Code).ToList();
        var limited = coupons.Where(c => PerRider(c) > 0).Select(c => c.Code).ToList();
        if (capped.Count == 0 && limited.Count == 0) return [.. coupons];

        var mine = await MineAsync(db, [.. capped.Union(limited)], riderId, ct);
        var totals = await TotalsAsync(db, capped, ct);
        return coupons.Where(c =>
        {
            var own = mine.Where(m => Same(m.Code, c.Code)).ToList();
            var freed = replacesSearch ? own.Count(m => m.Searching) : 0;
            var limit = PerRider(c);
            if (limit > 0 && own.Count - freed >= limit) return false;
            return !capped.Contains(c.Code) || totals.GetValueOrDefault(c.Code) - freed < c.TotalCap;
        }).ToList();
    }

    public static async Task<Uses> CountAsync(
        IApplicationDbContext db, string code, string riderId, bool replacesSearch, CancellationToken ct)
    {
        var mine = await MineAsync(db, [code], riderId, ct);
        var total = (await TotalsAsync(db, [code], ct)).GetValueOrDefault(code);
        var freed = replacesSearch ? mine.Count(m => m.Searching) : 0;
        return new(total - freed, mine.Count - freed);
    }

    /// <summary>
    /// Takes one use for a booking, in the same save as the trip. The price was
    /// quoted a few minutes ago, so the limits are checked again here.
    /// </summary>
    public static async Task ClaimAsync(
        IApplicationDbContext db, string? code, string riderId, bool replacesSearch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        var coupon = await db.Coupons.FirstOrDefaultAsync(c => c.Code == code, ct);
        if (coupon is null) return;

        var uses = await CountAsync(db, coupon.Code, riderId, replacesSearch, ct);
        if (PerRider(coupon) is > 0 and var limit && uses.Mine >= limit)
            throw new InvalidOperationException("CONFLICT: You have already used this promo.");
        if (coupon.TotalCap > 0 && uses.Total >= coupon.TotalCap)
            throw new InvalidOperationException("CONFLICT: This promo has just run out.");

        coupon.RedemptionCount = uses.Total + 1;
        // Guards the save (see ApplicationDbContext): two bookings cannot both take the last use.
        coupon.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>Uses of each code, by everyone. Codes nobody used are left out.</summary>
    public static async Task<Dictionary<string, int>> TotalsAsync(
        IApplicationDbContext db, IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        var found = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (codes.Count == 0) return found;
        var rows = await Discounted(db, codes)
            .GroupBy(x => x.Quote.PromoCode!)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(ct);
        foreach (var row in rows) found[row.Key] = found.GetValueOrDefault(row.Key) + row.Count;
        return found;
    }

    private static async Task<List<(string Code, bool Searching)>> MineAsync(
        IApplicationDbContext db, IReadOnlyCollection<string> codes, string riderId, CancellationToken ct)
    {
        if (codes.Count == 0) return [];
        var rows = await Discounted(db, codes)
            .Where(x => x.Trip.RiderId == riderId)
            .Select(x => new
            {
                x.Quote.PromoCode, x.Trip.JobState, x.Trip.Vertical, x.Trip.ScheduledAt, x.Trip.ForSomeoneElseName,
            })
            .ToListAsync(ct);
        return rows.Select(r => (r.PromoCode!,
            r.Vertical == Vertical.Ride && r.ScheduledAt == null && r.ForSomeoneElseName == null &&
            (r.JobState == JobState.Broadcasting || r.JobState == JobState.Offered))).ToList();
    }

    private sealed class Use
    {
        public required Trip Trip { get; init; }
        public required Quote Quote { get; init; }
    }

    private static IQueryable<Use> Discounted(IApplicationDbContext db, IReadOnlyCollection<string> codes) =>
        db.Trips
            .Where(t => t.FareDiscount > 0 &&
                        t.JobState != JobState.CancelledByRider && t.JobState != JobState.CancelledByDriver &&
                        t.JobState != JobState.CancelledByAdmin && t.JobState != JobState.Expired)
            .Join(db.Quotes, t => t.QuoteId, q => q.Id, (t, q) => new Use { Trip = t, Quote = q })
            .Where(x => x.Quote.PromoCode != null && codes.Contains(x.Quote.PromoCode));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
