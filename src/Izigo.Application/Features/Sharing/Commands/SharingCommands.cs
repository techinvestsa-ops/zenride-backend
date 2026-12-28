using Izigo.Application.Features.Safety.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Features.Safety.Commands;
using Izigo.Application.Features.Safety.Dtos;
using Izigo.Application.Features.Sharing.Dtos;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Application.Features.Sharing.Queries;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Izigo.Application.Features.Sharing.Commands;

// ── POST /trips/{id}/shares ───────────────────────────────────────────────────

public record CreateSharesCommand(string OwnerId, string SubjectId, string[]? ContactIds) : IRequest<List<TripShareDto>>;

public class CreateSharesHandler(IApplicationDbContext db, ISmsService sms, IGeoService geo,
    IOptions<AppSettings> app, IOptions<SafetySettings> safety)
    : IRequestHandler<CreateSharesCommand, List<TripShareDto>>
{
    public async Task<List<TripShareDto>> Handle(CreateSharesCommand cmd, CancellationToken ct)
    {
        var subject = await ShareSubject.OwnedAsync(db, cmd.OwnerId, cmd.SubjectId, ct);
        var rules = await SafetyRules.ForAsync(db, safety.Value, subject.Market, ct);
        if (subject.EndedAt != null || !subject.IsOpen(DateTime.UtcNow, rules.ShareClosesAfterMinutes))
            throw new InvalidOperationException("CONFLICT: This trip has ended, so there is nothing to follow.");

        var ids = (cmd.ContactIds ?? []).Distinct().ToArray();
        var contacts = ids.Length == 0 ? [] : await db.EmergencyContacts
            .Where(c => c.UserId == cmd.OwnerId && ids.Contains(c.Id)).ToListAsync(ct);
        if (contacts.Count != ids.Length) throw new KeyNotFoundException("Contact not found.");

        var open = await db.TripShares
            .Where(s => s.SubjectId == subject.Id && s.RevokedAt == null).ToListAsync(ct);
        var route = await RouteAsync(subject, open, ct);

        // Sharing twice gives the same link back, never a second one to forget about.
        TripShare Open(string kind, EmergencyContact? contact)
        {
            var share = open.FirstOrDefault(s => s.Kind == kind && s.ContactId == contact?.Id);
            if (share is not null) return share;
            share = NewShare(subject, kind, contact, route);
            db.TripShares.Add(share);
            return share;
        }

        var shares = contacts.Count == 0
            ? [Open("link", null)]
            : contacts.Select(c => Open("contact", c)).ToList();
        await db.SaveChangesAsync(ct);

        var untexted = shares.Where(s => s is { Kind: "contact", LinkTextedAt: null }).ToList();
        if (untexted.Count > 0 && !sms.NotSetUp)
        {
            var (name, fr) = await OwnerAsync(db, cmd.OwnerId, ct);
            foreach (var share in untexted)
            {
                share.TextAttempts++;
                if (await ShareTexts.TrySendAsync(sms, share.Phone,
                        ShareTexts.Link(fr, subject.Type, name, ShareLinks.Url(app.Value.ShareBaseUrl, share.Token)), ct))
                    share.LinkTextedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync(ct);
        }
        return shares.Select(s => ShareLinks.ToDto(s, app.Value.ShareBaseUrl)).ToList();
    }

    internal static TripShare NewShare(ShareSubject subject, string kind, EmergencyContact? contact, string? route) => new()
    {
        Token = ShareLinks.NewToken(), OwnerId = subject.OwnerId,
        SubjectType = subject.Type, SubjectId = subject.Id, Kind = kind,
        ContactId = contact?.Id, Name = contact?.Name, Phone = contact?.Phone, RoutePolyline = route,
    };

    internal static async Task<(string Name, bool French)> OwnerAsync(IApplicationDbContext db, string id, CancellationToken ct)
    {
        var u = await db.Users.Where(x => x.Id == id).Select(x => new { x.FirstName, x.Language }).FirstOrDefaultAsync(ct);
        return (u?.FirstName ?? "ZenRide", u?.Language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) != true);
    }

    /// <summary>Shared rides store no road route. Ask once per seat and keep it.</summary>
    private async Task<string?> RouteAsync(ShareSubject s, List<TripShare> open, CancellationToken ct)
    {
        if (s.Type != ShareSubject.CoRideType) return null;
        if (open.Select(o => o.RoutePolyline).FirstOrDefault(r => r != null) is { } known) return known;
        try
        {
            var route = await geo.GetRouteAsync(new GeoPoint(s.PickupLat, s.PickupLng),
                new GeoPoint(s.DropoffLat, s.DropoffLng), null, "driving", ct);
            return string.IsNullOrEmpty(route?.EncodedPolyline) ? null : route.EncodedPolyline;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;   // the page draws a straight line instead
        }
    }
}

