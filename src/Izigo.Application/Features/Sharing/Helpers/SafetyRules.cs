using System.Text.Json;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Sharing.Helpers;

/// <summary>The limits that apply in one market: what the team saved, else the server's own.</summary>
public static class SafetyRules
{
    public static async Task<SafetySettings> ForAsync(
        IApplicationDbContext db, SafetySettings defaults, string market, CancellationToken ct) =>
        Read(await db.PlatformConfigs.AsNoTracking().Where(c => c.Market == market)
            .Select(c => c.SafetyRulesJson).FirstOrDefaultAsync(ct), defaults);

    public static async Task<Dictionary<string, SafetySettings>> AllAsync(
        IApplicationDbContext db, SafetySettings defaults, CancellationToken ct)
    {
        var rows = await db.PlatformConfigs.AsNoTracking()
            .Select(c => new { c.Market, c.SafetyRulesJson }).ToListAsync(ct);
        return rows.DistinctBy(r => r.Market).ToDictionary(r => r.Market, r => Read(r.SafetyRulesJson, defaults));
    }

    public static string Write(SafetySettings rules) => JsonSerializer.Serialize(rules);

    /// <summary>Unreadable or out of range counts as not set: a bad row must never switch safety off.</summary>
    public static SafetySettings Read(string? json, SafetySettings defaults)
    {
        if (string.IsNullOrWhiteSpace(json)) return defaults;
        try
        {
            return JsonSerializer.Deserialize<SafetySettings>(json) is { } saved && Problem(saved) is null ? saved : defaults;
        }
        catch (JsonException) { return defaults; }
    }

    /// <summary>The first value that makes no sense, in words for the person saving, or null.</summary>
    public static string? Problem(SafetySettings s)
    {
        (int Value, int Min, int Max, string What)[] limits =
        [
            (s.ShareClosesAfterMinutes, 5, 240, "A link closes 5 to 240 minutes after the trip."),
            (s.StoppedMinutes, 3, 60, "A car counts as stopped after 3 to 60 minutes."),
            (s.StoppedRadiusM, 30, 300, "The distance for a stopped car is 30 to 300 metres."),
            (s.OffRouteMinutes, 1, 30, "A car counts as off its route after 1 to 30 minutes."),
            (s.OffRouteM, 200, 5000, "The distance from the route is 200 to 5,000 metres."),
            (s.AnswerWithinMinutes, 1, 15, "A rider gets 1 to 15 minutes to answer."),
            (s.AskAgainAfterMinutes, 5, 120, "The quiet time is 5 to 120 minutes."),
            (s.NightStartsAtHour, 0, 23, "Night starts at an hour from 0 to 23."),
            (s.NightEndsAtHour, 0, 23, "Night ends at an hour from 0 to 23."),
        ];
        foreach (var l in limits)
            if (l.Value < l.Min || l.Value > l.Max) return l.What;
        // SharesAt reads "from the evening, past midnight, to the morning".
        return s.NightStartsAtHour <= s.NightEndsAtHour ? "Night must start in the evening and end the next morning." : null;
    }
}
