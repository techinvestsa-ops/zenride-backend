using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Driver.Commands;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Features.Rides.Helpers;
using Izigo.Application.Features.Safety.Commands;
using Izigo.Application.Features.Sharing.Dtos;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Izigo.Application.Features.Sharing.Queries;

internal static class OpenShare
{
    /// <summary>The same answer for unknown, closed and finished links: a guess learns nothing.</summary>
    public static async Task<(TripShare Share, ShareSubject Subject, SosIncident? Sos, SafetySettings Rules)> RequireAsync(
        IApplicationDbContext db, string token, SafetySettings defaults, CancellationToken ct)
    {
        var share = string.IsNullOrWhiteSpace(token) || token.Length > 64 ? null
            : await db.TripShares.FirstOrDefaultAsync(s => s.Token == token && s.RevokedAt == null, ct);
        var subject = share is null ? null : await ShareSubject.LoadAsync(db, share.SubjectType, share.SubjectId, ct);
        if (share is not null && subject is not null)
        {
            var rules = await SafetyRules.ForAsync(db, defaults, subject.Market, ct);
            var sos = await ActiveSosAsync(db, subject, ct);
            // While an SOS is running the page stays up, even if the trip was ended early.
            if (subject.IsOpen(DateTime.UtcNow, rules.ShareClosesAfterMinutes) ||
                sos is not null && subject.AssignedAt > DateTime.UtcNow.AddHours(-24))
                return (share, subject, sos, rules);
        }
        throw new KeyNotFoundException("This link has ended.");
    }

    /// <summary>An SOS someone raised. Our own unanswered checks are for the team, not a red page for the family.</summary>
    public static Task<SosIncident?> ActiveSosAsync(IApplicationDbContext db, ShareSubject s, CancellationToken ct) =>
        s.DriverId is null ? Task.FromResult<SosIncident?>(null) : db.SosIncidents.AsNoTracking()
            .Where(i => i.Status != SosStatus.Resolved && i.Source != TripWatch.CheckSource &&
                ((s.TripId != null && i.TripId == s.TripId) ||
                 (s.AssignedAt != null && i.TripId == null && i.UserId == s.OwnerId && i.CreatedAt >= s.AssignedAt)))
            .OrderByDescending(i => i.CreatedAt).FirstOrDefaultAsync(ct);
}

// ── GET /trips/shared/{token} — public ────────────────────────────────────────

public record GetSharedTripQuery(string Token) : IRequest<SharedTripDto>;

public class GetSharedTripHandler(IApplicationDbContext db, IRealtimeService realtime, IOptions<SafetySettings> options)
    : IRequestHandler<GetSharedTripQuery, SharedTripDto>
{
    public async Task<SharedTripDto> Handle(GetSharedTripQuery req, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var (share, s, sos, rules) = await OpenShare.RequireAsync(db, req.Token, options.Value, ct);

        var firstView = share.FirstViewedAt is null;
        if (firstView || share.LastViewedAt < now.AddSeconds(-30))
        {
            share.FirstViewedAt ??= now;
            share.LastViewedAt = now;
            await db.SaveChangesAsync(ct);
        }
        if (firstView)
            await realtime.PublishToUserAsync(share.OwnerId, "share.viewed",
                new { share_id = share.Id, subject_id = share.SubjectId, name = share.Name }, ct);

        var owner = await db.Users.Where(u => u.Id == s.OwnerId).Select(u => u.FirstName).FirstOrDefaultAsync(ct);
        var driver = s.DriverId is null || s.Phase == "looking" ? null : await db.DriverProfiles.AsNoTracking()
            .Include(d => d.User).Include(d => d.Vehicles.Where(v => v.IsActive))
            .FirstOrDefaultAsync(d => d.UserId == s.DriverId, ct);
        var vehicle = driver?.Vehicles.FirstOrDefault();

        // The driver is only visible while carrying this trip, or while an SOS runs.
        var showCar = driver?.LastLat != null && driver.LastLng != null && driver.LastLocationAt != null &&
                      (s.HasLiveCar || sos != null) &&
                      (s.AssignedAt is null || driver.LastLocationAt >= s.AssignedAt.Value.AddMinutes(-5));
        var position = !showCar ? null : new SharedPositionDto(
            (double)driver!.LastLat!, (double)driver.LastLng!, (double?)driver.LastHeading,
            driver.LastLocationAt!.Value, Math.Max(0, (int)(now - driver.LastLocationAt.Value).TotalSeconds));

        var stops = TripStops.Read(s.StopsJson);
        var (pickupEta, arrivalEta) = Etas(s, stops, position);

        return new SharedTripDto(
            Code: s.Code, Status: s.Status, PickupLabel: s.PickupLabel, DropoffLabel: s.DropoffLabel,
            DriverFirstName: driver?.User.FirstName, VehiclePlate: vehicle?.Plate,
            EncodedPolyline: s.Polyline ?? share.RoutePolyline,
            EstimatedArrival: arrivalEta is { } m ? now.AddMinutes(m) : null,
            Kind: s.Type, Phase: s.Phase == "arrived" && s.EndedAt != null && !await EndedNearAsync(s, ct) ? "ended" : s.Phase,
            TravellerName: ShareLinks.FirstName(s.PassengerName ?? owner),
            SharedBy: ShareLinks.FirstName(owner),
            Viewer: new SharedViewerDto(share.Kind, ShareLinks.FirstName(share.Name), share.LastReply, share.LastReplyAt),
            Pickup: new SharedPointDto(s.PickupLabel, s.PickupLat, s.PickupLng),
            Dropoff: new SharedPointDto(s.DropoffLabel, s.DropoffLat, s.DropoffLng),
            Stops: stops.Select(p => new SharedStopDto(p.Label, p.Lat, p.Lng, p.ArrivedAt is not null)).ToArray(),
            Driver: driver is null ? null : new SharedDriverDto(driver.User.FirstName, driver.User.PhotoUrl, (double)driver.User.Rating),
            Vehicle: vehicle is null ? null : new SharedVehicleDto(
                $"{vehicle.Make} {vehicle.Model}".Trim(), vehicle.Color, vehicle.Plate, await RideTypeAsync(s, ct)),
            Position: position, PickupEtaMin: pickupEta, ArrivalEtaMin: arrivalEta,
            Times: new SharedTimesDto(s.AssignedAt, s.AtPickupAt, s.StartedAt, s.EndedAt),
            Sos: sos is null ? null : new SharedSosDto((double)sos.Lat, (double)sos.Lng, sos.CreatedAt),
            EmergencyNumber: await SosNumber.ForAsync(db, s.Market, ct),
            StartPin: share.Kind == "passenger" ? s.StartPin : null,
            ServerTime: now,
            ClosesAt: s.EndedAt?.AddMinutes(rules.ShareClosesAfterMinutes));
    }

    private static (int? Pickup, int? Arrival) Etas(ShareSubject s, List<TripStop> stops, SharedPositionDto? car)
    {
        // An old position gives a wrong time, which worries people more than none.
        if (car is null || car.AgeSeconds > 300 || s.EndedAt != null) return (null, null);

        double metres = 0;
        int? pickup = null;
        var (lat, lng) = (car.Lat, car.Lng);
        if (s.Phase != "on_board")
        {
            metres = LiveEta.RoadDistanceM(lat, lng, s.PickupLat, s.PickupLng);
            pickup = s.Phase == "waiting" ? 0 : LiveEta.Minutes((int)metres, null);
            (lat, lng) = (s.PickupLat, s.PickupLng);
        }
        foreach (var stop in stops.Where(p => p.ArrivedAt is null))
        {
            metres += LiveEta.RoadDistanceM(lat, lng, stop.Lat, stop.Lng);
            (lat, lng) = (stop.Lat, stop.Lng);
        }
        metres += LiveEta.RoadDistanceM(lat, lng, s.DropoffLat, s.DropoffLng);
        return (pickup, LiveEta.Minutes((int)metres, null));
    }

    private Task<bool> EndedNearAsync(ShareSubject s, CancellationToken ct) => TripWatch.EndedNearDropoffAsync(db, s, ct);

    private async Task<string> RideTypeAsync(ShareSubject s, CancellationToken ct) =>
        s.TripId != null && await db.Trips.AnyAsync(t => t.Id == s.TripId && t.ServiceClass == ServiceClass.ZenBike, ct)
            ? "bike" : "car";
}

