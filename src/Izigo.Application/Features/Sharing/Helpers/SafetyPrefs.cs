using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Sharing.Helpers;

/// <param name="AutoShare">always | night | never</param>
public record SafetyPrefs(string AutoShare = "never", bool ArrivedMessage = true, bool TripCheck = true)
{
    public const string AutoShareKey = "safety.auto_share",
        ArrivedKey = "safety.arrived_message", CheckKey = "safety.trip_check";
    public static readonly string[] AutoShareValues = ["always", "night", "never"];
    private static readonly string[] Keys = [AutoShareKey, ArrivedKey, CheckKey];

    public static async Task<SafetyPrefs> ForAsync(IApplicationDbContext db, string userId, CancellationToken ct) =>
        (await ForAsync(db, [userId], ct))[userId];

    public static async Task<Dictionary<string, SafetyPrefs>> ForAsync(
        IApplicationDbContext db, IReadOnlyCollection<string> userIds, CancellationToken ct)
    {
        var rows = await db.UserPreferences.AsNoTracking()
            .Where(p => userIds.Contains(p.UserId) && Keys.Contains(p.Key)).ToListAsync(ct);
        return userIds.Distinct().ToDictionary(id => id, id =>
        {
            string? Value(string key) => rows.FirstOrDefault(r => r.UserId == id && r.Key == key)?.Value;
            return new SafetyPrefs(Value(AutoShareKey) ?? "never", Value(ArrivedKey) != "false", Value(CheckKey) != "false");
        });
    }

    public static async Task SetAsync(IApplicationDbContext db, string userId, string key, string value, CancellationToken ct)
    {
        var row = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == userId && p.Key == key, ct);
        if (row is null) db.UserPreferences.Add(new UserPreference { UserId = userId, Key = key, Value = value });
        else row.Value = value;
    }

    /// <summary>Guinea keeps UTC all year, so server hours are local hours.</summary>
    public bool SharesAt(DateTime now, SafetySettings s) => AutoShare switch
    {
        "always" => true,
        "night"  => now.Hour >= s.NightStartsAtHour || now.Hour < s.NightEndsAtHour,
        _        => false,
    };
}
