using Izigo.Application.Common.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Common.Helpers;

/// <summary>
/// The currency and cash limit of a market, as set in the dashboard. Market
/// "ci" is Conakry and runs in Guinean francs; amounts must never be hardcoded
/// in another currency, since 10,000 GNF is only about 650 CFA.
/// </summary>
public static class MarketMoney
{
    public const string DefaultMarket   = "ci";
    public const string DefaultCurrency = "GNF";

    /// <summary>Used only when the market has no commission settings yet.</summary>
    public const long DefaultCashCap = 150_000;

    public static async Task<string> CurrencyAsync(
        IApplicationDbContext db, CancellationToken ct, string market = DefaultMarket)
    {
        var currency = await db.PlatformConfigs
            .Where(c => c.Market == market)
            .Select(c => c.Currency)
            .FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(currency) ? DefaultCurrency : currency;
    }

    /// <summary>What a driver may owe from cash trips before they must settle.</summary>
    public static async Task<long> CashCapAsync(
        IApplicationDbContext db, CancellationToken ct, string market = DefaultMarket)
    {
        var cap = await db.CommissionConfigs
            .Where(c => c.Market == market && c.EffectiveFrom <= DateTime.UtcNow)
            .OrderByDescending(c => c.Version)
            .Select(c => (long?)c.CashSettlementCap)
            .FirstOrDefaultAsync(ct);
        return cap is > 0 ? cap.Value : DefaultCashCap;
    }
}
