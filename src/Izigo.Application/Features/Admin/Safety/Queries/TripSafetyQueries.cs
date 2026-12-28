using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Admin.Drivers.Queries;
using Izigo.Application.Features.Admin.Ops.Queries;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Izigo.Application.Features.Admin.Safety.Queries;

// ── DTOs ─────────────────────────────────────────────────────────────────────

/// <summary>
/// One person or link following a trip. The link and its code are left out on purpose:
/// whoever has them can follow the rider.
/// </summary>
/// <param name="Status">open | stopped_by_rider | stopped_by_team | closed</param>
public record TripFollowerDto(
    string Id, string Kind, string? FirstName, string? PhoneMasked, bool IsAutomatic, bool Texted,
    DateTime SharedAt, DateTime? FirstOpenedAt, DateTime? LastOpenedAt,
    string? LastReply, DateTime? LastReplyAt, string Status, DateTime? StoppedAt, string? StoppedBy);

/// <param name="Answer">ok | help | trip_ended | none (nobody answered) | waiting</param>
public record TripCheckRowDto(
    string Id, string Reason, decimal Lat, decimal Lng, DateTime AskedAt,
    string Answer, DateTime? AnsweredAt, string? IncidentId)
{
    public static TripCheckRowDto From(TripSafetyCheck c) => new(
        c.Id, c.Reason, c.Lat, c.Lng, c.CreatedAt,
        c.Answer ?? (c.SosIncidentId is null ? "waiting" : "none"), c.AnsweredAt, c.SosIncidentId);
}

public record TripSafetyDto(
    string SubjectType, string SubjectId, string Code, int CanFollow, int Opened, bool NoLongerKept,
    IReadOnlyList<TripFollowerDto> Followers, IReadOnlyList<TripCheckRowDto> Checks);

public record SharingNumbersDto(
    int Days, int TripsShared, int Links, int LinksOpened, int BookedForOthers,
    int ChecksAsked, int CheckStopped, int CheckOffRoute,
    int AnsweredOk, int AskedForHelp, int SentToTeam, int TripEnded);

// ── GET /admin/trips/{id}/shares ──────────────────────────────────────────────

public record GetTripSafetyQuery(string Id) : IRequest<TripSafetyDto?>;

public class GetTripSafetyHandler(IApplicationDbContext db, IOptions<SafetySettings> safety)
    : IRequestHandler<GetTripSafetyQuery, TripSafetyDto?>
{
    /// <summary>LocationPointCleanupJob deletes links after this long.</summary>
    private const int KeptDays = 30;

    public async Task<TripSafetyDto?> Handle(GetTripSafetyQuery req, CancellationToken ct)
    {
        var subject = await ShareSubject.FindAsync(db, req.Id, ct);
        if (subject is null) return null;

        var now = DateTime.UtcNow;
        var shares = await db.TripShares.AsNoTracking()
            .Where(s => s.SubjectId == subject.Id).OrderBy(s => s.CreatedAt).ToListAsync(ct);
        var checks = await db.TripSafetyChecks.AsNoTracking()
            .Where(c => c.SubjectId == subject.Id).OrderByDescending(c => c.CreatedAt).ToListAsync(ct);
        var staff = await SosText.StaffNamesAsync(db, shares.Select(s => s.RevokedByStaffId), ct);

        // An SOS keeps the family's page up after the trip, so those links still count as open.
        var rules = await SafetyRules.ForAsync(db, safety.Value, subject.Market, ct);
        var open = subject.IsOpen(now, rules.ShareClosesAfterMinutes) ||
                   await OpenSharesAsync(subject, ct);

        var followers = shares.Select(s =>
        {
            var name = ShareLinks.FirstName(s.Name);
            return new TripFollowerDto(
                s.Id, s.Kind, name == "" ? null : name,
                string.IsNullOrWhiteSpace(s.Phone) ? null : GetLiveOpsHandler.MaskPhone(s.Phone),
                s.IsAutomatic, s.LinkTextedAt != null, s.CreatedAt, s.FirstViewedAt, s.LastViewedAt,
                s.LastReply, s.LastReplyAt,
                s.RevokedAt is null ? open ? "open" : "closed"
                    : s.RevokedByStaffId is null ? "stopped_by_rider" : "stopped_by_team",
                s.RevokedAt, staff.GetValueOrDefault(s.RevokedByStaffId ?? ""));
        }).ToList();

        var last = subject.EndedAt ?? subject.AssignedAt;
        return new TripSafetyDto(
            subject.Type, subject.Id, subject.Code,
            followers.Count(f => f.Status == "open"), shares.Count(s => s.FirstViewedAt != null),
            shares.Count == 0 && last < now.AddDays(-KeptDays),
            followers, checks.Select(TripCheckRowDto.From).ToList());
    }

    private async Task<bool> OpenSharesAsync(ShareSubject s, CancellationToken ct) =>
        await Sharing.Queries.OpenShare.ActiveSosAsync(db, s, ct) is not null &&
        s.AssignedAt > DateTime.UtcNow.AddHours(-24);
}

