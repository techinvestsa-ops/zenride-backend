using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Sharing.Commands;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Admin.Safety.Commands;

// ── POST /admin/trips/{id}/shares/stop ────────────────────────────────────────

/// <param name="ShareId">One link, or every open link when empty.</param>
public record StopTripSharingCommand(string Id, string? ShareId, string Reason, string StaffId, string StaffName)
    : IRequest<SafetyCommandResult>;

public class StopTripSharingHandler(IApplicationDbContext db, IAuditService audit, IPushService push)
    : IRequestHandler<StopTripSharingCommand, SafetyCommandResult>
{
    public async Task<SafetyCommandResult> Handle(StopTripSharingCommand cmd, CancellationToken ct)
    {
        var subject = await ShareSubject.FindAsync(db, cmd.Id, ct);
        if (subject is null) return new(false, "TRIP_NOT_FOUND");

        var shares = await db.TripShares.Where(s => s.SubjectId == subject.Id && s.RevokedAt == null &&
            (cmd.ShareId == null || s.Id == cmd.ShareId)).ToListAsync(ct);
        if (shares.Count == 0) return new(false, "NOTHING_SHARED");

        foreach (var share in shares)
        {
            share.RevokedAt = DateTime.UtcNow;
            share.RevokedByStaffId = cmd.StaffId;
        }
        await audit.RecordAsync(cmd.StaffId, cmd.StaffName, AuditAction.TripSharingStop,
            "Trip", subject.Id, reason: cmd.Reason,
            before: new { OpenLinks = shares.Count }, after: new { StoppedLinks = shares.Select(s => s.Id) }, ct: ct);

        // Someone could call pretending to be the rider: the rider always hears about it.
        await Notices.SendAsync(db, push, subject.OwnerId, "Trip sharing stopped",
            "Our team stopped it for you. If you did not ask for this, contact support.",
            "share.stopped", subject.Id, ShareNotice.DeepLink(subject), NotificationGroup.Trip, ct);
        return new(true, null);
    }
}
