using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;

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

        await Notices.SendAsync(db, push, trip.DriverId, title, body, "job.updated", trip.Id,
            $"izigo://driver/job/{trip.Id}", NotificationGroup.Trip, ct);
    }
}
