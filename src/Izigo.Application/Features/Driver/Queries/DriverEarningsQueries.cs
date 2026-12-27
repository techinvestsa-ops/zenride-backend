using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Features.Driver.Dtos;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Driver.Queries;

/// <summary>A co-ride seat the driver was paid for. Seats are bookings, not trips.</summary>
internal sealed record SeatEarning(
    string Id, string ListingId, long Earnings, long Commission, PaymentMethod PaymentMethod, DateTime CompletedAt);

internal static class DriverSeatEarnings
{
    public static IQueryable<Domain.Entities.CoRideBooking> Paid(IApplicationDbContext db, string driverId) =>
        db.CoRideBookings.Where(b => b.Listing.DriverId == driverId &&
                                     b.Status == CoRideBookingStatus.Completed &&
                                     b.DriverEarnings > 0 && b.AlightedAt != null);

    public static Task<List<SeatEarning>> SinceAsync(
        IApplicationDbContext db, string driverId, DateTime from, CancellationToken ct) =>
        Paid(db, driverId)
            .Where(b => b.AlightedAt >= from)
            .Select(b => new SeatEarning(b.Id, b.ListingId, b.DriverEarnings, b.Total - b.DriverEarnings, b.PaymentMethod, b.AlightedAt!.Value))
            .ToListAsync(ct);
}

// ── GET /driver/earnings ──────────────────────────────────────────────────────

public record GetEarningsQuery(string DriverId, string Period) : IRequest<EarningsSummaryDto>;

public class GetEarningsHandler(IApplicationDbContext db)
    : IRequestHandler<GetEarningsQuery, EarningsSummaryDto>
{
    public async Task<EarningsSummaryDto> Handle(GetEarningsQuery req, CancellationToken ct)
    {
        var today  = DateTime.UtcNow.Date;
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var (from, to) = req.Period switch
        {
            "week"         => (today.AddDays(-7), DateTime.MaxValue),
            "month"        => (today.AddDays(-30), DateTime.MaxValue),
            "current_week" => (monday, DateTime.MaxValue),
            "last_week"    => (monday.AddDays(-7), monday),
            "quarter"      => (today.AddDays(-90), DateTime.MaxValue),
            _              => (DateTime.MinValue, DateTime.MaxValue)
        };

        var trips = await db.Trips
            .Where(t => t.DriverId == req.DriverId &&
                        t.JobState == JobState.Completed &&
                        (from == DateTime.MinValue || t.CompletedAt >= from) &&
                        (to == DateTime.MaxValue || t.CompletedAt < to))
            .Select(t => new { t.Vertical, t.PaymentMethod, t.DriverEarnings, t.CommissionAmount })
            .ToListAsync(ct);

        var seats = (await DriverSeatEarnings.SinceAsync(db, req.DriverId, from, ct))
            .Where(s => s.CompletedAt < to).ToList();

        var dp = await db.DriverProfiles.FirstOrDefaultAsync(d => d.UserId == req.DriverId, ct);

        var cashTrips  = trips.Where(t => t.PaymentMethod == PaymentMethod.Cash).ToList();
        var paidInApp  = trips.Where(t => t.PaymentMethod != PaymentMethod.Cash).ToList();
        var cashSeats  = seats.Where(s => s.PaymentMethod == PaymentMethod.Cash).ToList();
        var seatsInApp = seats.Where(s => s.PaymentMethod != PaymentMethod.Cash).ToList();
        var deliveries = paidInApp.Where(t => t.Vertical == Vertical.Package).ToList();
        var rides      = paidInApp.Where(t => t.Vertical != Vertical.Package).ToList();

        return new EarningsSummaryDto(
            TotalEarnings:      trips.Sum(t => t.DriverEarnings) + seats.Sum(s => s.Earnings),
            TotalTrips:         trips.Count + seats.Select(s => s.ListingId).Distinct().Count(),
            TotalOnlineMinutes: (dp?.OnlineSecondsToday ?? 0) / 60,
            CashEarnings:       cashTrips.Sum(t => t.DriverEarnings) + cashSeats.Sum(s => s.Earnings),
            WalletEarnings:     paidInApp.Sum(t => t.DriverEarnings) + seatsInApp.Sum(s => s.Earnings),
            Currency:           await MarketMoney.CurrencyAsync(db, ct),
            Period:             req.Period,
            Commission:         trips.Sum(t => t.CommissionAmount) + seats.Sum(s => s.Commission),
            CashTripFares:      cashTrips.Sum(t => t.DriverEarnings + t.CommissionAmount),
            InAppTripFares:     paidInApp.Sum(t => t.DriverEarnings + t.CommissionAmount),
            SeatFares:          seats.Sum(s => s.Earnings + s.Commission),
            WalletRideEarnings: rides.Sum(t => t.DriverEarnings) + seatsInApp.Sum(s => s.Earnings),
            WalletRides:        rides.Count + seatsInApp.Select(s => s.ListingId).Distinct().Count(),
            WalletDeliveryEarnings: deliveries.Sum(t => t.DriverEarnings),
            WalletDeliveries:   deliveries.Count);
    }
}

