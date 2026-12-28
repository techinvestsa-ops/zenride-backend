using Izigo.Application.Common.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Common.Helpers;

/// <summary>
/// A driver has two ids: the profile's (drv_, used by the staff dashboard) and the user's
/// (usr_, which the apps write on wallets, vehicles, trips, papers, payouts and positions).
/// Staff screens that looked for one and found the other showed empty wallets and no vehicle.
/// Look up through here and either id works.
/// </summary>
public static class DriverKeys
{
    /// <summary>Both ids of one driver, given either.</summary>
    public static async Task<string[]> BothAsync(IApplicationDbContext db, string id, CancellationToken ct)
    {
        var d = await db.DriverProfiles.Where(p => p.Id == id || p.UserId == id)
            .Select(p => new { p.Id, p.UserId }).FirstOrDefaultAsync(ct);
        return d is null ? [id] : [d.Id, d.UserId];
    }

    /// <summary>Rows that can be found by either id.</summary>
    public static Dictionary<string, T> ByEitherId<T>(this IEnumerable<T> rows, Func<T, string> profileId, Func<T, string> userId)
    {
        var map = new Dictionary<string, T>();
        foreach (var row in rows)
        {
            map[profileId(row)] = row;
            if (!string.IsNullOrEmpty(userId(row))) map.TryAdd(userId(row), row);
        }
        return map;
    }
}
