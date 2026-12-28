using Izigo.Application.Common.Helpers;
using System.Text.RegularExpressions;
using Izigo.Application.Features.Admin.Zones;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Models;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Izigo.Application.Features.Admin.Safety.Queries;

// ── DTOs ─────────────────────────────────────────────────────────────────────

public record SosIncidentRowDto(
    string Id, string Type, string Source, string Status,
    string? TripId, string UserId, string UserName,
    decimal Lat, decimal Lng, string Market, DateTime RaisedAt,
    string? AcknowledgedByStaffId, DateTime? AcknowledgedAt,
    double? ResponseSeconds, string? Outcome, string? AuthorityName,
    string? AuthorityReference = null, string? AcknowledgedByName = null,
    string? Note = null, string? TripCode = null, string? Zone = null,
    string? SubjectType = null, string? SubjectId = null);

public record SosPersonDto(string Name, string? Phone, string? Vehicle = null, string? Plate = null);

public record SosStaffNoteDto(string By, DateTime At, string Text);

public record LocationPointDto(decimal Lat, decimal Lng, DateTime RecordedAt);

public record EmergencyContactDto(string Name, string Phone, string? Relationship);

public record SosIncidentDetailDto(
    SosIncidentRowDto Incident,
    IEnumerable<LocationPointDto> LocationTrail,
    IEnumerable<EmergencyContactDto> EmergencyContacts,
    string? PersonPhone, SosPersonDto? Rider, SosPersonDto? Driver,
    IEnumerable<SosStaffNoteDto> StaffNotes,
    // Who the ride was booked by, when the person in the car is someone else.
    SosPersonDto? BookedBy = null,
    // The page staff can open: the trip, the package, or the shared ride the seat is on.
    string? OpenType = null, string? OpenId = null,
    // Links the family can still open, so staff know who sees the red page.
    int Following = 0,
    TripCheckRowDto? Check = null);

internal static class SosText
{
    /// <summary>Alerts on a shared ride have no trip of their own; the check writes the code in its note.</summary>
    public static string? CodeIn(string? note) =>
        note is null ? null : Regex.Match(note, @"Trip (Z[A-Z]-[A-Z0-9]+)") is { Success: true } m ? m.Groups[1].Value : null;

    public static async Task<Dictionary<string, string>> StaffNamesAsync(
        IApplicationDbContext db, IEnumerable<string?> ids, CancellationToken ct)
    {
        var wanted = ids.Where(i => i != null).Select(i => i!).Distinct().ToList();
        return wanted.Count == 0 ? [] : await db.Staff.Where(x => wanted.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);
    }
}

// ── GET /admin/safety/incidents ───────────────────────────────────────────────

public record GetSosIncidentsQuery(string Market, string? Status, string? Type,
    string? Source, DateTime? From, DateTime? To, int Page, int PerPage) : IRequest<object>;

