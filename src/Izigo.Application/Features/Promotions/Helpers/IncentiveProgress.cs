using System.Text.Json;
using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Promotions.Helpers;

/// <summary>How far a driver is with a bonus: "complete N trips while it runs".</summary>
public static class IncentiveProgress
{
    /// <summary>
    /// The trips a bonus asks for, or null when its condition is anything else.
    /// A condition we cannot check is never paid.
    /// </summary>
    public static int? Target(string conditionJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(conditionJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var keys = doc.RootElement.EnumerateObject().ToList();
            return keys.Count == 1 && keys[0].Name == "trips" && keys[0].Value.ValueKind == JsonValueKind.Number &&
                   keys[0].Value.TryGetInt32(out var n) && n > 0 ? n : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Rides and deliveries the driver completed while the bonus runs, plus shared rides (one each, however many seats).</summary>
    public static async Task<int> TripsAsync(IApplicationDbContext db, Incentive incentive, string driverId, CancellationToken ct)
    {
        var from = incentive.StartsAt ?? incentive.CreatedAt;
        var to = incentive.EndsAt ?? DateTime.MaxValue;
        var trips = await db.Trips.CountAsync(t =>
            t.DriverId == driverId && t.JobState == JobState.Completed && t.CompletedAt >= from && t.CompletedAt <= to, ct);
        var shared = await db.CoRideBookings
            .Where(b => b.Listing.DriverId == driverId && b.Status == CoRideBookingStatus.Completed &&
                        b.AlightedAt >= from && b.AlightedAt <= to)
            .Select(b => b.ListingId).Distinct().CountAsync(ct);
        return trips + shared;
    }

    public static bool HasBudget(Incentive i) => i.BudgetCap is not > 0 || i.BudgetUsed + i.Reward <= i.BudgetCap;
}
