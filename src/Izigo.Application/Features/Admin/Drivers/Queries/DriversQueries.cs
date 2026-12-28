using Izigo.Application.Features.Admin.Zones;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Features.Admin.Safety.Queries;
using Izigo.Application.Common.Models;
using Izigo.Application.Features.Admin.Ops.Queries;
using Izigo.Application.Features.Admin.Trips.Queries;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Admin.Drivers.Queries;

// ── DTOs ─────────────────────────────────────────────────────────────────────

public record DriverRowDto(
    string Id, string Name, string PhoneMasked, string KycStatus,
    bool IsOnline, int TotalTrips, long LifetimeEarnings, long CashOwed,
    long WalletBalance, string Currency, decimal Rating,
    int? DocsExpiringDays, string Status,
    long ReportedPaid = 0,
    string? Vehicle = null, string? Plate = null, string? VehicleType = null,
    IReadOnlyList<string>? Verticals = null, string? Zone = null,
    decimal? AcceptanceRate = null, decimal? CompletionRate = null, decimal? CancellationRate = null,
    DateTime? JoinedAt = null);   // cash the driver says they remitted; confirm before settling

public record DriverVehicleDto(string? Make, string? Model, int? Year, string? Color,
    string? Plate, string? Type, int Seats);

public record DriverPerformanceDto(decimal Rating, decimal AcceptanceRate,
    decimal CompletionRate, decimal CancellationRate, int TotalTrips);

public record DriverMoneyDto(long WalletBalance, long CashOwed, long LifetimeEarnings,
    string Currency, string? PayoutAccountMasked, string? PayoutMethod);

public record DriverDocumentDto(string Id, string Type, string Status,
    DateTime? ExpiresAt, DateTime? ReviewedAt);

public record DriverDetailDto(
    string Id, string Name, string PhoneMasked, string? Email, string? PhotoUrl,
    DateTime JoinedAt, string KycStatus, bool IsOnline,
    DriverVehicleDto? Vehicle, IEnumerable<string> VerticalsAllowed,
    DriverPerformanceDto Performance, DriverMoneyDto Money,
    IEnumerable<DriverDocumentDto> Documents, DriverChecksDto? TripChecks = null);

/// <summary>"Are you OK?" questions asked on this driver's trips.</summary>
public record DriverChecksDto(int Days, int Asked, int Stopped, int OffRoute, int SentToTeam);

public record DriverJobRowDto(string Id, string Code, string Vertical,
    string PickupLabel, string DropoffLabel, long DriverEarnings, long Commission,
    decimal CommissionRate, string Currency, string Status, DateTime CreatedAt);

public record DriverRatingDto(int Stars, string? TripCode, DateTime RatedAt);

// ── GET /admin/drivers ────────────────────────────────────────────────────────
// Filters: kyc_status, online, vertical, vehicle_type, zone, suspended, has_cash_owed,
// docs_expiring_within_days

public record GetAdminDriversQuery(
    string Market, string? KycStatus, bool? Online, string? Vertical,
    string? VehicleType, string? Zone, bool? Suspended, bool? HasCashOwed,
    int? DocsExpiringWithinDays, string? Q, int Page, int PerPage, int MaxPerPage = 100) : IRequest<object>;