public class GetSosIncidentsHandler(IApplicationDbContext db)
    : IRequestHandler<GetSosIncidentsQuery, object>
{
    public async Task<object> Handle(GetSosIncidentsQuery req, CancellationToken ct)
    {
        var query = db.SosIncidents.Where(s => s.Market == req.Market).AsQueryable();

        if (!string.IsNullOrWhiteSpace(req.Status) &&
            Enum.TryParse<SosStatus>(req.Status, true, out var parsedStatus))
            query = query.Where(s => s.Status == parsedStatus);

        if (!string.IsNullOrWhiteSpace(req.Type) &&
            Enum.TryParse<SosType>(req.Type, true, out var parsedType))
            query = query.Where(s => s.Type == parsedType);

        if (!string.IsNullOrWhiteSpace(req.Source))
            query = query.Where(s => s.Source == req.Source.ToLower());

        if (req.From.HasValue) query = query.Where(s => s.CreatedAt >= req.From.Value);
        if (req.To.HasValue)   query = query.Where(s => s.CreatedAt <= req.To.Value);

        var perPage  = Math.Max(1, Math.Min(100, req.PerPage));
        var total    = await query.CountAsync(ct);
        var lastPage = (int)Math.Ceiling((double)total / perPage);

        var incidents = await query
            .OrderByDescending(s => s.CreatedAt)
            .Skip((req.Page - 1) * perPage).Take(perPage)
            .Select(s => new
            {
                s.Id, s.Type, s.Source, s.Status, s.TripId, s.UserId,
                s.Lat, s.Lng, s.Market, s.CreatedAt,
                s.AcknowledgedByStaffId, s.AcknowledgedAt,
                s.Outcome, s.AuthorityName, s.AuthorityReference, s.Notes,
                s.SubjectType, s.SubjectId
            })
            .ToListAsync(ct);

        var userIds = incidents.Select(s => s.UserId).Distinct().ToList();
        var users   = await db.Users
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FirstName, u.LastName })
            .ToDictionaryAsync(u => u.Id, ct);

        var staff   = await SosText.StaffNamesAsync(db, incidents.Select(s => s.AcknowledgedByStaffId), ct);
        var tripIds = incidents.Where(s => s.TripId != null).Select(s => s.TripId!).Distinct().ToList();
        var codes   = await db.Trips.Where(t => tripIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Code }).ToDictionaryAsync(t => t.Id, t => t.Code, ct);
        var zones   = await NearestZone.LoadAsync(db, req.Market, ct);

        var rows = incidents.Select(s =>
        {
            users.TryGetValue(s.UserId, out var user);
            var responseSeconds = s.AcknowledgedAt.HasValue
                ? (double?)(s.AcknowledgedAt.Value - s.CreatedAt).TotalSeconds
                : null;
            return new SosIncidentRowDto(
                s.Id, s.Type.ToString().ToLower(), s.Source,
                s.Status.ToString().ToLower(), s.TripId, s.UserId,
                user is not null ? $"{user.FirstName} {user.LastName}".Trim() : "—",
                s.Lat, s.Lng, s.Market, s.CreatedAt,
                s.AcknowledgedByStaffId, s.AcknowledgedAt,
                responseSeconds, s.Outcome, s.AuthorityName, s.AuthorityReference,
                staff.GetValueOrDefault(s.AcknowledgedByStaffId ?? ""), s.Notes,
                codes.GetValueOrDefault(s.TripId ?? "") ?? SosText.CodeIn(s.Notes),
                zones.Of(s.Lat, s.Lng)?.Name, s.SubjectType, s.SubjectId);
        }).ToArray();

        var facets = new Dictionary<string, Dictionary<string, int>>
        {
            ["status"] = incidents.GroupBy(s => s.Status.ToString().ToLower())
                             .ToDictionary(g => g.Key, g => g.Count()),
            ["type"]   = incidents.GroupBy(s => s.Type.ToString().ToLower())
                             .ToDictionary(g => g.Key, g => g.Count()),
            ["source"] = incidents.GroupBy(s => s.Source)
                             .ToDictionary(g => g.Key, g => g.Count())
        };

        return AdminApiResponse.Ok(rows, new AdminPagedMeta(req.Page, perPage, total, lastPage, facets));
    }
}

// ── GET /admin/safety/incidents/{id} ─────────────────────────────────────────

public record GetSosIncidentDetailQuery(string IncidentId) : IRequest<SosIncidentDetailDto?>;