// ── GET /admin/safety/sharing ─────────────────────────────────────────────────

public record GetSharingNumbersQuery(string Market, int Days) : IRequest<SharingNumbersDto>;

public class GetSharingNumbersHandler(IApplicationDbContext db)
    : IRequestHandler<GetSharingNumbersQuery, SharingNumbersDto>
{
    public async Task<SharingNumbersDto> Handle(GetSharingNumbersQuery req, CancellationToken ct)
    {
        // Links are deleted after 30 days, so a longer period would show too few.
        var days = Math.Clamp(req.Days, 1, 30);
        var since = DateTime.UtcNow.AddDays(-days);
        var market = req.Market;
        var sharedRides = market == "ci";   // shared rides only run in Guinea

        var shares = await db.TripShares.AsNoTracking()
            .Where(s => s.CreatedAt >= since && s.Kind != "passenger" &&
                (s.SubjectType == ShareSubject.TripType && db.Trips.Any(t => t.Id == s.SubjectId && t.Market == market) ||
                 s.SubjectType == ShareSubject.PackageType && db.Packages.Any(p => p.Id == s.SubjectId && p.Market == market) ||
                 s.SubjectType == ShareSubject.CoRideType && sharedRides))
            .GroupBy(s => s.SubjectId)
            .Select(g => new { g.Key, Links = g.Count(), Opened = g.Count(s => s.FirstViewedAt != null) })
            .ToListAsync(ct);

        var others = await db.Trips.CountAsync(t =>
            t.Market == market && t.CreatedAt >= since && t.ForSomeoneElseName != null, ct);

        var checks = await db.TripSafetyChecks.AsNoTracking()
            .Where(c => c.CreatedAt >= since &&
                (c.SubjectType == ShareSubject.TripType && db.Trips.Any(t => t.Id == c.SubjectId && t.Market == market) ||
                 c.SubjectType == ShareSubject.CoRideType && sharedRides))
            .Select(c => new { c.Reason, c.Answer, ToTeam = c.SosIncidentId != null }).ToListAsync(ct);

        return new SharingNumbersDto(
            days, shares.Count, shares.Sum(s => s.Links), shares.Sum(s => s.Opened), others,
            checks.Count, checks.Count(c => c.Reason == "stopped"), checks.Count(c => c.Reason == "off_route"),
            checks.Count(c => c.Answer == "ok"), checks.Count(c => c.Answer == "help"),
            checks.Count(c => c.ToTeam), checks.Count(c => c.Answer == "trip_ended"));
    }
}

public static class TripCheckNumbers
{
    private const int DriverDays = 90;

    /// <summary>A driver who often leaves the route is worth a look.</summary>
    /// <param name="ids">Both ids of the driver: trips and shared rides can hold either.</param>
    public static async Task<DriverChecksDto> ForDriverAsync(IApplicationDbContext db, string[] ids, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-DriverDays);
        var rows = await db.TripSafetyChecks.AsNoTracking()
            .Where(c => c.CreatedAt >= since &&
                (c.SubjectType == ShareSubject.TripType && db.Trips.Any(t => t.Id == c.SubjectId && ids.Contains(t.DriverId!)) ||
                 c.SubjectType == ShareSubject.CoRideType &&
                    db.CoRideBookings.Any(b => b.Id == c.SubjectId && ids.Contains(b.Listing.DriverId))))
            .Select(c => new { c.Reason, ToTeam = c.SosIncidentId != null }).ToListAsync(ct);
        return new DriverChecksDto(DriverDays, rows.Count, rows.Count(r => r.Reason == "stopped"),
            rows.Count(r => r.Reason == "off_route"), rows.Count(r => r.ToTeam));
    }
}
