using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Features.Admin.Realtime;
using Izigo.Application.Features.Driver.Dtos;
using Izigo.Application.Features.Realtime.Dtos;
using Izigo.Application.Features.Realtime.Dtos;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Driver.Commands;

// ── POST /driver/status — go online / offline ─────────────────────────────────

public record SetDriverStatusCommand(string DriverId, SetStatusRequest Request)
    : IRequest<DriverStatusDto>;

public class SetDriverStatusHandler(IApplicationDbContext db, IRealtimeService realtime)
    : IRequestHandler<SetDriverStatusCommand, DriverStatusDto>
{
    public async Task<DriverStatusDto> Handle(SetDriverStatusCommand cmd, CancellationToken ct)
    {
        var dp = await db.DriverProfiles
            .Include(d => d.DriverWallet)
            .FirstOrDefaultAsync(d => d.UserId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Driver profile not found.");
        var driverWallet = await DriverWallets.ForAsync(db, dp, ct);

        var cashCap = await MarketMoney.CashCapAsync(db, ct);

        if (cmd.Request.Online)
        {
            if (dp.KycStatus != KycStatus.Approved)
                throw new InvalidOperationException("FORBIDDEN: KYC must be approved before going online.");

            if (!dp.OnboardingComplete)
                throw new InvalidOperationException("FORBIDDEN: Onboarding is not complete.");

            var cashOwed = driverWallet.PendingCashSettlement;
            if (cashOwed >= cashCap)
                throw new InvalidOperationException(
                    $"FORBIDDEN: Cash settlement balance ({cashOwed:N0} {driverWallet.Currency}) has reached the {cashCap:N0} limit. Please settle before going online.");
        }

        dp.IsOnline = cmd.Request.Online;

        if (dp.IsOnline && dp.VerticalsAllowed.Count == 0)
        {
            dp.VerticalsAllowed = [Vertical.Ride, Vertical.CoRide, Vertical.Package];
            await SyncVerticalPreferencesAsync(db, cmd.DriverId, dp.VerticalsAllowed, ct);
        }

        if (cmd.Request.Vertical != null)
        {
            var vertical = ParseDriverVertical(cmd.Request.Vertical);
            if (vertical != null)
            {
                if (dp.VerticalsAllowed.Contains(vertical.Value))
                {
                    if (dp.VerticalsAllowed.Count > 1)
                        dp.VerticalsAllowed.Remove(vertical.Value);
                }
                else
                {
                    dp.VerticalsAllowed.Add(vertical.Value);
                }

                await SyncVerticalPreferencesAsync(db, cmd.DriverId, dp.VerticalsAllowed, ct);
            }
        }

        await db.SaveChangesAsync(ct);

        var market = await db.Trips.AsNoTracking()
            .Where(t => t.DriverId == cmd.DriverId)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => t.Market)
            .FirstOrDefaultAsync(ct);
        await AdminRealtimeNotify.DriverPresenceChangedAsync(realtime, market, cmd.DriverId, dp.IsOnline, ct);
        await AdminRealtimeNotify.ConsoleInvalidateAsync(realtime, market, "ops", ct);

        var cashSettlement = driverWallet.PendingCashSettlement;
        return new DriverStatusDto(
            IsOnline: dp.IsOnline,
            KycStatus: dp.KycStatus.ToString().ToLower(),
            OnboardingComplete: dp.OnboardingComplete,
            VerticalsAllowed: dp.VerticalsAllowed.Select(v => v.ToString().ToLower()).ToArray(),
            PendingCashSettlement: cashSettlement,
            CashCapBlocked: cashSettlement >= cashCap);
    }

    private static Vertical? ParseDriverVertical(string raw) => raw.ToLowerInvariant() switch
    {
        "ride"                    => Vertical.Ride,
        "coride" or "co_ride"     => Vertical.CoRide,
        "package" or "delivery"   => Vertical.Package,
        _                         => Enum.TryParse<Vertical>(raw.Replace("_", ""), true, out var vert)
                                      ? vert : null,
    };

    private static async Task SyncVerticalPreferencesAsync(
        IApplicationDbContext db,
        string driverId,
        List<Vertical> verticals,
        CancellationToken ct)
    {
        var value = string.Join(",", verticals.Select(v => v switch
        {
            Vertical.Ride    => "ride",
            Vertical.CoRide  => "co_ride",
            Vertical.Package => "package",
            _                => v.ToString().ToLower(),
        }));

        var pref = await db.UserPreferences
            .FirstOrDefaultAsync(p => p.UserId == driverId && p.Key == "driver:verticals", ct);

        if (pref != null)
            pref.Value = value;
        else
            db.UserPreferences.Add(new UserPreference
            {
                UserId = driverId,
                Key    = "driver:verticals",
                Value  = value,
            });
    }
}

// ── POST /driver/location — GPS heartbeat ─────────────────────────────────────

public record UpdateLocationCommand(string DriverId, UpdateLocationRequest Request) : IRequest;