public class GetSosIncidentDetailHandler(IApplicationDbContext db, IOptions<OpsSettings> opsOptions,
    IOptions<SafetySettings> safety)
    : IRequestHandler<GetSosIncidentDetailQuery, SosIncidentDetailDto?>
{
    public async Task<SosIncidentDetailDto?> Handle(GetSosIncidentDetailQuery req, CancellationToken ct)
    {
        var incident = await db.SosIncidents
            .Where(s => s.Id == req.IncidentId)
            .Select(s => new
            {
                s.Id, s.Type, s.Source, s.Status, s.TripId, s.UserId,
                s.Lat, s.Lng, s.Market, s.CreatedAt,
                s.AcknowledgedByStaffId, s.AcknowledgedAt,
                s.Outcome, s.Notes, s.AuthorityName, s.AuthorityReference,
                s.SubjectType, s.SubjectId
            })
            .FirstOrDefaultAsync(ct);

        if (incident is null) return null;

        var user = await db.Users
            .Where(u => u.Id == incident.UserId)
            .Select(u => new { u.FirstName, u.LastName, u.Phone })
            .FirstOrDefaultAsync(ct);

        var responseSeconds = incident.AcknowledgedAt.HasValue
            ? (double?)(incident.AcknowledgedAt.Value - incident.CreatedAt).TotalSeconds
            : null;

        var notes = await db.SosNotes.Where(n => n.IncidentId == incident.Id)
            .OrderBy(n => n.CreatedAt).ToListAsync(ct);
        var staff = await SosText.StaffNamesAsync(db,
            notes.Select(n => (string?)n.StaffId).Append(incident.AcknowledgedByStaffId), ct);

        // Alerts from before the type was saved only have a trip id.
        var about = incident.SubjectId is not null
            ? await ShareSubject.LoadAsync(db, incident.SubjectType!, incident.SubjectId, ct)
            : incident.TripId is null ? null : await ShareSubject.FindAsync(db, incident.TripId, ct);

        // Who to call. The passenger comes first when the ride was booked for someone else.
        SosPersonDto? rider = null, driver = null, bookedBy = null;
        if (about is not null)
        {
            rider = await db.Users.Where(u => u.Id == about.OwnerId)
                .Select(u => new SosPersonDto((u.FirstName + " " + u.LastName).Trim(), u.Phone, null, null))
                .FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(about.PassengerName))
                (bookedBy, rider) = (rider, new SosPersonDto(about.PassengerName, about.PassengerPhone));

            // A trip can hold the driver's profile id or their user id.
            var profile = about.DriverId is null ? null : await db.DriverProfiles
                .Where(d => d.Id == about.DriverId || d.UserId == about.DriverId)
                .Select(d => new { d.Id, d.UserId, d.User.FirstName, d.User.LastName, d.User.Phone })
                .FirstOrDefaultAsync(ct);
            if (profile is not null)
            {
                var car = await db.Vehicles.Where(v => (v.DriverId == profile.Id || v.DriverId == profile.UserId) && v.IsActive)
                    .Select(v => new { v.Make, v.Model, v.Plate }).FirstOrDefaultAsync(ct);
                driver = new SosPersonDto($"{profile.FirstName} {profile.LastName}".Trim(), profile.Phone,
                    car is null ? null : $"{car.Make} {car.Model}".Trim(), car?.Plate);
            }
        }

        var rules = await SafetyRules.ForAsync(db, safety.Value, incident.Market, ct);
        var following = about is null || !about.IsOpen(DateTime.UtcNow, rules.ShareClosesAfterMinutes) &&
                        incident.Status == SosStatus.Resolved ? 0
            : await db.TripShares.CountAsync(s => s.SubjectId == about.Id && s.RevokedAt == null, ct);
        var check = await db.TripSafetyChecks.AsNoTracking()
            .FirstOrDefaultAsync(c => c.SosIncidentId == incident.Id, ct);

        var row = new SosIncidentRowDto(
            incident.Id, incident.Type.ToString().ToLower(), incident.Source,
            incident.Status.ToString().ToLower(), incident.TripId, incident.UserId,
            user is not null ? $"{user.FirstName} {user.LastName}".Trim() : "—",
            incident.Lat, incident.Lng, incident.Market, incident.CreatedAt,
            incident.AcknowledgedByStaffId, incident.AcknowledgedAt,
            responseSeconds, incident.Outcome, incident.AuthorityName, incident.AuthorityReference,
            staff.GetValueOrDefault(incident.AcknowledgedByStaffId ?? ""), incident.Notes,
            about?.Code ?? SosText.CodeIn(incident.Notes),
            (await NearestZone.LoadAsync(db, incident.Market, ct)).Of(incident.Lat, incident.Lng)?.Name,
            about?.Type ?? incident.SubjectType, about?.Id ?? incident.SubjectId);

        // Driver GPS trail around the SOS — 5 min before to 30 min after
        IEnumerable<LocationPointDto> trail = [];
        if (about?.DriverId is not null)
        {
            var ids = await DriverKeys.BothAsync(db, about.DriverId, ct);
            var from = incident.CreatedAt.AddMinutes(-opsOptions.Value.SosTrailBeforeMinutes);
            var to   = incident.CreatedAt.AddMinutes(opsOptions.Value.SosTrailAfterMinutes);
            trail = await db.DriverLocationPoints
                .Where(p => ids.Contains(p.DriverId) && p.RecordedAt >= from && p.RecordedAt <= to)
                .OrderBy(p => p.RecordedAt)
                .Select(p => new LocationPointDto(p.Lat, p.Lng, p.RecordedAt))
                .ToListAsync(ct);
        }

        var contacts = await db.EmergencyContacts
            .Where(c => c.UserId == incident.UserId)
            .Select(c => new EmergencyContactDto(c.Name, c.Phone, c.Relationship))
            .ToListAsync(ct);

        return new SosIncidentDetailDto(row, trail, contacts, user?.Phone, rider, driver,
            notes.Select(n => new SosStaffNoteDto(staff.GetValueOrDefault(n.StaffId, "Staff"), n.CreatedAt, n.Text)).ToList(),
            bookedBy, about?.Type, about is { Type: ShareSubject.CoRideType } ? about.JobId : about?.Id,
            following, check is null ? null : TripCheckRowDto.From(check));
    }
}

