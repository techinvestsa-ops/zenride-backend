using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Driver.Commands;
using Izigo.Application.Features.Sharing.Commands;
using Izigo.Application.Features.Sharing.Dtos;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Izigo.Application.Features.Sharing;

/// <summary>
/// Runs every minute over the trips on the road: sends the automatic links and the
/// "arrived safely" messages, and asks "Are you OK?" when a car stops for long or
/// leaves its route. Kept out of the driver's taps, so a slow text message or a
/// mistake here can never hold up a trip.
/// </summary>
public class TripWatch(
    IApplicationDbContext db, ISmsService sms, IPushService push, IRealtimeService realtime,
    IOptions<AppSettings> app, IOptions<SafetySettings> options, ILogger<TripWatch> logger)
{
    /// <summary>SosIncident.Source for a check nobody answered.</summary>
    public const string CheckSource = "trip_check";
    private const int MaxTextAttempts = 3;
    private Dictionary<string, SafetySettings> _rules = [];
    private SafetySettings Rules(string market) => _rules.GetValueOrDefault(market, options.Value);
    private int Longest(Func<SafetySettings, int> of) => _rules.Values.Append(options.Value).Max(of);

    public async Task RunAsync(DateTime now, CancellationToken ct)
    {
        // Without the saved limits, the server's own still protect people.
        await StepAsync("limits", async () => _rules = await SafetyRules.AllAsync(db, options.Value, ct));
        var riding = await RidingAsync(ct);
        await StepAsync("automatic links", () => ShareAsync(riding, now, ct));
        await StepAsync("arrival messages", () => ArrivalsAsync(now, ct));
        await StepAsync("unanswered checks", () => EscalateAsync(now, ct));
        await StepAsync("trip checks", () => CheckAsync(riding, now, ct));
    }

    /// <summary>One part failing must not stop the others.</summary>
    private async Task StepAsync(string name, Func<Task> step)
    {
        try { await step(); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "[TripWatch] {Step} failed", name);
        }
    }

    private async Task<List<ShareSubject>> RidingAsync(CancellationToken ct)
    {
        JobState[] onTheRoad =
        [
            JobState.Accepted, JobState.EnRouteToPickup, JobState.ArrivedAtPickup,
            JobState.PickedUp, JobState.EnRouteToDropoff,
        ];
        var trips = await db.Trips.AsNoTracking()
            .Where(t => t.Vertical == Vertical.Ride && onTheRoad.Contains(t.JobState)).ToListAsync(ct);
        var seats = await db.CoRideBookings.AsNoTracking().Include(b => b.Listing)
            .Where(b => b.Status == CoRideBookingStatus.DriverArriving || b.Status == CoRideBookingStatus.InRide)
            .ToListAsync(ct);
        return [.. trips.Select(ShareSubject.From), .. seats.Select(ShareSubject.From)];
    }

    // ── Links ─────────────────────────────────────────────────────────────────

    private async Task ShareAsync(List<ShareSubject> riding, DateTime now, CancellationToken ct)
    {
        if (riding.Count == 0) return;
        var ids = riding.Select(r => r.Id).ToArray();
        var owners = riding.Select(r => r.OwnerId).Distinct().ToArray();
        var prefs = await SafetyPrefs.ForAsync(db, owners, ct);
        var shares = await db.TripShares.Where(s => ids.Contains(s.SubjectId)).ToListAsync(ct);
        var contacts = await db.EmergencyContacts.AsNoTracking()
            .Where(c => owners.Contains(c.UserId) && c.NotifyOnTripStart).ToListAsync(ct);

        foreach (var ride in riding)
        {
            var mine = shares.Where(s => s.SubjectId == ride.Id).ToList();
            // Booked for someone else: the rider's own family has nothing to follow.
            // IsAutomatic rows stay after "stop sharing", so a stopped link is not made again.
            if (ride.PassengerName is null && prefs[ride.OwnerId].SharesAt(now, Rules(ride.Market)) && !mine.Any(s => s.IsAutomatic))
                foreach (var contact in contacts.Where(c => c.UserId == ride.OwnerId &&
                             mine.All(s => s.ContactId != c.Id)))
                {
                    var share = CreateSharesHandler.NewShare(ride, "contact", contact, null);
                    share.IsAutomatic = true;
                    db.TripShares.Add(share);
                    mine.Add(share);
                }
            await db.SaveChangesAsync(ct);

            if (sms.NotSetUp) continue;
            foreach (var share in mine.Where(s => s.RevokedAt == null && s.LinkTextedAt == null &&
                         s.Kind != "link" && s.TextAttempts < MaxTextAttempts))
            {
                var (name, fr) = await CreateSharesHandler.OwnerAsync(db, ride.OwnerId, ct);
                var url = ShareLinks.Url(app.Value.ShareBaseUrl, share.Token);
                var text = share.Kind == "passenger"
                    ? await PassengerTextAsync(ride, name, fr, url, ct)
                    : ShareTexts.Link(fr, ride.Type, name, url);
                share.TextAttempts++;
                if (await ShareTexts.TrySendAsync(sms, share.Phone, text, ct)) share.LinkTextedAt = now;
                await db.SaveChangesAsync(ct);   // after each: a text must never go twice
            }
        }
    }

    private async Task<string> PassengerTextAsync(ShareSubject ride, string booker, bool fr, string url, CancellationToken ct)
    {
        var driver = await db.Users.Where(u => u.Id == ride.DriverId).Select(u => u.FirstName).FirstOrDefaultAsync(ct);
        var car = await db.Vehicles.Where(v => v.DriverId == ride.DriverId && v.IsActive)
            .Select(v => new { v.Make, v.Model, v.Plate }).FirstOrDefaultAsync(ct);
        var pin = await db.Trips.Where(t => t.Id == ride.Id).Select(t => t.StartOtp).FirstOrDefaultAsync(ct);
        return ShareTexts.Passenger(fr, booker, driver ?? "", $"{car?.Make} {car?.Model} {car?.Plate}".Trim(), pin ?? "", url);
    }

    // ── Arrived safely ────────────────────────────────────────────────────────

    private async Task ArrivalsAsync(DateTime now, CancellationToken ct)
    {
        if (sms.NotSetUp) return;
        var since = now.AddMinutes(-Longest(r => r.ShareClosesAfterMinutes));
        var trips = await db.Trips.AsNoTracking()
            .Where(t => t.JobState == JobState.Completed && t.CompletedAt > since && t.Vertical == Vertical.Ride).ToListAsync(ct);
        var seats = await db.CoRideBookings.AsNoTracking().Include(b => b.Listing)
            .Where(b => b.Status == CoRideBookingStatus.Completed && b.AlightedAt > since).ToListAsync(ct);
        List<ShareSubject> arrived = [.. trips.Select(ShareSubject.From), .. seats.Select(ShareSubject.From)];
        if (arrived.Count == 0) return;

        var ids = arrived.Select(a => a.Id).ToArray();
        var shares = await db.TripShares.Where(s => ids.Contains(s.SubjectId) && s.Kind == "contact" &&
            s.RevokedAt == null && s.ArrivalTextedAt == null).ToListAsync(ct);
        if (shares.Count == 0) return;
        var prefs = await SafetyPrefs.ForAsync(db, shares.Select(s => s.OwnerId).Distinct().ToArray(), ct);

        foreach (var share in shares.Where(s => prefs[s.OwnerId].ArrivedMessage))
        {
            var trip = arrived.First(a => a.Id == share.SubjectId);
            // Ended somewhere else: "arrived safely" would be a guess. The page says the trip ended.
            if (!await EndedNearDropoffAsync(db, trip, ct)) continue;
            var (name, fr) = await CreateSharesHandler.OwnerAsync(db, share.OwnerId, ct);
            // Marked first: a second "arrived" text is worse than a missing one.
            share.ArrivalTextedAt = now;
            await db.SaveChangesAsync(ct);
            await ShareTexts.TrySendAsync(sms, share.Phone,
                ShareTexts.Arrived(fr, ShareLinks.FirstName(trip.PassengerName ?? name), trip.DropoffLabel), ct);
        }
    }

    public static async Task<bool> EndedNearDropoffAsync(IApplicationDbContext db, ShareSubject s, CancellationToken ct)
    {
        if (s.Type == ShareSubject.PackageType) return true;   // confirmed with the recipient's code or a photo
        var end = s.EndedAt ?? DateTime.UtcNow;
        var last = await db.DriverLocationPoints.AsNoTracking()
            .Where(p => p.JobId == s.JobId && p.RecordedAt <= end.AddMinutes(1))
            .OrderByDescending(p => p.RecordedAt).Select(p => new { p.Lat, p.Lng }).FirstOrDefaultAsync(ct);
        return last is not null &&
               GeoLine.Metres((double)last.Lat, (double)last.Lng, s.DropoffLat, s.DropoffLng) <= 800;
    }

    // ── "Are you OK?" ─────────────────────────────────────────────────────────

    private async Task CheckAsync(List<ShareSubject> riding, DateTime now, CancellationToken ct)
    {
        var aboard = riding.Where(r => r.Phase == "on_board" && Rules(r.Market).TripChecksOn).ToList();
        if (aboard.Count == 0) return;

        var prefs = await SafetyPrefs.ForAsync(db, aboard.Select(r => r.OwnerId).Distinct().ToArray(), ct);
        var ids = aboard.Select(r => r.Id).ToArray();
        var longestQuiet = now.AddMinutes(-Longest(r => r.AskAgainAfterMinutes));
        var asked = await db.TripSafetyChecks.AsNoTracking()
            .Where(c => ids.Contains(c.SubjectId) && (c.Answer == null || c.AnsweredAt > longestQuiet))
            .Select(c => new { c.SubjectId, c.AnsweredAt }).ToListAsync(ct);

        var from = now.AddMinutes(-Longest(r => Math.Max(r.StoppedMinutes, r.OffRouteMinutes)) - 2);
        var jobs = aboard.Select(r => r.JobId).Distinct().ToArray();
        var trail = await db.DriverLocationPoints.AsNoTracking()
            .Where(p => p.JobId != null && jobs.Contains(p.JobId) && p.RecordedAt >= from)
            .OrderBy(p => p.RecordedAt)
            .Select(p => new TrailPoint(p.JobId!, (double)p.Lat, (double)p.Lng, p.RecordedAt)).ToListAsync(ct);

        foreach (var ride in aboard)
        {
            var rules = Rules(ride.Market);
            var quietSince = now.AddMinutes(-rules.AskAgainAfterMinutes);
            if (!prefs[ride.OwnerId].TripCheck ||
                asked.Any(c => c.SubjectId == ride.Id && (c.AnsweredAt is null || c.AnsweredAt > quietSince))) continue;
            var points = trail.Where(p => p.JobId == ride.JobId && p.At >= ride.StartedAt).ToList();
            if (UnusualReason(ride, points, now, rules) is not { } reason) continue;

            var check = new TripSafetyCheck
            {
                OwnerId = ride.OwnerId, SubjectType = ride.Type, SubjectId = ride.Id, Reason = reason,
                Lat = (decimal)points[^1].Lat, Lng = (decimal)points[^1].Lng,
                AnswerBy = now.AddMinutes(rules.AnswerWithinMinutes),
            };
            db.TripSafetyChecks.Add(check);
            await db.SaveChangesAsync(ct);

            await realtime.PublishToUserAsync(ride.OwnerId, "safety.check", await ToDtoAsync(db, check, ride, ct), ct);
            await Notices.SendAsync(db, push, ride.OwnerId, "Are you OK?",
                reason == "stopped" ? "The car has been stopped for a while. Tap to answer."
                                    : "The car has left the planned route. Tap to answer.",
                "safety.check", check.Id, ShareNotice.DeepLink(ride), NotificationGroup.Trip, ct, highPriority: true);
        }
    }

    public record TrailPoint(string JobId, double Lat, double Lng, DateTime At);

    /// <summary>stopped, off_route or null. Quiet when the signal is weak: silence is not proof of anything.</summary>
    public static string? UnusualReason(ShareSubject ride, List<TrailPoint> points, DateTime now, SafetySettings s)
    {
        if (points.Count < 2 || now - points[^1].At > TimeSpan.FromMinutes(2)) return null;
        var last = points[^1];

        var stops = TripStops.Read(ride.StopsJson);
        bool Expected(double lat, double lng) => GeoLine.Metres(last.Lat, last.Lng, lat, lng) <= 300;
        if (Expected(ride.PickupLat, ride.PickupLng) || Expected(ride.DropoffLat, ride.DropoffLng) ||
            stops.Any(p => Expected(p.Lat, p.Lng)))
            return null;

        var stopFrom = now.AddMinutes(-s.StoppedMinutes);
        if (points[0].At <= stopFrom && points.Where(p => p.At >= stopFrom.AddSeconds(-30))
                .All(p => GeoLine.Metres(p.Lat, p.Lng, last.Lat, last.Lng) <= s.StoppedRadiusM))
            return "stopped";

        var line = GeoLine.Decode(ride.Polyline);
        var offFrom = now.AddMinutes(-s.OffRouteMinutes);
        if (line.Count < 5 || points[0].At > offFrom) return null;   // a straight-line guess is not a route
        var recent = points.Where(p => p.At >= offFrom.AddSeconds(-30)).ToList();
        if (!recent.All(p => GeoLine.MetresFrom(line, p.Lat, p.Lng) > s.OffRouteM)) return null;

        // Another road that still leads there is just another road.
        var next = TripStops.Next(stops)?.Stop;
        var (toLat, toLng) = next is null ? (ride.DropoffLat, ride.DropoffLng) : (next.Lat, next.Lng);
        var before = GeoLine.Metres(recent[0].Lat, recent[0].Lng, toLat, toLng);
        var after = GeoLine.Metres(last.Lat, last.Lng, toLat, toLng);
        return after > before ? "off_route" : null;
    }

    private async Task EscalateAsync(DateTime now, CancellationToken ct)
    {
        var waiting = await db.TripSafetyChecks
            .Where(c => c.Answer == null && c.SosIncidentId == null && c.AnswerBy <= now).ToListAsync(ct);
        foreach (var check in waiting)
        {
            var ride = await ShareSubject.LoadAsync(db, check.SubjectType, check.SubjectId, ct);
            if (ride is null || ride.EndedAt != null || ride.Phase == "arrived")
            {
                check.Answer = "trip_ended";
                check.AnsweredAt = now;
                await db.SaveChangesAsync(ct);
                continue;
            }

            var car = await db.DriverProfiles.Where(d => d.UserId == ride.DriverId)
                .Select(d => new { d.LastLat, d.LastLng }).FirstOrDefaultAsync(ct);
            var incident = new SosIncident
            {
                UserId = check.OwnerId, Source = CheckSource, Type = SosType.Other, Market = ride.Market,
                TripId = ride.TripId, SubjectType = ride.Type, SubjectId = ride.Id,
                Lat = car?.LastLat ?? check.Lat, Lng = car?.LastLng ?? check.Lng,
                Notes = (check.Reason == "stopped" ? "Car stopped for a long time." : "Car left its route.") +
                        $" The rider did not answer \"Are you OK?\". Trip {ride.Code}.",
            };
            db.SosIncidents.Add(incident);
            check.SosIncidentId = incident.Id;
            await db.SaveChangesAsync(ct);

            await realtime.PublishToAdminAsync(ride.Market, "sos.raised", new
            {
                incident_id = incident.Id, type = "other", source = incident.Source,
                lat = incident.Lat, lng = incident.Lng, trip_id = incident.TripId, raised_at = incident.CreatedAt,
            }, ct);
        }
    }

    public static async Task<TripCheckDto> ToDtoAsync(
        IApplicationDbContext db, TripSafetyCheck c, ShareSubject s, CancellationToken ct)
    {
        var owner = await db.Users.Where(u => u.Id == c.OwnerId).Select(u => u.FirstName).FirstOrDefaultAsync(ct);
        return new TripCheckDto(c.Id, c.SubjectType, c.SubjectId, c.Reason,
            ShareLinks.FirstName(s.PassengerName ?? owner), s.PassengerName != null,
            c.CreatedAt, c.AnswerBy, c.SosIncidentId != null);
    }
}
