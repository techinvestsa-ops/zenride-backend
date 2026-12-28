using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Admin.Ops.Queries;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Admin.Zones;

/// <summary>Names a position after the closest zone, when one is close enough to be useful.</summary>
internal sealed class NearestZone(IReadOnlyList<NearestZone.Place> places)
{
    private const double MaxKm = 10;

    internal record Place(string Id, string Name, double Lat, double Lng);

    internal static async Task<NearestZone> LoadAsync(IApplicationDbContext db, string market, CancellationToken ct) =>
        new((await db.Zones.Where(z => z.Market == market)
                .Select(z => new { z.Id, z.Name, z.CenterLat, z.CenterLng }).ToListAsync(ct))
            .Select(z => new Place(z.Id, z.Name, (double)z.CenterLat, (double)z.CenterLng)).ToList());

    internal Place? Of(decimal? lat, decimal? lng)
    {
        if (lat is not { } y || lng is not { } x) return null;
        var best = places
            .Select(p => (Place: p, Km: GetLiveOpsHandler.HaversineKm((double)y, (double)x, p.Lat, p.Lng)))
            .OrderBy(p => p.Km).FirstOrDefault();
        return best.Place is not null && best.Km < MaxKm ? best.Place : null;
    }
}