public class UpdateLocationHandler(IApplicationDbContext db, IRealtimeService realtime)
    : IRequestHandler<UpdateLocationCommand>
{
    public async Task Handle(UpdateLocationCommand cmd, CancellationToken ct)
    {
        var req = cmd.Request;

        var dp = await db.DriverProfiles
            .FirstOrDefaultAsync(d => d.UserId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Driver profile not found.");

        dp.LastLat        = (decimal)req.Lat;
        dp.LastLng        = (decimal)req.Lng;
        dp.LastHeading    = req.Heading.HasValue ? (decimal)req.Heading.Value : dp.LastHeading;
        dp.LastLocationAt = DateTime.UtcNow;

        // Arrived at the destination: the filter has done its job.
        if (dp.DestinationLat is { } destLat && dp.DestinationLng is { } destLng &&
            DriverDestination.Metres(req.Lat, req.Lng, (double)destLat, (double)destLng) <= DriverDestination.ArrivedM)
            DriverDestinationMapper.Clear(dp);

        // Write location history point
        db.DriverLocationPoints.Add(new DriverLocationPoint
        {
            DriverId   = cmd.DriverId,
            Lat        = (decimal)req.Lat,
            Lng        = (decimal)req.Lng,
            Heading    = req.Heading.HasValue ? (decimal)req.Heading.Value : null,
            Speed      = req.Speed.HasValue ? (decimal)req.Speed.Value : null,
            Accuracy   = req.Accuracy.HasValue ? (decimal)req.Accuracy.Value : null,
            RecordedAt = DateTime.UtcNow,
            JobId      = req.JobId,
        });

        await db.SaveChangesAsync(ct);

        // driver.location → presence-trip.{trip_id}  (spec: throttle ~3–5 s on-trip)
        // The active job_id is passed in the batch so we know which trip room to notify.
        if (string.IsNullOrEmpty(req.JobId)) return;

        var trip = await db.Trips
            .Where(t => t.Id == req.JobId && t.DriverId == cmd.DriverId)
            .Select(t => new { t.Market, t.JobState, t.PickupLat, t.PickupLng, t.DropoffLat, t.DropoffLng, t.StopsJson })
            .FirstOrDefaultAsync(ct);

        int? etaMin = null, distanceM = null;
        string? leg = null;
        if (trip != null)
        {
            var toDropoff = trip.JobState is JobState.PickedUp or JobState.EnRouteToDropoff or JobState.ArrivedAtDropoff;
            leg = toDropoff ? "dropoff" : "pickup";
            var (lat, lng) = toDropoff
                ? ((double)trip.DropoffLat, (double)trip.DropoffLng)
                : ((double)trip.PickupLat, (double)trip.PickupLng);
            // On board with a stop still ahead: the next leg ends at that stop.
            if (toDropoff && TripStops.Next(TripStops.Read(trip.StopsJson)) is { } next)
            {
                (lat, lng) = (next.Stop.Lat, next.Stop.Lng);
                leg = "stop";
            }
            distanceM = (int)LiveEta.RoadDistanceM(req.Lat, req.Lng, lat, lng);
            etaMin = LiveEta.Minutes(distanceM.Value, req.Speed);
        }

        // A co-ride has no trip room: each passenger still travelling gets the car privately.
        if (trip is null && await PublishToSeatsAsync(cmd.DriverId, req, ct)) return;

        var loc = new DriverLocationEvent(req.JobId, req.Lat, req.Lng, req.Heading, etaMin, distanceM, leg);
        await realtime.PublishToTripAsync(req.JobId, "driver.location", loc, ct);

        if (trip != null)
            await AdminRealtimeNotify.DriverLocationAsync(realtime, trip.Market, cmd.DriverId, loc, ct);
    }

    /// <summary>Returns false when the job id is not one of this driver's co-rides.</summary>
    private async Task<bool> PublishToSeatsAsync(string driverId, UpdateLocationRequest req, CancellationToken ct)
    {
        var ride = await db.CoRideListings
            .Where(l => l.Id == req.JobId && l.DriverId == driverId)
            .Select(l => new { l.FromLat, l.FromLng, l.ToLat, l.ToLng })
            .FirstOrDefaultAsync(ct);
        if (ride is null) return false;

        var seats = await db.CoRideBookings
            .Where(b => b.ListingId == req.JobId &&
                (b.Status == CoRideBookingStatus.DriverArriving || b.Status == CoRideBookingStatus.InRide))
            .Select(b => new { b.Id, b.RiderId, b.Status })
            .ToListAsync(ct);
        foreach (var seat in seats)
        {
            var aboard = seat.Status == CoRideBookingStatus.InRide;
            var metres = (int)LiveEta.RoadDistanceM(req.Lat, req.Lng,
                (double)(aboard ? ride.ToLat : ride.FromLat), (double)(aboard ? ride.ToLng : ride.FromLng));
            await realtime.PublishToUserAsync(seat.RiderId, "driver.location",
                new DriverLocationEvent(seat.Id, req.Lat, req.Lng, req.Heading,
                    LiveEta.Minutes(metres, req.Speed), metres, aboard ? "dropoff" : "pickup"), ct);
        }
        return true;
    }
}

/// Cheap per-heartbeat ETA so riders see live times without a Maps call every few seconds.
internal static class LiveEta
{
    // Straight-line distance understates city driving; 1.3 is a common urban detour factor.
    private const double RoadFactor = 1.3;
    private const double CitySpeedMs = 8.3;   // ≈ 30 km/h
    private const double MinSpeedMs  = 3.0;

    public static double RoadDistanceM(double lat1, double lng1, double lat2, double lng2)
    {
        const double r = 6_371_000;
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLng = (lng2 - lng1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) *
                Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * r * Math.Asin(Math.Sqrt(a)) * RoadFactor;
    }

    public static int Minutes(int distanceM, double? speedMs)
    {
        // Blend live speed with the city average so a red light doesn't spike the ETA.
        var speed = speedMs is > MinSpeedMs ? (speedMs.Value + CitySpeedMs) / 2 : CitySpeedMs;
        return Math.Max(1, (int)Math.Ceiling(distanceM / speed / 60));
    }
}