// ── GET /admin/safety/metrics ─────────────────────────────────────────────────

public record GetSafetyMetricsQuery(string Market) : IRequest<object>;

public class GetSafetyMetricsHandler(IApplicationDbContext db)
    : IRequestHandler<GetSafetyMetricsQuery, object>
{
    public async Task<object> Handle(GetSafetyMetricsQuery req, CancellationToken ct)
    {
        var incidents = await db.SosIncidents
            .Where(s => s.Market == req.Market && s.Outcome != "false_alarm")
            .Select(s => new { s.CreatedAt, s.AcknowledgedAt, s.Type })
            .ToListAsync(ct);

        var responseTimes = incidents
            .Where(s => s.AcknowledgedAt.HasValue)
            .Select(s => (s.AcknowledgedAt!.Value - s.CreatedAt).TotalSeconds)
            .OrderBy(x => x)
            .ToList();

        var median = responseTimes.Count > 0 ? responseTimes[responseTimes.Count / 2] : 0d;
        var p95    = responseTimes.Count > 0
            ? responseTimes[Math.Max(0, (int)(responseTimes.Count * 0.95) - 1)]
            : 0d;

        var totalTrips    = await db.Trips.CountAsync(t => t.Market == req.Market, ct);
        var incidentsPer1k = totalTrips > 0
            ? Math.Round((double)incidents.Count / totalTrips * 1000, 2)
            : 0d;

        var byType = incidents
            .GroupBy(s => s.Type.ToString().ToLower())
            .Select(g => (object)new { type = g.Key, count = g.Count() })
            .ToList();

        return new
        {
            success = true,
            data = new
            {
                median_response_seconds  = Math.Round(median, 1),
                p95_response_seconds     = Math.Round(p95, 1),
                incidents_per_1000_trips = incidentsPer1k,
                by_type                  = byType,
                by_zone                  = Array.Empty<object>()
            }
        };
    }
}