public class GetAdminDriversHandler(IApplicationDbContext db)
    : IRequestHandler<GetAdminDriversQuery, object>
{
    private const int ExpiryWarningDays = 30;

    public async Task<object> Handle(GetAdminDriversQuery req, CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        // Start from DriverProfiles. A sign-up only counts once the phone is verified.
        var profileQuery = db.DriverProfiles.Where(d => d.User.PhoneVerified);

        if (req.Online.HasValue)
            profileQuery = profileQuery.Where(d => d.IsOnline == req.Online.Value);

        if (req.Suspended == true)
            profileQuery = profileQuery.Where(d => d.User.Status == UserStatus.Suspended);

        if (!string.IsNullOrWhiteSpace(req.KycStatus) &&
            Enum.TryParse<KycStatus>(req.KycStatus.Replace("_", ""), true, out var kycStatus))
            profileQuery = profileQuery.Where(d => d.KycStatus == kycStatus);

        if (!string.IsNullOrWhiteSpace(req.Q))
        {
            var q     = req.Q.Trim();
            var phone = q.Replace(" ", "");
            var withPlate = db.Vehicles.Where(v => v.Plate.Contains(q)).Select(v => v.DriverId);
            profileQuery = profileQuery.Where(d => d.Id == q || d.UserId == q || (d.User.FirstName + " " + d.User.LastName).Contains(q) ||
                d.User.Phone.Contains(phone) || withPlate.Contains(d.Id) || withPlate.Contains(d.UserId));
        }

        // Newest first, so drivers who just signed up are on the first page.
        var profiles = await profileQuery
            .OrderByDescending(d => d.CreatedAt)
            .Select(d => new
            {
                d.Id, d.UserId, d.KycStatus, d.IsOnline, d.AcceptanceRate,
                d.CompletionRate, d.CancellationRate, d.TotalTripsCompleted,
                d.User.FirstName, d.User.LastName, d.User.Phone, d.User.Status,
                d.User.Rating, d.User.CreatedAt, d.VerticalsAllowed, d.LastLat, d.LastLng
            })
            .ToListAsync(ct);

        var driverIds = profiles.SelectMany(d => new[] { d.Id, d.UserId }).ToList();

        // Vehicle type filter
        if (!string.IsNullOrWhiteSpace(req.VehicleType) &&
            Enum.TryParse<VehicleType>(req.VehicleType, true, out var vt))
        {
            var driverIdsWithVehicle = await db.Vehicles
                .Where(v => driverIds.Contains(v.DriverId) && v.IsActive && v.Type == vt)
                .Select(v => v.DriverId).ToListAsync(ct);
            profiles = profiles.Where(d => driverIdsWithVehicle.Contains(d.Id) || driverIdsWithVehicle.Contains(d.UserId)).ToList();
            driverIds = profiles.SelectMany(d => new[] { d.Id, d.UserId }).ToList();
        }

        // Driver wallets for cash owed
        var wallets = await db.DriverWallets
            .Where(w => driverIds.Contains(w.DriverId))
            .Select(w => new { w.Id, w.DriverId, w.AvailableBalance, w.PendingCashSettlement })
            .ToListAsync(ct);
        // Whatever id a row was saved under, file it under the profile.
        var profileOf = profiles.ByEitherId(d => d.Id, d => d.UserId).ToDictionary(p => p.Key, p => p.Value.Id);
        string Key(string driverId) => profileOf.GetValueOrDefault(driverId, driverId);

        var walletMap = wallets.GroupBy(w => Key(w.DriverId)).ToDictionary(g => g.Key, g => g.First());
        var walletIds = wallets.Select(w => w.Id).ToList();
        var reportedPaid = await db.DriverWalletTransactions
            .Where(t => walletIds.Contains(t.DriverWalletId) &&
                        t.Type == CashSettlementClaims.Type && t.Status == PaymentStatus.Pending)
            .GroupBy(t => t.DriverWalletId)
            .Select(g => new { WalletId = g.Key, Amount = g.Sum(t => t.Amount) })
            .ToDictionaryAsync(g => g.WalletId, g => g.Amount, ct);

        if (req.HasCashOwed == true)
        {
            var withCash = wallets.Where(w => w.PendingCashSettlement > 0)
                .Select(w => Key(w.DriverId)).ToHashSet();
            profiles = profiles.Where(d => withCash.Contains(d.Id)).ToList();
            driverIds = profiles.SelectMany(d => new[] { d.Id, d.UserId }).ToList();
        }

        // Docs expiring filter
        Dictionary<string, int>? docsExpiringMap = null;
        if (req.DocsExpiringWithinDays.HasValue)
        {
            var cutoff = now.AddDays(req.DocsExpiringWithinDays.Value);
            var expiringDocs = await db.DriverDocuments
                .Where(d => driverIds.Contains(d.DriverId) && d.ExpiresAt.HasValue
                         && d.ExpiresAt.Value >= now && d.ExpiresAt.Value <= cutoff
                         && d.Status == OnboardingStepStatus.Approved)
                .Select(d => new { d.DriverId, d.ExpiresAt })
                .ToListAsync(ct);

            var filteredDriverIds = expiringDocs.Select(d => Key(d.DriverId)).ToHashSet();
            profiles = profiles.Where(d => filteredDriverIds.Contains(d.Id)).ToList();
            driverIds = profiles.SelectMany(d => new[] { d.Id, d.UserId }).ToList();

            docsExpiringMap = expiringDocs
                .GroupBy(d => Key(d.DriverId))
                .ToDictionary(g => g.Key, g =>
                    (int)Math.Ceiling((g.Min(d => d.ExpiresAt!.Value) - now).TotalDays));
        }

        // Lifetime earnings from completed trips
        var earnings = await db.Trips
            .Where(t => t.Market == req.Market && driverIds.Contains(t.DriverId ?? "")
                     && t.JobState == JobState.Completed)
            .GroupBy(t => t.DriverId!)
            .Select(g => new { DriverId = g.Key, Total = g.Sum(t => (long)t.DriverEarnings) })
            .ToListAsync(ct);
        var earningsMap = earnings.GroupBy(e => Key(e.DriverId)).ToDictionary(g => g.Key, g => g.Sum(e => e.Total));

        var facets = new Dictionary<string, Dictionary<string, int>>
        {
            ["kyc_status"] = profiles.GroupBy(d => d.KycStatus.ToString())
                .ToDictionary(g => g.Key.ToLower(), g => g.Count())
        };

        var perPage  = Math.Clamp(req.PerPage, 1, req.MaxPerPage);
        var total    = profiles.Count;
        var lastPage = (int)Math.Ceiling((double)total / perPage);
        var paged    = profiles.Skip((req.Page - 1) * perPage).Take(perPage).ToList();

        var pageIds = paged.SelectMany(d => new[] { d.Id, d.UserId }).ToList();
        var cars = (await db.Vehicles.Where(v => pageIds.Contains(v.DriverId) && v.IsActive)
                .Select(v => new { v.DriverId, v.Make, v.Model, v.Plate, v.Type }).ToListAsync(ct))
            .GroupBy(v => Key(v.DriverId)).ToDictionary(g => g.Key, g => g.First());
        var zones = await NearestZone.LoadAsync(db, req.Market, ct);

        // Always say which papers are about to run out, not only when asked to filter by it.
        var soon = now.AddDays(ExpiryWarningDays);
        docsExpiringMap ??= (await db.DriverDocuments
                .Where(d => pageIds.Contains(d.DriverId) && d.ExpiresAt != null && d.ExpiresAt <= soon
                         && d.Status == OnboardingStepStatus.Approved)
                .Select(d => new { d.DriverId, d.ExpiresAt }).ToListAsync(ct))
            .GroupBy(d => Key(d.DriverId))
            .ToDictionary(g => g.Key, g => (int)Math.Ceiling((g.Min(d => d.ExpiresAt!.Value) - now).TotalDays));

        var currency = await MarketMoney.CurrencyAsync(db, ct);
        var result = paged.Select(d =>
        {
            walletMap.TryGetValue(d.Id, out var wallet);
            cars.TryGetValue(d.Id, out var car);
            return new DriverRowDto(
                d.Id,
                $"{d.FirstName} {d.LastName}".Trim(),
                GetLiveOpsHandler.MaskPhone(d.Phone),
                d.KycStatus.ToString().ToLower(),
                d.IsOnline,
                d.TotalTripsCompleted,
                earningsMap.GetValueOrDefault(d.Id, 0),
                wallet?.PendingCashSettlement ?? 0,
                wallet?.AvailableBalance ?? 0,
                currency,
                d.Rating,
                docsExpiringMap.TryGetValue(d.Id, out var days) ? days : null,
                d.Status.ToString().ToLower(),
                wallet is null ? 0 : reportedPaid.GetValueOrDefault(wallet.Id),
                car is null ? null : $"{car.Make} {car.Model}".Trim(), car?.Plate, car?.Type.ToString().ToLower(),
                d.VerticalsAllowed.Select(v => v.ToString().ToLower()).ToList(),
                zones.Of(d.LastLat, d.LastLng)?.Name,
                d.AcceptanceRate, d.CompletionRate, d.CancellationRate, d.CreatedAt);
        }).ToArray();

        return AdminApiResponse.Ok(result, new AdminPagedMeta(req.Page, perPage, total, lastPage, facets));
    }
}

