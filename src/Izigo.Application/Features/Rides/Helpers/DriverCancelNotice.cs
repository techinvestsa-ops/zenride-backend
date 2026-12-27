using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Rides.Helpers;

/// <summary>Tells the assigned driver the customer called the job off, in the app and by push.</summary>
internal static class DriverCancelNotice
{
    public static async Task SendAsync(
        IApplicationDbContext db, IRealtimeService realtime, IPushService push,
        Trip trip, string? reason, string title, string body, CancellationToken ct)
    {
        if (trip.DriverId is null) return;

        await realtime.PublishToDriverAsync(trip.DriverId, "job.updated", new
        {
            job_id = trip.Id,
            state  = "cancelled_by_rider",
            reason
        }, ct);

        var fcmToken = await db.UserDevices
            .Where(d => d.UserId == trip.DriverId && d.FcmToken != null)
            .OrderByDescending(d => d.UpdatedAt)
            .Select(d => d.FcmToken!)
            .FirstOrDefaultAsync(ct);

        if (fcmToken is not null)
            await push.SendAsync(fcmToken,
                title:    title,
                body:     body,
                type:     "job.updated",
                entityId: trip.Id,
                deepLink: $"izigo://driver/job/{trip.Id}",
                ct:       ct);
    }
}
