using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Rides.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Sharing.Helpers;

/// <summary>
/// A ride, a seat on a shared ride or a package, seen the same way, so links,
/// messages and checks do not care which one it is.
/// </summary>
public record ShareSubject
{
    public const string TripType = "trip", CoRideType = "co_ride", PackageType = "package";

    public required string Type { get; init; }
    public required string Id { get; init; }
    public required string OwnerId { get; init; }
    public required string Code { get; init; }
    public required string Status { get; init; }
    public required string Phase { get; init; }
    public required string Market { get; init; }
    public string? DriverId { get; init; }
    /// <summary>The trip behind it, when there is one (SOS alerts and co-ride seats differ here).</summary>
    public string? TripId { get; init; }
    /// <summary>What the driver's location points are filed under.</summary>
    public required string JobId { get; init; }

    public double PickupLat { get; init; }
    public double PickupLng { get; init; }
    public required string PickupLabel { get; init; }
    public double DropoffLat { get; init; }
    public double DropoffLng { get; init; }
    public required string DropoffLabel { get; init; }
    public string StopsJson { get; init; } = "[]";
    public string? Polyline { get; init; }

    public string? PassengerName { get; init; }
    public string? PassengerPhone { get; init; }
    public string? StartPin { get; init; }

    public DateTime? AssignedAt { get; init; }
    public DateTime? AtPickupAt { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime? EndedAt { get; init; }

    public bool HasLiveCar => Phase is "coming" or "waiting" or "on_board" && DriverId != null;

    /// <summary>
    /// Links stop working shortly after the trip ends. A trip nobody ever closed
    /// stops too: it must not leave a driver visible for days.
    /// </summary>
    public bool IsOpen(DateTime now, int closesAfterMinutes) =>
        EndedAt is { } end
            ? now < end.AddMinutes(closesAfterMinutes)
            : AssignedAt is not { } assigned || now < assigned.AddHours(24);

    // ── Loading ───────────────────────────────────────────────────────────────

    public static async Task<ShareSubject?> LoadAsync(
        IApplicationDbContext db, string type, string id, CancellationToken ct)
    {
        switch (type)
        {
            case TripType:
                return await db.Trips.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct) is { } trip ? From(trip) : null;
            case CoRideType:
                return await db.CoRideBookings.AsNoTracking().Include(b => b.Listing)
                    .FirstOrDefaultAsync(b => b.Id == id, ct) is { } seat ? From(seat) : null;
            case PackageType:
                var package = await db.Packages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
                if (package is null) return null;
                var job = string.IsNullOrEmpty(package.QuoteId) ? null : await db.Trips.AsNoTracking()
                    .Where(t => t.QuoteId == package.QuoteId)
                    .OrderByDescending(t => t.CreatedAt).FirstOrDefaultAsync(ct);
                return From(package, job);
            default:
                return null;
        }
    }

    /// <summary>The trip, seat or package behind any id the apps or the dashboard have for it.</summary>
    public static async Task<ShareSubject?> FindAsync(IApplicationDbContext db, string id, CancellationToken ct)
    {
        var trip = await db.Trips.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (trip is { Vertical: not Vertical.Package }) return From(trip);

        var packageId = trip is null ? id : await db.Packages
            .Where(p => p.QuoteId == trip.QuoteId).Select(p => p.Id).FirstOrDefaultAsync(ct) ?? id;
        return await LoadAsync(db, CoRideType, id, ct) ?? await LoadAsync(db, PackageType, packageId, ct);
    }

    /// <summary>The rider's own trip, seat or package.</summary>
    public static async Task<ShareSubject> OwnedAsync(
        IApplicationDbContext db, string ownerId, string id, CancellationToken ct) =>
        await FindAsync(db, id, ct) is { } found && found.OwnerId == ownerId
            ? found
            : throw new KeyNotFoundException("Trip not found.");