// ── GET /admin/drivers/{id} ───────────────────────────────────────────────────

public record GetAdminDriverDetailQuery(string DriverId) : IRequest<DriverDetailDto?>;

public class GetAdminDriverDetailHandler(IApplicationDbContext db)
    : IRequestHandler<GetAdminDriverDetailQuery, DriverDetailDto?>
{
    public async Task<DriverDetailDto?> Handle(GetAdminDriverDetailQuery req, CancellationToken ct)
    {
        var driver = await db.DriverProfiles
            .Where(d => d.Id == req.DriverId)
            .Select(d => new
            {
                DriverId = d.Id, d.KycStatus, d.IsOnline, d.VerticalsAllowed,
                d.AcceptanceRate, d.CompletionRate, d.CancellationRate, d.TotalTripsCompleted,
                UserId = d.User.Id, d.User.FirstName, d.User.LastName, d.User.Phone,
                d.User.Email, d.User.PhotoUrl, d.User.Rating, d.User.CreatedAt
            })
            .FirstOrDefaultAsync(ct);

        if (driver is null) return null;
        var ids = new[] { driver.DriverId, driver.UserId };

        var vehicle = await db.Vehicles
            .Where(v => ids.Contains(v.DriverId) && v.IsActive)
            .Select(v => new DriverVehicleDto(v.Make, v.Model, v.Year, v.Color, v.Plate, v.Type.ToString(), v.Seats))
            .FirstOrDefaultAsync(ct);

        var driverWallet = await db.DriverWallets
            .Where(w => ids.Contains(w.DriverId))
            .Select(w => new { w.AvailableBalance, w.PendingCashSettlement })
            .FirstOrDefaultAsync(ct);

        var lifetimeEarnings = await db.Trips
            .Where(t => ids.Contains(t.DriverId!) && t.JobState == JobState.Completed)
            .SumAsync(t => (long)t.DriverEarnings, ct);

        var payoutMethod = await db.PayoutMethods
            .Where(pm => ids.Contains(pm.DriverId) && pm.IsDefault)
            .Select(pm => new { pm.Method, pm.AccountNumber, pm.MobilePhone })
            .FirstOrDefaultAsync(ct);

        // Mask payout account: show last 4 only
        var payoutAccountMasked = payoutMethod?.AccountNumber is not null
            ? $"•••• {payoutMethod.AccountNumber[^Math.Min(4, payoutMethod.AccountNumber.Length)..]}"
            : payoutMethod?.MobilePhone is not null
                ? GetLiveOpsHandler.MaskPhone(payoutMethod.MobilePhone)
                : null;

        var docs = await db.DriverDocuments
            .Where(d => ids.Contains(d.DriverId))
            .Select(d => new DriverDocumentDto(d.Id, d.Type.ToString(), d.Status.ToString(), d.ExpiresAt, d.ReviewedAt))
            .ToListAsync(ct);

        return new DriverDetailDto(
            req.DriverId,
            $"{driver.FirstName} {driver.LastName}".Trim(),
            GetLiveOpsHandler.MaskPhone(driver.Phone),
            driver.Email, driver.PhotoUrl,
            driver.CreatedAt,
            driver.KycStatus.ToString().ToLower(),
            driver.IsOnline,
            vehicle,
            driver.VerticalsAllowed.Select(v => v.ToString().ToLower()),
            new DriverPerformanceDto(driver.Rating, driver.AcceptanceRate,
                driver.CompletionRate, driver.CancellationRate, driver.TotalTripsCompleted),
            new DriverMoneyDto(
                driverWallet?.AvailableBalance ?? 0,
                driverWallet?.PendingCashSettlement ?? 0,
                lifetimeEarnings, await MarketMoney.CurrencyAsync(db, ct),
                payoutAccountMasked, payoutMethod?.Method),
            docs, await TripCheckNumbers.ForDriverAsync(db, ids, ct));
    }
}

