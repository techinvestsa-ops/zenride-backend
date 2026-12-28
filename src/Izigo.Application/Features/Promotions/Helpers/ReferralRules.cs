using System.Text.Json;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Promotions.Helpers;

/// <summary>What an invitation pays: staff's settings (PUT /admin/referrals/config), or the defaults.</summary>
/// <param name="Referrer">To the person who invited, for each friend.</param>
/// <param name="Referred">To the friend, when they enter the code.</param>
/// <param name="Trips">Trips the friend completes before the inviter is paid.</param>
/// <param name="Cap">The most one person can earn by inviting; null means no limit.</param>
public record ReferralRules(bool Enabled, long Referrer, long Referred, int Trips, long? Cap)
{
    public const long DefaultReferred = 10_000;

    public static async Task<ReferralRules> ReadAsync(IApplicationDbContext db, AppSettings settings, CancellationToken ct,
        string market = MarketMoney.DefaultMarket)
    {
        var config = await db.PlatformConfigs.AsNoTracking()
            .Where(c => c.Market == market)
            .Select(c => new { c.ReferralEnabled, c.ReferralConfigJson })
            .FirstOrDefaultAsync(ct);
        var rules = new ReferralRules(config?.ReferralEnabled ?? true, settings.ReferralRewardPerInvite, DefaultReferred, 1, null);
        if (string.IsNullOrWhiteSpace(config?.ReferralConfigJson)) return rules;
        try
        {
            using var doc = JsonDocument.Parse(config.ReferralConfigJson);
            long? Read(string key) => doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
            return rules with
            {
                Referrer = Math.Max(0, Read("reward_referrer") ?? rules.Referrer),
                Referred = Math.Max(0, Read("reward_referred") ?? rules.Referred),
                Trips    = (int)Math.Clamp(Read("qualification_trips") ?? 1, 1, 1_000),
                Cap      = Read("cap") is > 0 and var cap ? cap : null,
            };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return rules;
        }
    }
}
