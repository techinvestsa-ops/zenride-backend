using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Models;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Admin.Config.Dtos;
using Izigo.Application.Features.Config.Queries;
using Izigo.Application.Features.Safety.Commands;
using Izigo.Application.Features.Sharing.Helpers;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Izigo.Application.Features.Admin.Config.Queries;

// ── GET /admin/config ─────────────────────────────────────────────────────────────

public record GetAdminConfigQuery(string Market) : IRequest<object>;

public class GetAdminConfigHandler(IApplicationDbContext db, IOptions<DispatchSettings> dispatchOptions,
    IOptions<SafetySettings> safety)
    : IRequestHandler<GetAdminConfigQuery, object>
{
    public async Task<object> Handle(GetAdminConfigQuery req, CancellationToken ct)
    {
        var dispatch = await db.DispatchConfigs
            .FirstOrDefaultAsync(d => d.Market == req.Market, ct);

        var flags = await db.FeatureFlags
            .Where(f => f.Market == req.Market)
            .Select(f => new FeatureFlagDto(f.Key, f.Description, f.Enabled, f.RolloutPct, f.Scope))
            .ToListAsync(ct);

        var dispatchDto = dispatch is not null
            ? new DispatchConfigDto(
                dispatch.Market, dispatch.OfferTimeoutSeconds, dispatch.SearchRadiusM,
                dispatch.Strategy, dispatch.MaxConcurrentOffers,
                dispatch.LocationPingOnTripS, dispatch.LocationPingIdleS,
                dispatch.UpdatedByStaffId, dispatch.UpdatedAt)
            : new DispatchConfigDto(req.Market,
                dispatchOptions.Value.OfferTimeoutSeconds, dispatchOptions.Value.SearchRadiusM,
                dispatchOptions.Value.Strategy, dispatchOptions.Value.MaxConcurrentOffers,
                dispatchOptions.Value.LocationPingOnTripS, dispatchOptions.Value.LocationPingIdleS,
                null, null);

        var platform = await db.PlatformConfigs
            .FirstOrDefaultAsync(c => c.Market == req.Market, ct);

        object? versions = platform is null ? null : new
        {
            ios = new
            {
                latest = platform.LatestAppVersionIos,
                minimum = platform.MinAppVersionIos,
                store_url = platform.IosStoreUrl
            },
            android = new
            {
                latest = platform.LatestAppVersionAndroid,
                minimum = platform.MinAppVersionAndroid,
                store_url = platform.AndroidStoreUrl
            }
        };

        return AdminApiResponse.Ok(new
        {
            dispatch = dispatchDto, flags, versions,
            driver_versions = platform is null ? null : new { ios = Driver(platform, true), android = Driver(platform, false) },
            contact = platform is null ? null : new
            {
                sos_phone = platform.SosPhone, support_phone = platform.SupportPhone, police = SosNumber.Police(req.Market),
            },
            safety = SafetyRules.Read(platform?.SafetyRulesJson, safety.Value),
            maintenance = platform is null ? null : new
            {
                rider = platform.MaintenanceModeRider, driver = platform.MaintenanceModeDriver, message = platform.MaintenanceMessage,
            },
        });

        static object Driver(Domain.Entities.PlatformConfig c, bool ios)
        {
            var v = AppVersions.For(c, "driver", ios);
            return new { latest = v.Latest, minimum = v.Minimum, store_url = v.StoreUrl };
        }
    }
}

// ── GET /admin/texting ────────────────────────────────────────────────────────

/// <summary>Is texting working? Counts cover the last 7 days.</summary>
public record GetTextingQuery : IRequest<TextingDto>;

public record TextingDto(bool Ready, string? Provider, int Sent, int Failed, DateTime? LastSentAt, DateTime? LastFailedAt, string? LastError);

public class GetTextingHandler(IApplicationDbContext db, ISmsService sms) : IRequestHandler<GetTextingQuery, TextingDto>
{
    public async Task<TextingDto> Handle(GetTextingQuery req, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-7);
        var rows = db.TextMessages.AsNoTracking();
        var counts = await rows.Where(t => t.CreatedAt >= since).GroupBy(t => t.Sent)
            .Select(g => new { Sent = g.Key, Count = g.Count() }).ToListAsync(ct);
        var ok = await rows.Where(t => t.Sent).OrderByDescending(t => t.CreatedAt)
            .Select(t => (DateTime?)t.CreatedAt).FirstOrDefaultAsync(ct);
        var bad = await rows.Where(t => !t.Sent).OrderByDescending(t => t.CreatedAt)
            .Select(t => new { t.CreatedAt, t.Error }).FirstOrDefaultAsync(ct);
        return new TextingDto(!sms.NotSetUp, sms.NotSetUp ? null : sms.Provider,
            counts.FirstOrDefault(c => c.Sent)?.Count ?? 0, counts.FirstOrDefault(c => !c.Sent)?.Count ?? 0,
            ok, bad?.CreatedAt, bad?.Error);
    }
}

// ── GET /admin/config/flags ───────────────────────────────────────────────────────

public record GetFeatureFlagsQuery(string Market) : IRequest<object>;

public class GetFeatureFlagsHandler(IApplicationDbContext db)
    : IRequestHandler<GetFeatureFlagsQuery, object>
{
    // The 10 canonical flag keys with descriptions
    private static readonly (string Key, string Desc)[] CanonicalFlags =
    [
        ("co_ride_enabled",   "Enable co-ride (shared) vertical"),
        ("package_enabled",   "Enable package delivery vertical"),
        ("food_enabled",      "Enable food ordering vertical"),
        ("scheduled_rides",   "Allow riders to schedule future rides"),
        ("tipping",           "Allow riders to tip drivers"),
        ("wallet_transfer",   "Allow wallet-to-wallet transfers"),
        ("instant_payout",    "Allow drivers to request instant payouts"),
        ("referrals",         "Enable referral programme"),
        ("masked_calls",      "Mask phone numbers during calls"),
        ("biometric_login",   "Allow biometric authentication login")
    ];

    public async Task<object> Handle(GetFeatureFlagsQuery req, CancellationToken ct)
    {
        var stored = await db.FeatureFlags
            .Where(f => f.Market == req.Market)
            .ToListAsync(ct);

        var result = CanonicalFlags.Select(canonical =>
        {
            var f = stored.FirstOrDefault(x => x.Key == canonical.Key);
            return new FeatureFlagDto(
                canonical.Key, canonical.Desc,
                f?.Enabled ?? false,
                f?.RolloutPct ?? 100,
                f?.Scope ?? "global");
        }).ToList();

        return AdminApiResponse.Ok(result, new AdminPagedMeta(1, 100, result.Count, 1));
    }
}

// ── GET /admin/integrations ───────────────────────────────────────────────────────

public record GetIntegrationsQuery(string Market) : IRequest<object>;

public class GetIntegrationsHandler(IApplicationDbContext db)
    : IRequestHandler<GetIntegrationsQuery, object>
{
    public async Task<object> Handle(GetIntegrationsQuery req, CancellationToken ct)
    {
        var integrations = await db.Integrations
            .Where(i => i.Market == req.Market)
            .Select(i => new IntegrationDto(i.Key, i.Label, i.IsConnected, i.LastError, i.KeyLastRotatedAt))
            .ToListAsync(ct);

        return AdminApiResponse.Ok(integrations, new AdminPagedMeta(1, 100, integrations.Count, 1));
    }
}