// ── GET /admin/drivers/{id}/jobs ──────────────────────────────────────────────

public record GetDriverJobsQuery(string DriverId, string Market, int Page, int PerPage)
    : IRequest<object?>;

public class GetDriverJobsHandler(IApplicationDbContext db)
    : IRequestHandler<GetDriverJobsQuery, object?>
{
    public async Task<object?> Handle(GetDriverJobsQuery req, CancellationToken ct)
    {
        var exists = await db.DriverProfiles.AnyAsync(d => d.Id == req.DriverId, ct);
        if (!exists) return null;
        var ids = await DriverKeys.BothAsync(db, req.DriverId, ct);

        var perPage  = Math.Max(1, Math.Min(100, req.PerPage));
        var total    = await db.Trips.CountAsync(t => ids.Contains(t.DriverId!), ct);
        var lastPage = (int)Math.Ceiling((double)total / perPage);

        var jobs = await db.Trips
            .Where(t => ids.Contains(t.DriverId!))
            .OrderByDescending(t => t.CreatedAt)
            .Skip((req.Page - 1) * perPage)
            .Take(perPage)
            .Select(t => new DriverJobRowDto(
                t.Id, t.Code,
                t.Vertical.ToString().ToLower(),
                t.PickupLabel, t.DropoffLabel,
                t.DriverEarnings, t.CommissionAmount, t.CommissionRate,
                t.Currency,
                GetLiveOpsHandler.ToDisplayState(t.JobState),
                t.CreatedAt))
            .ToListAsync(ct);

        return AdminApiResponse.Ok(jobs, new AdminPagedMeta(req.Page, perPage, total, lastPage));
    }
}