// ── DELETE /trips/{id}/shares/{shareId}  and  DELETE /trips/{id}/shares ───────

public record StopSharingCommand(string OwnerId, string SubjectId, string? ShareId) : IRequest;

public class StopSharingHandler(IApplicationDbContext db) : IRequestHandler<StopSharingCommand>
{
    public async Task Handle(StopSharingCommand cmd, CancellationToken ct)
    {
        var subject = await ShareSubject.OwnedAsync(db, cmd.OwnerId, cmd.SubjectId, ct);
        var shares = await db.TripShares.Where(s => s.SubjectId == subject.Id && s.OwnerId == cmd.OwnerId &&
            s.RevokedAt == null && (cmd.ShareId == null || s.Id == cmd.ShareId)).ToListAsync(ct);
        if (cmd.ShareId != null && shares.Count == 0) throw new KeyNotFoundException("Link not found.");
        foreach (var share in shares) share.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}

// ── POST /trips/shared/{token}/reply — public ─────────────────────────────────

public record ReplyToShareCommand(string Token, string Kind) : IRequest;

public class ReplyToShareHandler(IApplicationDbContext db, IRealtimeService realtime, IPushService push,
    IOptions<SafetySettings> safety) : IRequestHandler<ReplyToShareCommand>
{
    private static readonly Dictionary<string, string> Replies = new()
    {
        ["seen"] = "I see you", ["call_me"] = "Call me", ["safe_trip"] = "Have a safe trip",
    };

    public async Task Handle(ReplyToShareCommand cmd, CancellationToken ct)
    {
        // Fixed messages only: a public page must not become a way to write anything to a rider.
        if (!Replies.TryGetValue(cmd.Kind ?? "", out var text))
            throw new ArgumentException("VALIDATION_ERROR: Unknown reply.");
        var (share, subject, _, _) = await OpenShare.RequireAsync(db, cmd.Token, safety.Value, ct);
        var now = DateTime.UtcNow;
        if (share.LastReplyAt > now.AddSeconds(-20))
            throw new InvalidOperationException("CONFLICT: Your message was just sent. Wait a moment before the next one.");

        share.LastReply = cmd.Kind;
        share.LastReplyAt = now;
        await db.SaveChangesAsync(ct);

        var name = ShareLinks.FirstName(share.Name);
        await realtime.PublishToUserAsync(share.OwnerId, "share.reply", new
        {
            share_id = share.Id, subject_type = subject.Type, subject_id = subject.Id, trip_id = subject.TripId,
            name = name == "" ? null : name, phone = share.Phone, kind = cmd.Kind, at = now,
        }, ct);
        await Notices.SendAsync(db, push, share.OwnerId, name == "" ? "Someone following your trip" : name, text,
            "share.reply", subject.Id, ShareNotice.DeepLink(subject), NotificationGroup.Trip, ct);
    }
}

internal static class ShareNotice
{
    public static string DeepLink(ShareSubject s) => s.Type switch
    {
        ShareSubject.CoRideType  => $"izigo://co-ride/booking/{s.Id}",
        ShareSubject.PackageType => $"izigo://package/{s.Id}",
        _                        => $"izigo://ride/{s.Id}",
    };
}

// ── PUT /safety/settings ──────────────────────────────────────────────────────

public record UpdateSafetySettingsCommand(string UserId, UpdateSafetySettingsRequest Request) : IRequest<SafetySettingsDto>;

public class UpdateSafetySettingsHandler(IApplicationDbContext db, ISmsService sms, IOptions<SafetySettings> safety)
    : IRequestHandler<UpdateSafetySettingsCommand, SafetySettingsDto>
{
    public async Task<SafetySettingsDto> Handle(UpdateSafetySettingsCommand cmd, CancellationToken ct)
    {
        var (auto, arrived, check) = cmd.Request;
        if (auto != null && !SafetyPrefs.AutoShareValues.Contains(auto))
            throw new ArgumentException("VALIDATION_ERROR: auto_share must be always, night or never.");
        if (auto != null) await SafetyPrefs.SetAsync(db, cmd.UserId, SafetyPrefs.AutoShareKey, auto, ct);
        if (arrived is { } a) await SafetyPrefs.SetAsync(db, cmd.UserId, SafetyPrefs.ArrivedKey, a ? "true" : "false", ct);
        if (check is { } c) await SafetyPrefs.SetAsync(db, cmd.UserId, SafetyPrefs.CheckKey, c ? "true" : "false", ct);
        await db.SaveChangesAsync(ct);
        return await new GetSafetySettingsHandler(db, sms, safety).Handle(new GetSafetySettingsQuery(cmd.UserId), ct);
    }
}

// ── POST /safety/checks/{id}/answer ───────────────────────────────────────────

public record AnswerTripCheckCommand(string UserId, string CheckId, string Answer) : IRequest<AnswerTripCheckDto>;

public class AnswerTripCheckHandler(IApplicationDbContext db, ISender mediator, IRealtimeService? realtime = null)
    : IRequestHandler<AnswerTripCheckCommand, AnswerTripCheckDto>
{
    public async Task<AnswerTripCheckDto> Handle(AnswerTripCheckCommand cmd, CancellationToken ct)
    {
        if (cmd.Answer is not ("ok" or "help"))
            throw new ArgumentException("VALIDATION_ERROR: answer must be ok or help.");
        var check = await db.TripSafetyChecks.FirstOrDefaultAsync(c => c.Id == cmd.CheckId && c.OwnerId == cmd.UserId, ct)
            ?? throw new KeyNotFoundException("Check not found.");
        var subject = await ShareSubject.LoadAsync(db, check.SubjectType, check.SubjectId, ct);
        var number = await SosNumber.ForAsync(db, subject?.Market ?? "ci", ct);
        if (check.Answer != null) return new AnswerTripCheckDto(check.Answer, check.SosIncidentId, number);

        var alert = check.SosIncidentId is null ? null
            : await db.SosIncidents.FirstOrDefaultAsync(i => i.Id == check.SosIncidentId, ct);
        string? sosId = check.SosIncidentId;
        if (cmd.Answer == "help")
        {
            // A real SOS: the team is alerted, the contacts texted and the family's page turns red.
            var sos = await mediator.Send(new TriggerSosCommand(cmd.UserId, new TriggerSosRequest(
                "other", "rider", (double)check.Lat, (double)check.Lng, subject?.TripId, "Asked for help on a trip check")), ct);
            sosId = sos.SosId;
        }
        else if (alert is not null)
        {
            // The team already has it: tell them, and let them close it.
            alert.Notes = $"{alert.Notes} The rider answered OK at {DateTime.UtcNow:HH:mm}.".Trim();
        }

        check.Answer = cmd.Answer;
        check.AnsweredAt = DateTime.UtcNow;
        check.SosIncidentId = sosId;
        await db.SaveChangesAsync(ct);
        if (alert is not null && cmd.Answer == "ok")
            await SosFeed.ChangedAsync(realtime, alert, "The rider answered: I am OK", ct);
        return new AnswerTripCheckDto(check.Answer, sosId, number);
    }
}
