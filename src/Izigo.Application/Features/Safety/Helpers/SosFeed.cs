using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;

namespace Izigo.Application.Features.Safety.Helpers;

/// <summary>Tells every open dashboard that an alert has changed, so nobody works from an old screen.</summary>
public static class SosFeed
{
    public static Task ChangedAsync(IRealtimeService? realtime, SosIncident incident, string text, CancellationToken ct) =>
        realtime is null ? Task.CompletedTask : realtime.PublishToAdminAsync(incident.Market, "sos.updated", new
        {
            incident_id = incident.Id,
            status      = incident.Status.ToString().ToLower(),
            text,
        }, ct);
}