// ── GET /admin/drivers/{id}/ratings ───────────────────────────────────────────

public record GetDriverRatingsQuery(string DriverId, int Page, int PerPage) : IRequest<object?>;

public class GetDriverRatingsHandler(IApplicationDbContext db)
    : IRequestHandler<GetDriverRatingsQuery, object?>
{
    public async Task<object?> Handle(GetDriverRatingsQuery req, CancellationToken ct)
    {
        var exists = await db.DriverProfiles.AnyAsync(d => d.Id == req.DriverId, ct);
        if (!exists) return null;
        var ids = await DriverKeys.BothAsync(db, req.DriverId, ct);

        var perPage  = Math.Max(1, Math.Min(100, req.PerPage));
        var total    = await db.Trips.CountAsync(
            t => ids.Contains(t.DriverId!) && t.RatingByRider.HasValue, ct);
        var lastPage = (int)Math.Ceiling((double)total / perPage);

        var ratings = await db.Trips
            .Where(t => ids.Contains(t.DriverId!) && t.RatingByRider.HasValue)
            .OrderByDescending(t => t.CompletedAt)
            .Skip((req.Page - 1) * perPage)
            .Take(perPage)
            .Select(t => new DriverRatingDto(t.RatingByRider!.Value, t.Code,
                t.CompletedAt ?? t.CreatedAt))
            .ToListAsync(ct);

        return AdminApiResponse.Ok(ratings, new AdminPagedMeta(req.Page, perPage, total, lastPage));
    }
}

// ── GET /admin/drivers/export ─────────────────────────────────────────────────

public record ExportDriversQuery(GetAdminDriversQuery Filter) : IRequest<byte[]>;

public class ExportDriversHandler(IMediator mediator) : IRequestHandler<ExportDriversQuery, byte[]>
{
    public async Task<byte[]> Handle(ExportDriversQuery req, CancellationToken ct) =>
        Csv.FromList(await mediator.Send(req.Filter with { Page = 1, PerPage = Csv.MaxRows, MaxPerPage = Csv.MaxRows }, ct),
            ("Driver", "name"), ("Phone", "phone_masked"), ("Approval", "kyc_status"), ("Account", "status"), ("Online", "is_online"),
            ("Vehicle", "vehicle"), ("Plate", "plate"), ("Type", "vehicle_type"), ("Services", "verticals"), ("Zone", "zone"),
            ("Trips", "total_trips"), ("Earned", "lifetime_earnings"), ("Wallet", "wallet_balance"), ("Cash owed", "cash_owed"),
            ("Currency", "currency"), ("Rating", "rating"), ("Joined (UTC)", "joined_at"));
}