// ── GET /driver/earnings/series ───────────────────────────────────────────────

public record GetEarningsSeriesQuery(string DriverId, string Granularity, int Days)
    : IRequest<EarningsSeriesDto>;

public class GetEarningsSeriesHandler(IApplicationDbContext db)
    : IRequestHandler<GetEarningsSeriesQuery, EarningsSeriesDto>
{
    public async Task<EarningsSeriesDto> Handle(GetEarningsSeriesQuery req, CancellationToken ct)
    {
        var from = DateTime.UtcNow.Date.AddDays(-req.Days);

        var trips = await db.Trips
            .Where(t => t.DriverId == req.DriverId &&
                        t.JobState == JobState.Completed &&
                        t.CompletedAt >= from)
            .Select(t => new { t.Id, CompletedAt = t.CompletedAt!.Value, t.DriverEarnings, t.CommissionAmount })
            .ToListAsync(ct);
        var seats = await DriverSeatEarnings.SinceAsync(db, req.DriverId, from, ct);

        var series = trips
            .Concat(seats.Select(s => new { Id = s.ListingId, s.CompletedAt, DriverEarnings = s.Earnings, CommissionAmount = s.Commission }))
            .GroupBy(t => t.CompletedAt.Date.ToString("yyyy-MM-dd"))
            .OrderBy(g => g.Key)
            .Select(g => new EarningsSeriesItemDto(
                Date:     g.Key,
                Earnings: g.Sum(t => t.DriverEarnings),
                Trips:    g.Select(t => t.Id).Distinct().Count(),
                Commission: g.Sum(t => t.CommissionAmount)))
            .ToArray();

        return new EarningsSeriesDto(req.Granularity, series);
    }
}

// ── GET /driver/earnings/trips ────────────────────────────────────────────────

public record GetEarningsTripsQuery(string DriverId, int Page, int PerPage)
    : IRequest<(List<EarningsTripDto> Items, int Total)>;

public class GetEarningsTripsHandler(IApplicationDbContext db)
    : IRequestHandler<GetEarningsTripsQuery, (List<EarningsTripDto>, int)>
{
    public async Task<(List<EarningsTripDto>, int)> Handle(
        GetEarningsTripsQuery req, CancellationToken ct)
    {
        var q = db.Trips.Where(t => t.DriverId == req.DriverId &&
                                    t.JobState == JobState.Completed);

        var seats = DriverSeatEarnings.Paid(db, req.DriverId);

        var total = await q.CountAsync(ct) + await seats.CountAsync(ct);

        // Two tables, one list: this page is within the newest rows of each.
        var reach = req.Page * req.PerPage;
        var trips = await q
            .OrderByDescending(t => t.CompletedAt)
            .Take(reach)
            .Select(t => new EarningsTripDto(
                t.Id, t.Code,
                t.Vertical.ToString().ToLower(),
                t.DriverEarnings,
                t.PaymentMethod.ToString().ToLower(),
                t.CompletedAt))
            .ToListAsync(ct);
        var rides = await seats
            .OrderByDescending(b => b.AlightedAt)
            .Take(reach)
            .Select(b => new EarningsTripDto(
                b.Id, "Co-ride", "co_ride",
                b.DriverEarnings,
                b.PaymentMethod.ToString().ToLower(),
                b.AlightedAt))
            .ToListAsync(ct);

        var items = trips.Concat(rides)
            .OrderByDescending(t => t.CompletedAt)
            .Skip((req.Page - 1) * req.PerPage)
            .Take(req.PerPage)
            .ToList();

        return (items, total);
    }
}

// ── GET /driver/wallet ────────────────────────────────────────────────────────

public record GetDriverWalletQuery(string DriverId) : IRequest<DriverWalletDto>;