// ── GET /trips/{id}/shares ────────────────────────────────────────────────────

public record GetTripSharesQuery(string OwnerId, string SubjectId) : IRequest<List<TripShareDto>>;

public class GetTripSharesHandler(IApplicationDbContext db, IOptions<AppSettings> app)
    : IRequestHandler<GetTripSharesQuery, List<TripShareDto>>
{
    public async Task<List<TripShareDto>> Handle(GetTripSharesQuery req, CancellationToken ct)
    {
        var subject = await ShareSubject.OwnedAsync(db, req.OwnerId, req.SubjectId, ct);
        var shares = await db.TripShares.AsNoTracking()
            .Where(s => s.SubjectId == subject.Id && s.OwnerId == req.OwnerId && s.RevokedAt == null)
            .OrderBy(s => s.CreatedAt).ToListAsync(ct);
        return shares.Select(s => ShareLinks.ToDto(s, app.Value.ShareBaseUrl)).ToList();
    }
}

// ── GET /safety/settings ──────────────────────────────────────────────────────

public record GetSafetySettingsQuery(string UserId, string Market = "ci") : IRequest<SafetySettingsDto>;

public class GetSafetySettingsHandler(IApplicationDbContext db, ISmsService sms, IOptions<SafetySettings> safety)
    : IRequestHandler<GetSafetySettingsQuery, SafetySettingsDto>
{
    public async Task<SafetySettingsDto> Handle(GetSafetySettingsQuery req, CancellationToken ct)
    {
        var p = await SafetyPrefs.ForAsync(db, req.UserId, ct);
        var rules = await SafetyRules.ForAsync(db, safety.Value, req.Market, ct);
        return new SafetySettingsDto(p.AutoShare, p.ArrivedMessage, p.TripCheck, !sms.NotSetUp,
            rules.NightStartsAtHour, rules.NightEndsAtHour, rules.TripChecksOn);
    }
}

// ── GET /safety/checks/open ───────────────────────────────────────────────────

/// <summary>For an app that was closed when "Are you OK?" was asked.</summary>
public record GetOpenTripCheckQuery(string UserId) : IRequest<TripCheckDto?>;

public class GetOpenTripCheckHandler(IApplicationDbContext db) : IRequestHandler<GetOpenTripCheckQuery, TripCheckDto?>
{
    public async Task<TripCheckDto?> Handle(GetOpenTripCheckQuery req, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddHours(-2);
        var check = await db.TripSafetyChecks.AsNoTracking()
            .Where(c => c.OwnerId == req.UserId && c.Answer == null && c.CreatedAt > since)
            .OrderByDescending(c => c.CreatedAt).FirstOrDefaultAsync(ct);
        if (check is null) return null;
        var subject = await ShareSubject.LoadAsync(db, check.SubjectType, check.SubjectId, ct);
        if (subject is null || subject.EndedAt != null) return null;
        return await TripWatch.ToDtoAsync(db, check, subject, ct);
    }
}
