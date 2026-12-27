using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Realtime.Dtos;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Promotions.Helpers;

/// <summary>
/// What a finished trip earns people besides the fare: the reward for whoever
/// invited the rider, and the driver's bonuses. Runs after the trip is saved, in
/// a job that is tried again if it fails, so a reward can never stop a driver
/// from finishing. Running it twice pays once.
/// </summary>
public static class TripRewards
{
    public const string JobPrefix = "rewards:";
    public const string DriverBonus = "bonus";

    /// <summary>Queues the rewards of a completed trip, or of a completed shared-ride seat.</summary>
    public static async Task QueueAsync(IApplicationDbContext db, IJobDispatcher jobs, string tripOrBookingId, CancellationToken ct)
    {
        var job = new BackgroundJob { Type = JobPrefix + tripOrBookingId, Status = "queued" };
        db.BackgroundJobs.Add(job);
        await db.SaveChangesAsync(ct);
        jobs.Enqueue(job.Id, job.Type);
    }

    public static async Task PayAsync(
        IApplicationDbContext db, IPushService push, IRealtimeService realtime, AppSettings settings,
        string tripOrBookingId, CancellationToken ct)
    {
        var done = await db.Trips
                .Where(t => t.Id == tripOrBookingId && t.JobState == JobState.Completed)
                .Select(t => new { t.RiderId, t.DriverId, At = t.CompletedAt })
                .FirstOrDefaultAsync(ct)
            ?? await db.CoRideBookings
                .Where(b => b.Id == tripOrBookingId && b.Status == CoRideBookingStatus.Completed)
                .Select(b => new { RiderId = (string?)b.RiderId, DriverId = (string?)b.Listing.DriverId, At = b.AlightedAt })
                .FirstOrDefaultAsync(ct);
        if (done is null) return;

        if (done.RiderId is { } riderId) await PayInviterAsync(db, push, realtime, settings, riderId, ct);
        if (done.DriverId is { } driverId) await PayDriverAsync(db, push, realtime, driverId, done.At ?? DateTime.UtcNow, ct);
    }

    private static async Task PayInviterAsync(
        IApplicationDbContext db, IPushService push, IRealtimeService realtime, AppSettings settings,
        string friendId, CancellationToken ct)
    {
        var friend = await db.Users.Where(u => u.Id == friendId)
            .Select(u => new { u.FirstName, u.ReferredByUserId }).FirstOrDefaultAsync(ct);
        if (friend?.ReferredByUserId is not { } inviterId) return;

        var rules = await ReferralRules.ReadAsync(db, settings, ct);
        if (!rules.Enabled || rules.Referrer <= 0) return;

        var trips = await db.Trips.CountAsync(t => t.RiderId == friendId && t.JobState == JobState.Completed, ct)
            + await db.CoRideBookings.CountAsync(b => b.RiderId == friendId && b.Status == CoRideBookingStatus.Completed, ct);
        if (trips < rules.Trips) return;

        if (!await db.Users.AnyAsync(u => u.Id == inviterId && u.Status == UserStatus.Active, ct)) return;
        var paid = Paid(db, inviterId);
        if (await paid.AnyAsync(t => t.ReferenceId == friendId, ct)) return;
        if (rules.Cap is { } cap && (await paid.SumAsync(t => (long?)t.Amount, ct) ?? 0) + rules.Referrer > cap) return;

        var wallet = await db.Wallets.FirstOrDefaultAsync(w => w.UserId == inviterId, ct);
        if (wallet is null)
        {
            wallet = new Wallet { UserId = inviterId, Currency = await MarketMoney.CurrencyAsync(db, ct) };
            db.Wallets.Add(wallet);
        }
        wallet.Balance += rules.Referrer;
        var entry = new WalletTransaction
        {
            WalletId     = wallet.Id,
            Type         = WalletTransactionType.Bonus,
            Amount       = rules.Referrer,
            BalanceAfter = wallet.Balance,
            Title        = "Referral reward",
            Subtitle     = $"For inviting {friend.FirstName}",
            ReferenceId  = friendId,
            Status       = PaymentStatus.Succeeded,
        };
        db.WalletTransactions.Add(entry);
        await Notices.SendAsync(db, push, inviterId, "Referral reward",
            $"{rules.Referrer:N0} {wallet.Currency} is now in your wallet", "wallet.bonus", wallet.Id, null,
            NotificationGroup.Payment, ct);
        await realtime.PublishToUserAsync(inviterId, "wallet.balance_changed",
            new WalletBalanceChangedEvent(wallet.Balance, rules.Referrer, entry.Id), ct);
    }

    /// <summary>The rewards someone has been paid for the friends they invited.</summary>
    public static IQueryable<WalletTransaction> Paid(IApplicationDbContext db, string inviterId) =>
        db.WalletTransactions.Where(t =>
            t.Type == WalletTransactionType.Bonus && t.ReferenceId != null &&
            db.Wallets.Any(w => w.Id == t.WalletId && w.UserId == inviterId) &&
            db.Users.Any(u => u.Id == t.ReferenceId && u.ReferredByUserId == inviterId));

    private static async Task PayDriverAsync(
        IApplicationDbContext db, IPushService push, IRealtimeService realtime, string driverId, DateTime at, CancellationToken ct)
    {
        var running = await db.Incentives
            .Where(i => i.IsActive && i.Audience == "driver" && i.Reward > 0 &&
                        (i.StartsAt == null || i.StartsAt <= at) && (i.EndsAt == null || i.EndsAt >= at))
            .ToListAsync(ct);
        if (running.Count == 0) return;

        var profile = await db.DriverProfiles.Include(d => d.DriverWallet).FirstOrDefaultAsync(d => d.UserId == driverId, ct);
        if (profile is null) return;

        foreach (var bonus in running)
        {
            if (IncentiveProgress.Target(bonus.ConditionJson) is not { } target || !IncentiveProgress.HasBudget(bonus)) continue;
            var wallet = await DriverWallets.ForAsync(db, profile, ct);
            if (await db.DriverWalletTransactions.AnyAsync(t =>
                    t.DriverWalletId == wallet.Id && t.Type == DriverBonus && t.ReferenceId == bonus.Id, ct)) continue;
            if (await IncentiveProgress.TripsAsync(db, bonus, driverId, ct) < target) continue;

            bonus.BudgetUsed += bonus.Reward;
            wallet.AvailableBalance += bonus.Reward;
            var entry = new DriverWalletTransaction
            {
                DriverWalletId = wallet.Id,
                Type           = DriverBonus,
                Amount         = bonus.Reward,
                BalanceAfter   = wallet.AvailableBalance,
                Status         = PaymentStatus.Succeeded,
                ReferenceId    = bonus.Id,
                Reason         = bonus.Title,
            };
            db.DriverWalletTransactions.Add(entry);
            await Notices.SendAsync(db, push, driverId, "Bonus earned",
                $"{bonus.Reward:N0} {bonus.Currency} is now in your wallet", "wallet.bonus", bonus.Id, null,
                NotificationGroup.Payment, ct);
            await realtime.PublishToDriverAsync(driverId, "wallet.balance_changed",
                new WalletBalanceChangedEvent(wallet.AvailableBalance, bonus.Reward, entry.Id), ct);
        }
    }
}
