using Izigo.Application.Features.Promotions.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Promotions.Dtos;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Promotions.Queries;

// ── GET /coupons ──────────────────────────────────────────────────────────────

public record GetCouponsQuery(string UserId) : IRequest<List<CouponDto>>;

public class GetCouponsHandler(IApplicationDbContext db)
    : IRequestHandler<GetCouponsQuery, List<CouponDto>>
{
    public async Task<List<CouponDto>> Handle(GetCouponsQuery req, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var coupons = await db.Coupons
            .Where(c => c.IsActive &&
                        (c.StartsAt == null || c.StartsAt <= now) &&
                        (c.ExpiresAt == null || c.ExpiresAt > now))
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(ct);

        coupons = await PromoUses.UsableAsync(db, coupons, req.UserId, replacesSearch: true, ct);
        return coupons.Select(c => new CouponDto(
            c.Code, c.Title, c.DiscountType, c.Value, c.MaxDiscount, c.MinOrder,
            System.Text.Json.JsonSerializer.Deserialize<string[]>(c.VerticalsJson) ?? [],
            c.FirstTripOnly, c.ExpiresAt,
            UsageLeft: c.TotalCap == 0 ? int.MaxValue : Math.Max(1, c.TotalCap - c.RedemptionCount),
            IsValid: true)).ToList();
    }
}

// ── GET /driver/incentives ────────────────────────────────────────────────────

public record GetIncentivesQuery(string DriverId) : IRequest<List<IncentiveDto>>;

public class GetIncentivesHandler(IApplicationDbContext db)
    : IRequestHandler<GetIncentivesQuery, List<IncentiveDto>>
{
    public async Task<List<IncentiveDto>> Handle(GetIncentivesQuery req, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var incentives = await db.Incentives
            .Where(i => i.IsActive &&
                        i.Audience == "driver" &&
                        (i.StartsAt == null || i.StartsAt <= now) &&
                        (i.EndsAt   == null || i.EndsAt   >  now))
            .ToListAsync(ct);

        if (incentives.Count == 0) return [];

        var walletIds = db.DriverWallets.Where(w => w.DriverId == req.DriverId).Select(w => w.Id);
        var paid = await db.DriverWalletTransactions
            .Where(t => t.Type == TripRewards.DriverBonus && walletIds.Contains(t.DriverWalletId))
            .Select(t => t.ReferenceId)
            .ToListAsync(ct);

        var list = new List<IncentiveDto>();
        foreach (var i in incentives)
        {
            // Only what can really be earned: a condition we can count, with money left.
            var isPaid = paid.Contains(i.Id);
            if (IncentiveProgress.Target(i.ConditionJson) is not { } target) continue;
            if (!isPaid && !IncentiveProgress.HasBudget(i)) continue;
            var trips = await IncentiveProgress.TripsAsync(db, i, req.DriverId, ct);
            list.Add(new IncentiveDto(
                i.Id, i.Title, i.Audience, i.Reward, i.Currency, i.ConditionJson,
                Progress: Math.Min(trips, target), Target: target,
                i.StartsAt, i.EndsAt, i.IsActive, isPaid));
        }
        return list;
    }
}