public class GetDriverWalletHandler(IApplicationDbContext db)
    : IRequestHandler<GetDriverWalletQuery, DriverWalletDto>
{
    public async Task<DriverWalletDto> Handle(GetDriverWalletQuery req, CancellationToken ct)
    {
        var w = await DriverWalletQueryHelper.GetOrCreateDriverAsync(req.DriverId, db, ct);
        return ToDto(w);
    }

    internal static DriverWalletDto ToDto(Domain.Entities.DriverWallet w) =>
        new(w.Id, w.AvailableBalance, w.PendingCashSettlement, w.AdjustmentsTotal,
            w.Currency, w.InstantWithdrawalEnabled, w.MinWithdrawal, w.WithdrawalFee);
}

// ── GET /driver/wallet/transactions ───────────────────────────────────────────

public record GetDriverWalletTransactionsQuery(string DriverId, int Page, int PerPage)
    : IRequest<(List<DriverWalletTransactionDto> Items, int Total)>;

public class GetDriverWalletTransactionsHandler(IApplicationDbContext db)
    : IRequestHandler<GetDriverWalletTransactionsQuery, (List<DriverWalletTransactionDto>, int)>
{
    public async Task<(List<DriverWalletTransactionDto>, int)> Handle(
        GetDriverWalletTransactionsQuery req, CancellationToken ct)
    {
        var wallet = await DriverWalletQueryHelper.GetOrCreateDriverAsync(req.DriverId, db, ct);

        var q = db.DriverWalletTransactions.Where(t => t.DriverWalletId == wallet.Id);
        var total = await q.CountAsync(ct);
        var items = await q
            .OrderByDescending(t => t.CreatedAt)
            .Skip((req.Page - 1) * req.PerPage)
            .Take(req.PerPage)
            .Select(t => new DriverWalletTransactionDto(
                t.Id, t.Type, t.Amount, t.BalanceAfter,
                t.Status.ToString().ToLower(), t.ReferenceId, t.Reason, t.CreatedAt))
            .ToListAsync(ct);

        return (items, total);
    }
}

// ── GET /driver/payout-methods ────────────────────────────────────────────────

public record GetPayoutMethodsQuery(string DriverId) : IRequest<List<PayoutMethodDto>>;

public class GetPayoutMethodsHandler(IApplicationDbContext db)
    : IRequestHandler<GetPayoutMethodsQuery, List<PayoutMethodDto>>
{
    public async Task<List<PayoutMethodDto>> Handle(GetPayoutMethodsQuery req, CancellationToken ct)
        => await db.PayoutMethods
            .Where(m => m.DriverId == req.DriverId)
            .OrderByDescending(m => m.IsDefault)
            .Select(m => new PayoutMethodDto(
                m.Id, m.Method, m.AccountName, m.AccountNumber,
                m.BankCode, m.MobilePhone, m.IsDefault, m.IsVerified))
            .ToListAsync(ct);
}

// ── GET /driver/cash-settlement ───────────────────────────────────────────────

public record GetCashSettlementQuery(string DriverId) : IRequest<CashSettlementDto>;

public class GetCashSettlementHandler(IApplicationDbContext db)
    : IRequestHandler<GetCashSettlementQuery, CashSettlementDto>
{
    public async Task<CashSettlementDto> Handle(GetCashSettlementQuery req, CancellationToken ct)
    {
        var wallet = await DriverWalletQueryHelper.GetOrCreateDriverAsync(req.DriverId, db, ct);
        var cap = await MarketMoney.CashCapAsync(db, ct);

        return new CashSettlementDto(
            Outstanding: wallet.PendingCashSettlement,
            Cap:         cap,
            IsBlocked:   wallet.PendingCashSettlement >= cap,
            Currency:    wallet.Currency,
            PendingConfirmation: await CashSettlementClaims.PendingAsync(db, wallet.Id, ct));
    }
}

// ── Internal helper ───────────────────────────────────────────────────────────

internal static class DriverWalletQueryHelper
{
    public static async Task<Domain.Entities.DriverWallet> GetOrCreateDriverAsync(
        string driverId, IApplicationDbContext db, CancellationToken ct)
    {
        var w = await db.DriverWallets.FirstOrDefaultAsync(w => w.DriverId == driverId, ct);
        if (w != null) return w;
        w = new Domain.Entities.DriverWallet { DriverId = driverId, Currency = await MarketMoney.CurrencyAsync(db, ct) };
        db.DriverWallets.Add(w);
        await db.SaveChangesAsync(ct);
        return w;
    }
}