    public static ShareSubject From(Trip t)
    {
        var phase = t.JobState switch
        {
            JobState.Accepted or JobState.EnRouteToPickup => "coming",
            JobState.ArrivedAtPickup => "waiting",
            JobState.PickedUp or JobState.EnRouteToDropoff => "on_board",
            JobState.ArrivedAtDropoff or JobState.Completed or JobState.Disputed or JobState.Returned => "arrived",
            JobState.CancelledByRider or JobState.CancelledByDriver or JobState.CancelledByAdmin or JobState.Expired => "cancelled",
            _ => "looking",
        };
        return new ShareSubject
        {
            Type = TripType, Id = t.Id, OwnerId = t.RiderId, Code = t.Code, Market = t.Market,
            Status = RideProjector.ToRiderStatus(t.JobState), Phase = phase,
            DriverId = t.DriverId, TripId = t.Id, JobId = t.Id,
            PickupLat = (double)t.PickupLat, PickupLng = (double)t.PickupLng, PickupLabel = t.PickupLabel,
            DropoffLat = (double)t.DropoffLat, DropoffLng = (double)t.DropoffLng, DropoffLabel = t.DropoffLabel,
            StopsJson = t.StopsJson, Polyline = t.EncodedPolyline,
            PassengerName = t.ForSomeoneElseName, PassengerPhone = t.ForSomeoneElsePhone,
            StartPin = t.JobState == JobState.ArrivedAtPickup ? t.StartOtp : null,
            AssignedAt = t.AssignedAt, AtPickupAt = t.ArrivedAt, StartedAt = t.StartedAt,
            EndedAt = RideProjector.IsTerminal(t.JobState) && t.JobState != JobState.RejectedByDriver
                ? t.CompletedAt ?? t.CancelledAt ?? t.UpdatedAt : null,
        };
    }

    public static ShareSubject From(CoRideBooking b) => new()
    {
        Type = CoRideType, Id = b.Id, OwnerId = b.RiderId, Code = b.Id[^6..].ToUpperInvariant(), Market = "ci",
        Status = b.Status.ToString().ToLowerInvariant(),
        Phase = b.Status switch
        {
            CoRideBookingStatus.DriverArriving => "coming",
            CoRideBookingStatus.InRide => "on_board",
            CoRideBookingStatus.Completed => "arrived",
            CoRideBookingStatus.Cancelled => "cancelled",
            _ => "looking",
        },
        DriverId = b.Listing.DriverId, JobId = b.ListingId,
        PickupLat = (double)b.Listing.FromLat, PickupLng = (double)b.Listing.FromLng, PickupLabel = b.Listing.FromLabel,
        DropoffLat = (double)b.Listing.ToLat, DropoffLng = (double)b.Listing.ToLng, DropoffLabel = b.Listing.ToLabel,
        AssignedAt = b.Status == CoRideBookingStatus.Upcoming ? null : SetOffAt(b),
        StartedAt = b.BoardedAt,
        EndedAt = b.Status switch
        {
            CoRideBookingStatus.Completed => b.AlightedAt ?? b.UpdatedAt,
            CoRideBookingStatus.Cancelled => b.UpdatedAt,
            _ => null,
        },
    };

    // Drivers may leave early: the published time would hide the car, and an SOS, until then.
    private static DateTime SetOffAt(CoRideBooking b)
    {
        var setOff = b.Listing.StartedAt ?? b.Listing.DepartureAt;
        return b.BoardedAt < setOff ? b.BoardedAt.Value : setOff;
    }

    private static ShareSubject From(Package p, Trip? job) => new()
    {
        Type = PackageType, Id = p.Id, OwnerId = p.SenderId, Code = p.TrackingId, Market = p.Market,
        Status = p.Status.ToString().ToLowerInvariant(),
        Phase = p.Status switch
        {
            PackageStatus.Matched => job?.JobState == JobState.ArrivedAtPickup ? "waiting" : "coming",
            PackageStatus.PickedUp or PackageStatus.InTransit => "on_board",
            PackageStatus.Delivered => "arrived",
            PackageStatus.Cancelled or PackageStatus.Returned => "cancelled",
            _ => "looking",
        },
        DriverId = p.CourierId, TripId = job?.Id, JobId = job?.Id ?? p.Id,
        PickupLat = (double)p.PickupLat, PickupLng = (double)p.PickupLng, PickupLabel = p.PickupLabel,
        DropoffLat = (double)p.DropoffLat, DropoffLng = (double)p.DropoffLng, DropoffLabel = p.DropoffLabel,
        Polyline = job?.EncodedPolyline,
        AssignedAt = job?.AssignedAt, AtPickupAt = job?.ArrivedAt, StartedAt = p.PickedUpAt,
        EndedAt = p.Status switch
        {
            PackageStatus.Delivered => p.DeliveredAt ?? p.UpdatedAt,
            PackageStatus.Cancelled or PackageStatus.Returned => p.CancelledAt ?? p.UpdatedAt,
            _ => null,
        },
    };
}
