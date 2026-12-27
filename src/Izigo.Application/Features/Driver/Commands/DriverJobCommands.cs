using Izigo.Application.Features.Promotions.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Features.Admin.Realtime;
using Izigo.Application.Features.Driver.Dtos;
using Izigo.Application.Features.Driver.Queries;
using Izigo.Application.Features.Packages.Helpers;
using Izigo.Application.Features.Quotes.Helpers;
using Izigo.Application.Features.Realtime.Dtos;
using Izigo.Application.Features.Rides.Helpers;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Driver.Commands;

// ── POST /driver/jobs/{id}/accept ─────────────────────────────────────────────

public record AcceptJobCommand(string DriverId, string TripId) : IRequest<JobDetailDto>;

public class AcceptJobHandler(IApplicationDbContext db, IRealtimeService realtime, IPushService push)
    : IRequestHandler<AcceptJobCommand, JobDetailDto>
{
    public async Task<JobDetailDto> Handle(AcceptJobCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job offer not found.");

        if (trip.JobState != JobState.Offered)
            throw new InvalidOperationException(
                $"CONFLICT: Job is in state '{trip.JobState}' — can only accept an Offered job.");

        trip.JobState   = JobState.Accepted;
        trip.AssignedAt = DateTime.UtcNow;

        db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
        {
            TripId     = trip.Id,
            State      = JobState.Accepted,
            OccurredAt = DateTime.UtcNow,
            Actor      = "driver",
            ActorId    = cmd.DriverId,
        });

        var linkedPackage = trip.Vertical == Vertical.Package
            ? await PackageTripSync.FindByTripAsync(db, trip, ct)
            : null;
        if (linkedPackage != null)
            PackageTripSync.ApplyTripState(linkedPackage, trip);

        await db.SaveChangesAsync(ct);
        await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);

        if (trip.RiderId != null)
        {
            if (linkedPackage != null)
            {
                await PackageTripSync.PublishStatusAsync(realtime, db, linkedPackage, ct);
                await JobNotify.PushRiderAsync(db, push, trip.RiderId,
                    title: "Courier assigned",
                    body:  "A courier is on the way to pick up your package",
                    tripId: trip.Id, ct);
            }
            else
            {
                var driver       = await db.Users.FindAsync([cmd.DriverId], ct);
                var activeVehicle = await db.Vehicles
                                       .FirstOrDefaultAsync(v => v.DriverId == cmd.DriverId && v.IsActive, ct);

                await realtime.PublishToUserAsync(trip.RiderId, "ride.status_changed",
                    new RideStatusChangedEvent(
                        RideId:     trip.Id,
                        Status:     "driver_assigned",
                        Driver:     driver == null ? null : new RideStatusDriverInfo(
                            Name:        driver.FullName,
                            Plate:       activeVehicle?.Plate,
                            PhoneMasked: JobNotify.MaskPhone(driver.Phone)),
                        Eta:        null,
                        StartOtp:   null,
                        ChangedAt:  DateTime.UtcNow), ct);

                var driverName = driver?.FirstName ?? "Your driver";
                await JobNotify.PushRiderAsync(db, push, trip.RiderId,
                    title: "Driver assigned",
                    body:  $"{driverName} is on the way",
                    tripId: trip.Id, ct);
            }
        }

        return await JobDetailMapper.BuildAsync(trip, db, ct);
    }
}

// ── POST /driver/jobs/{id}/decline ────────────────────────────────────────────

public record DeclineJobCommand(string DriverId, string TripId, string? Reason) : IRequest;

public class DeclineJobHandler(IApplicationDbContext db, IJobDispatcher jobDispatcher, IRealtimeService realtime)
    : IRequestHandler<DeclineJobCommand>
{
    public async Task Handle(DeclineJobCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job offer not found.");

        if (trip.JobState != JobState.Offered)
            throw new InvalidOperationException("CONFLICT: Job is no longer in an offered state.");

        trip.JobState = JobState.Broadcasting;
        trip.DriverId = null;

        db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
        {
            TripId     = trip.Id,
            State      = JobState.RejectedByDriver,
            OccurredAt = DateTime.UtcNow,
            Actor      = "driver",
            ActorId    = cmd.DriverId,
        });
        db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
        {
            TripId     = trip.Id,
            State      = JobState.Broadcasting,
            OccurredAt = DateTime.UtcNow,
            Actor      = "system"
        });

        var dp = await db.DriverProfiles.FirstOrDefaultAsync(d => d.UserId == cmd.DriverId, ct);
        if (dp != null)
            dp.AcceptanceRate = Math.Max(0, dp.AcceptanceRate - 0.01m);

        var dispatchJob = new Domain.Entities.BackgroundJob
            { Type = $"dispatch:{trip.Id}", Status = "queued" };
        db.BackgroundJobs.Add(dispatchJob);

        await db.SaveChangesAsync(ct);
        await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);

        jobDispatcher.Enqueue(dispatchJob.Id, dispatchJob.Type);
    }
}

// ── POST /driver/jobs/{id}/arrived-pickup ─────────────────────────────────────

public record ArrivedPickupCommand(string DriverId, string TripId) : IRequest<JobDetailDto>;

public class ArrivedPickupHandler(IApplicationDbContext db, IRealtimeService realtime, IPushService push)
    : IRequestHandler<ArrivedPickupCommand, JobDetailDto>
{
    public async Task<JobDetailDto> Handle(ArrivedPickupCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job not found.");

        if (trip.JobState is not (JobState.Accepted or JobState.EnRouteToPickup))
            throw new InvalidOperationException(
                $"CONFLICT: Cannot mark arrived — job is in state '{trip.JobState}'.");

        trip.JobState  = JobState.ArrivedAtPickup;
        trip.ArrivedAt = DateTime.UtcNow;

        db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
        {
            TripId = trip.Id, State = JobState.ArrivedAtPickup,
            OccurredAt = DateTime.UtcNow, Actor = "driver", ActorId = cmd.DriverId,
        });

        await db.SaveChangesAsync(ct);
        await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);

        if (trip.RiderId != null)
        {
            var driver        = await db.Users.FindAsync([cmd.DriverId], ct);
            var activeVehicle = await db.Vehicles
                                    .FirstOrDefaultAsync(v => v.DriverId == cmd.DriverId && v.IsActive, ct);

            await realtime.PublishToUserAsync(trip.RiderId, "ride.status_changed",
                new RideStatusChangedEvent(
                    RideId:    trip.Id,
                    Status:    "driver_arrived",
                    Driver:    driver == null ? null : new RideStatusDriverInfo(
                        Name:        driver.FullName,
                        Plate:       activeVehicle?.Plate,
                        PhoneMasked: null),
                    Eta:       null,
                    StartOtp:  null,   // only the rider may show it
                    ChangedAt: DateTime.UtcNow), ct);

            // Wakes the sender's delivery screen, which then loads the pickup code.
            var package = trip.Vertical == Vertical.Package
                ? await PackageTripSync.FindByTripAsync(db, trip, ct)
                : null;
            if (package != null)
                await PackageTripSync.PublishStatusAsync(realtime, db, package, ct);

            await JobNotify.PushRiderAsync(db, push, trip.RiderId,
                title: package != null ? "Your courier has arrived" : "Driver has arrived",
                body:  package != null
                    ? "Give the courier your 4-digit pickup code with the package"
                    : "Your driver is waiting — show your 4-digit code",
                tripId: trip.Id, ct);
        }

        return await JobDetailMapper.BuildAsync(trip, db, ct);
    }
}

// ── POST /driver/jobs/{id}/start — verifies 4-digit OTP shown by rider ────────

public record StartJobCommand(string DriverId, string TripId, string Otp) : IRequest<JobDetailDto>;

public class StartJobHandler(IApplicationDbContext db, IRealtimeService realtime, IPushService push)
    : IRequestHandler<StartJobCommand, JobDetailDto>
{
    public async Task<JobDetailDto> Handle(StartJobCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job not found.");

        if (trip.JobState != JobState.ArrivedAtPickup)
            throw new InvalidOperationException(
                $"CONFLICT: Cannot start — job is in state '{trip.JobState}'.");

        var otp = (cmd.Otp ?? "").Trim();
        if (otp.Length != 4 || !otp.All(char.IsDigit))
            throw new ArgumentException(
                "Enter the 4-digit start code shown on the rider's phone.");

        if (trip.StartOtp != null &&
            !string.Equals(trip.StartOtp, otp, StringComparison.Ordinal))
            // Not a 401: the app answers that by renewing the login and sending the code again.
            throw new ArgumentException(
                "Wrong start code. Ask the rider for the 4-digit Start OTP.");

        trip.JobState  = JobState.PickedUp;
        trip.StartedAt = DateTime.UtcNow;
        var waitingFee = await WaitingFare.ApplyAsync(db, trip, trip.StartedAt.Value, ct);

        db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
        {
            TripId = trip.Id, State = JobState.PickedUp,
            OccurredAt = DateTime.UtcNow, Actor = "driver", ActorId = cmd.DriverId,
        });

        var linkedPackage = trip.Vertical == Vertical.Package
            ? await PackageTripSync.FindByTripAsync(db, trip, ct)
            : null;
        if (linkedPackage != null)
            PackageTripSync.ApplyTripState(linkedPackage, trip);

        await db.SaveChangesAsync(ct);
        await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);

        if (trip.RiderId != null)
        {
            if (linkedPackage != null)
                await PackageTripSync.PublishStatusAsync(realtime, db, linkedPackage, ct);
            else
            {
                await realtime.PublishToUserAsync(trip.RiderId, "ride.status_changed",
                    new RideStatusChangedEvent(trip.Id, "in_progress", null, null, null, DateTime.UtcNow), ct);

                var waitNote = waitingFee > 0
                    ? $" A waiting charge of {waitingFee:N0} {trip.Currency} was added after the free wait."
                    : "";
                await JobNotify.PushRiderAsync(db, push, trip.RiderId,
                    title: "Trip started",
                    body:  $"Enjoy your ride to {trip.DropoffLabel}.{waitNote}",
                    tripId: trip.Id, ct);
            }
        }

        return await JobDetailMapper.BuildAsync(trip, db, ct);
    }
}

// ── POST /driver/jobs/{id}/arrived-dropoff ────────────────────────────────────

public record ArrivedDropoffCommand(string DriverId, string TripId) : IRequest<JobDetailDto>;

public class ArrivedDropoffHandler(IApplicationDbContext db, IRealtimeService realtime, IPushService push)
    : IRequestHandler<ArrivedDropoffCommand, JobDetailDto>
{
    public async Task<JobDetailDto> Handle(ArrivedDropoffCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job not found.");

        if (trip.JobState is not (JobState.PickedUp or JobState.EnRouteToDropoff))
            throw new InvalidOperationException(
                $"CONFLICT: Cannot mark arrived at dropoff — job is in state '{trip.JobState}'.");

        trip.JobState = JobState.ArrivedAtDropoff;

        db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
        {
            TripId = trip.Id, State = JobState.ArrivedAtDropoff,
            OccurredAt = DateTime.UtcNow, Actor = "driver", ActorId = cmd.DriverId,
        });

        await db.SaveChangesAsync(ct);
        await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);

        // Tell the rider they have arrived and what to pay; until now nothing was
        // sent, and the status still read in_progress.
        if (trip.RiderId != null && trip.Vertical == Vertical.Ride)
        {
            await realtime.PublishToUserAsync(trip.RiderId, "ride.status_changed",
                new RideStatusChangedEvent(trip.Id, "arrived_at_dropoff", null, null, null, DateTime.UtcNow), ct);

            var amount = $"{trip.FareGross + trip.FareWaiting + trip.FareServiceFee - trip.FareDiscount:N0} {trip.Currency}";
            await JobNotify.PushRiderAsync(db, push, trip.RiderId,
                title: "You've arrived",
                body:  trip.PaymentMethod == PaymentMethod.Cash
                    ? $"Please pay {amount} in cash to your driver."
                    : $"{amount} will be paid with {System.Text.RegularExpressions.Regex.Replace(trip.PaymentMethod.ToString(), "(\\B[A-Z])", " $1")}.",
                tripId: trip.Id, ct);
        }

        return await JobDetailMapper.BuildAsync(trip, db, ct);
    }
}

// ── POST /driver/jobs/{id}/stops/{index}/arrived ─────────────────────────────

public record ArrivedAtStopCommand(string DriverId, string TripId, int Index) : IRequest<JobDetailDto>;

public class ArrivedAtStopHandler(IApplicationDbContext db, IRealtimeService realtime)
    : IRequestHandler<ArrivedAtStopCommand, JobDetailDto>
{
    public async Task<JobDetailDto> Handle(ArrivedAtStopCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job not found.");

        if (trip.JobState is not (JobState.PickedUp or JobState.EnRouteToDropoff))
            throw new InvalidOperationException("CONFLICT: Stops are reached after the passenger is on board.");

        var stops = TripStops.Read(trip.StopsJson);
        if (cmd.Index < 0 || cmd.Index >= stops.Count)
            throw new KeyNotFoundException("Stop not found.");

        // Idempotent: a second tap (or a retry on a bad connection) changes nothing.
        if (stops[cmd.Index].ArrivedAt is null)
        {
            stops[cmd.Index] = stops[cmd.Index] with { ArrivedAt = DateTime.UtcNow };
            trip.StopsJson = TripStops.Write(stops);
            await db.SaveChangesAsync(ct);

            await realtime.PublishToTripAsync(trip.Id, "ride.stop_reached", new
            {
                trip_id = trip.Id,
                index   = cmd.Index,
                label   = stops[cmd.Index].Label,
            }, ct);
        }

        return await JobDetailMapper.BuildAsync(trip, db, ct);
    }
}

// ── POST /driver/jobs/{id}/complete — triggers billing ───────────────────────

public record CompleteJobCommand(string DriverId, string TripId) : IRequest<JobDetailDto>;

public class CompleteJobHandler(
    IApplicationDbContext db,
    IRealtimeService realtime,
    IPushService push,
    IJobDispatcher jobDispatcher) : IRequestHandler<CompleteJobCommand, JobDetailDto>
{
    public async Task<JobDetailDto> Handle(CompleteJobCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job not found.");

        if (trip.JobState != JobState.ArrivedAtDropoff)
            throw new InvalidOperationException(
                $"CONFLICT: Cannot complete — job is in state '{trip.JobState}'.");

        if (trip.Vertical == Vertical.Package &&
            await PackageTripSync.FindByTripAsync(db, trip, ct) is { Status: not PackageStatus.Delivered })
            throw new InvalidOperationException(
                "CONFLICT: Confirm the delivery with the recipient's code or a photo first.");

        var commission = await db.CommissionConfigs
            .Where(c => c.Market == trip.Market && c.EffectiveFrom <= DateTime.UtcNow)
            .OrderByDescending(c => c.EffectiveFrom)
            .FirstOrDefaultAsync(ct);

        if (trip.ArrivedAt is not null && trip.StartedAt is not null)
            await WaitingFare.ApplyAsync(db, trip, trip.StartedAt.Value, ct);

        var commissionRate  = commission?.CommissionRate ?? 0.25m;
        var paidByRider     = DriverShare.RiderPays(trip);
        var (commissionAmt, driverEarnings) = DriverShare.Split(trip, commissionRate);

        trip.JobState         = JobState.Completed;
        trip.CompletedAt      = DateTime.UtcNow;
        trip.FareIsFinal      = true;
        trip.CommissionRate   = commissionRate;
        trip.CommissionAmount = commissionAmt;
        trip.DriverEarnings   = driverEarnings;

        if (trip.PaymentMethod == PaymentMethod.Cash)
            trip.CashCollected = paidByRider;

        // Debit rider wallet when payment method is Wallet
        if (trip.PaymentMethod == PaymentMethod.Wallet && trip.RiderId != null)
        {
            var riderWallet = await db.Wallets
                .FirstOrDefaultAsync(w => w.UserId == trip.RiderId, ct);
            if (riderWallet != null)
            {
                riderWallet.Balance -= paidByRider;
                db.WalletTransactions.Add(new Domain.Entities.WalletTransaction
                {
                    WalletId     = riderWallet.Id,
                    Type         = Domain.Enums.WalletTransactionType.Trip,
                    Amount       = paidByRider,
                    BalanceAfter = riderWallet.Balance,
                    Title        = $"Trip to {trip.DropoffLabel}",
                    Subtitle     = trip.Code,
                    ReferenceId  = trip.Id,
                    Status       = Domain.Enums.PaymentStatus.Succeeded,
                });
            }
        }

        db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
        {
            TripId = trip.Id, State = JobState.Completed,
            OccurredAt = DateTime.UtcNow, Actor = "driver", ActorId = cmd.DriverId,
        });

        var dp = await db.DriverProfiles
            .Include(d => d.DriverWallet)
            .FirstOrDefaultAsync(d => d.UserId == cmd.DriverId, ct);

        long walletBalanceAfter = 0;
        string? walletTxnId    = null;

        if (dp != null)
        {
            dp.TotalTripsCompleted++;
            dp.CompletionRate = Math.Min(1m, dp.CompletionRate + 0.001m);

            await DriverWallets.ForAsync(db, dp, ct);
            if (dp.DriverWallet != null)
            {
                if (trip.PaymentMethod != PaymentMethod.Cash)
                {
                    dp.DriverWallet.AvailableBalance += driverEarnings;
                    walletBalanceAfter = dp.DriverWallet.AvailableBalance;

                    var txn = new Domain.Entities.DriverWalletTransaction
                    {
                        DriverWalletId = dp.DriverWallet.Id,
                        Type           = "trip_earning",
                        Amount         = driverEarnings,
                        BalanceAfter   = dp.DriverWallet.AvailableBalance,
                        Status         = Domain.Enums.PaymentStatus.Succeeded,
                        ReferenceId    = trip.Id,
                        Reason         = $"Trip {trip.Code} — {trip.Vertical}",
                    };
                    db.DriverWalletTransactions.Add(txn);
                    walletTxnId = txn.Id;
                }
                else
                {
                    // The driver holds the cash and keeps their earnings. A promo comes out of
                    // the commission they owe; one bigger than the commission is paid to them.
                    var toRemit = paidByRider - driverEarnings;
                    trip.CashToRemit  = Math.Max(0, toRemit);
                    trip.WalletCredit = Math.Max(0, -toRemit);
                    dp.DriverWallet.PendingCashSettlement += trip.CashToRemit;
                    if (trip.WalletCredit > 0)
                    {
                        dp.DriverWallet.AvailableBalance += trip.WalletCredit;
                        db.DriverWalletTransactions.Add(new Domain.Entities.DriverWalletTransaction
                        {
                            DriverWalletId = dp.DriverWallet.Id,
                            Type           = "promo_credit",
                            Amount         = trip.WalletCredit,
                            BalanceAfter   = dp.DriverWallet.AvailableBalance,
                            Status         = Domain.Enums.PaymentStatus.Succeeded,
                            ReferenceId    = trip.Id,
                            Reason         = $"Promo paid by ZenRide — trip {trip.Code}",
                        });
                    }

                    var txn = new Domain.Entities.DriverWalletTransaction
                    {
                        DriverWalletId = dp.DriverWallet.Id,
                        Type           = "cash_trip",
                        Amount         = paidByRider,
                        BalanceAfter   = dp.DriverWallet.AvailableBalance,
                        Status         = Domain.Enums.PaymentStatus.Succeeded,
                        ReferenceId    = trip.Id,
                        Reason         = $"Cash trip {trip.Code} — commission {trip.CashToRemit} owed",
                    };
                    db.DriverWalletTransactions.Add(txn);
                    walletTxnId = txn.Id;
                    walletBalanceAfter = dp.DriverWallet.AvailableBalance;
                }
            }
        }

        await db.SaveChangesAsync(ct);
        await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);
        await AdminRealtimeNotify.JobCompletedAsync(realtime, trip, ct);
        await TripRewards.QueueAsync(db, jobDispatcher, trip.Id, ct);

        if (trip.RiderId != null)
        {
            await realtime.PublishToUserAsync(trip.RiderId, "ride.status_changed",
                new RideStatusChangedEvent(trip.Id, "completed", null, null, null, DateTime.UtcNow), ct);

            await JobNotify.PushRiderAsync(db, push, trip.RiderId,
                title: "Trip completed",
                body:  "Thank you for riding with ZenRide",
                tripId: trip.Id, ct);
        }

        if (walletTxnId != null)
            await realtime.PublishToDriverAsync(cmd.DriverId, "wallet.balance_changed",
                new WalletBalanceChangedEvent(walletBalanceAfter, driverEarnings, walletTxnId), ct);

        return await JobDetailMapper.BuildAsync(trip, db, ct);
    }
}

// ── POST /driver/jobs/{id}/cancel ────────────────────────────────────────────

public record CancelJobCommand(string DriverId, string TripId, string? Reason) : IRequest;

public class CancelJobHandler(IApplicationDbContext db, IRealtimeService realtime, IPushService push,
    IJobDispatcher jobDispatcher)
    : IRequestHandler<CancelJobCommand>
{
    public async Task Handle(CancelJobCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job not found.");

        if (RideProjector.IsTerminal(trip.JobState))
            throw new InvalidOperationException("CONFLICT: Job is already in a terminal state.");

        // On the way to pickup the rider still needs a ride: search again for them
        // rather than making them book from scratch. After arrival a cancel usually
        // means the rider never came, so that one ends the trip.
        if (trip.Vertical == Vertical.Ride && trip.RiderId != null &&
            trip.JobState is (JobState.Accepted or JobState.EnRouteToPickup))
        {
            await FindAnotherDriverAsync(trip, cmd, ct);
            return;
        }

        trip.JobState               = JobState.CancelledByDriver;
        trip.CancellationReasonCode = cmd.Reason;
        trip.CancelledAt            = DateTime.UtcNow;

        var dp = await db.DriverProfiles
            .FirstOrDefaultAsync(d => d.UserId == cmd.DriverId, ct);
        if (dp != null)
            dp.CancellationRate = Math.Min(1m, dp.CancellationRate + 0.01m);

        var linkedPackage = trip.Vertical == Vertical.Package
            ? await PackageTripSync.FindByTripAsync(db, trip, ct)
            : null;
        if (linkedPackage != null)
            PackageTripSync.ApplyTripState(linkedPackage, trip);

        await db.SaveChangesAsync(ct);
        await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);

        if (trip.RiderId != null)
        {
            if (linkedPackage != null)
            {
                await PackageTripSync.PublishStatusAsync(realtime, db, linkedPackage, ct);
                await JobNotify.PushRiderAsync(db, push, trip.RiderId,
                    title: "Delivery cancelled",
                    body:  "The courier cancelled — please try again",
                    tripId: trip.Id, ct);
            }
            else
            {
                await realtime.PublishToUserAsync(trip.RiderId, "ride.status_changed",
                    new RideStatusChangedEvent(trip.Id, "cancelled", null, null, null, DateTime.UtcNow), ct);

                await JobNotify.PushRiderAsync(db, push, trip.RiderId,
                    title: "Trip cancelled",
                    body:  "Your driver ended the trip. Contact support if you need help.",
                    tripId: trip.Id, ct);
            }
        }
    }

    private async Task FindAnotherDriverAsync(Domain.Entities.Trip trip, CancelJobCommand cmd, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        trip.JobState    = JobState.Broadcasting;
        trip.DriverId    = null;
        trip.AssignedAt  = null;
        trip.ArrivedAt   = null;
        trip.FareWaiting = 0;

        // RejectedByDriver keeps dispatch from offering the trip to them again.
        db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
        {
            TripId = trip.Id, State = JobState.RejectedByDriver,
            OccurredAt = now, Actor = "driver", ActorId = cmd.DriverId,
        });
        db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
        {
            TripId = trip.Id, State = JobState.Broadcasting, OccurredAt = now, Actor = "system",
        });

        var dp = await db.DriverProfiles.FirstOrDefaultAsync(d => d.UserId == cmd.DriverId, ct);
        if (dp != null)
            dp.CancellationRate = Math.Min(1m, dp.CancellationRate + 0.01m);

        var dispatchJob = new Domain.Entities.BackgroundJob { Type = $"dispatch:{trip.Id}", Status = "queued" };
        db.BackgroundJobs.Add(dispatchJob);
        await db.SaveChangesAsync(ct);
        jobDispatcher.Enqueue(dispatchJob.Id, dispatchJob.Type);

        await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);
        await realtime.PublishToUserAsync(trip.RiderId!, "ride.status_changed",
            new RideStatusChangedEvent(trip.Id, "searching", null, null, null, now), ct);
        await JobNotify.PushRiderAsync(db, push, trip.RiderId!,
            title: "Your driver cancelled",
            body:  "We're finding you another driver now",
            tripId: trip.Id, ct);
    }
}

// ── POST /driver/jobs/{id}/rate-customer ─────────────────────────────────────

public record RateCustomerCommand(
    string DriverId, string TripId, int Stars, string? Comment) : IRequest;

public class RateCustomerHandler(IApplicationDbContext db)
    : IRequestHandler<RateCustomerCommand>
{
    public async Task Handle(RateCustomerCommand cmd, CancellationToken ct)
    {
        if (cmd.Stars is < 1 or > 5)
            throw new ArgumentException("VALIDATION_ERROR: Stars must be 1–5.");

        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job not found.");

        if (trip.JobState != JobState.Completed)
            throw new InvalidOperationException("CONFLICT: Can only rate after job is completed.");

        if (trip.RatingByDriver.HasValue)
            throw new InvalidOperationException("CONFLICT: Customer already rated for this trip.");

        trip.RatingByDriver = cmd.Stars;

        var rider = await db.Users.FirstOrDefaultAsync(u => u.Id == trip.RiderId, ct);
        if (rider != null)
        {
            var total = rider.TotalRatings;
            rider.Rating = ((rider.Rating * total) + cmd.Stars) / (total + 1);
            rider.TotalRatings++;
        }

        await db.SaveChangesAsync(ct);
    }
}

// ── POST /driver/jobs/{id}/waiting ───────────────────────────────────────────
// Calculates accrued waiting fee from arrival time using FareRule.WaitingPerMin.

public record StartWaitingCommand(string DriverId, string TripId)
    : IRequest<Dtos.WaitingFeeDto>;

public class StartWaitingHandler(IApplicationDbContext db)
    : IRequestHandler<StartWaitingCommand, Dtos.WaitingFeeDto>
{
    public async Task<Dtos.WaitingFeeDto> Handle(StartWaitingCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job not found.");

        if (trip.JobState != JobState.ArrivedAtPickup)
            throw new InvalidOperationException(
                "CONFLICT: Waiting timer only applies when at pickup.");

        var arrivedAt = WaitingFare.StartsAt(trip.ArrivedAt, trip.ScheduledAt) ?? DateTime.UtcNow;
        var waitingSeconds = (int)Math.Max(0, (DateTime.UtcNow - arrivedAt).TotalSeconds);
        var accruedFee = await WaitingFare.ApplyAsync(db, trip, DateTime.UtcNow, ct);

        db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
        {
            TripId     = trip.Id,
            State      = trip.JobState,
            OccurredAt = DateTime.UtcNow,
            Actor      = "driver",
            ActorId    = cmd.DriverId
        });

        await db.SaveChangesAsync(ct);

        return new Dtos.WaitingFeeDto(accruedFee, trip.Currency, waitingSeconds);
    }
}

// ── POST /driver/jobs/{id}/en-route ──────────────────────────────────────────
// Accepted → EnRouteToPickup  (driver starts navigation to pickup)
// PickedUp  → EnRouteToDropoff (driver starts navigation to dropoff)

public record EnRouteCommand(string DriverId, string TripId) : IRequest<JobDetailDto>;

public class EnRouteHandler(IApplicationDbContext db, IRealtimeService realtime, IPushService push)
    : IRequestHandler<EnRouteCommand, JobDetailDto>
{
    public async Task<JobDetailDto> Handle(EnRouteCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId && t.DriverId == cmd.DriverId, ct)
            ?? throw new KeyNotFoundException("Job not found.");

        if (trip.JobState == JobState.Accepted)
        {
            trip.JobState = JobState.EnRouteToPickup;
            db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
            {
                TripId = trip.Id, State = JobState.EnRouteToPickup,
                OccurredAt = DateTime.UtcNow, Actor = "driver", ActorId = cmd.DriverId,
            });
            await db.SaveChangesAsync(ct);
            await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);

            // Notify rider: driver is on the way (driver_arriving)
            if (trip.RiderId != null)
            {
                var driver        = await db.Users.FindAsync([cmd.DriverId], ct);
                var activeVehicle = await db.Vehicles
                    .FirstOrDefaultAsync(v => v.DriverId == cmd.DriverId && v.IsActive, ct);

                await realtime.PublishToUserAsync(trip.RiderId, "ride.status_changed",
                    new RideStatusChangedEvent(
                        trip.Id, "driver_arriving",
                        driver == null ? null : new RideStatusDriverInfo(
                            driver.FullName, activeVehicle?.Plate,
                            JobNotify.MaskPhone(driver.Phone)),
                        null, null, DateTime.UtcNow), ct);

                await JobNotify.PushRiderAsync(db, push, trip.RiderId,
                    title: "Driver is on the way",
                    body:  "Your driver is heading to your pickup point",
                    tripId: trip.Id, ct);
            }
        }
        else if (trip.JobState == JobState.PickedUp)
        {
            trip.JobState = JobState.EnRouteToDropoff;
            db.TripStateHistories.Add(new Domain.Entities.TripStateHistory
            {
                TripId = trip.Id, State = JobState.EnRouteToDropoff,
                OccurredAt = DateTime.UtcNow, Actor = "driver", ActorId = cmd.DriverId,
            });

            var linkedPackage = trip.Vertical == Vertical.Package
                ? await PackageTripSync.FindByTripAsync(db, trip, ct)
                : null;
            if (linkedPackage != null)
            {
                PackageTripSync.ApplyTripState(linkedPackage, trip);
                await db.SaveChangesAsync(ct);
                await PackageTripSync.PublishStatusAsync(realtime, db, linkedPackage, ct);
                await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);
            }
            else
            {
                await db.SaveChangesAsync(ct);
                await AdminRealtimeNotify.JobStateChangedAsync(realtime, trip, ct);
            }
            // Rider is in the car — no notification needed for rides
        }
        else
        {
            throw new InvalidOperationException(
                $"CONFLICT: Cannot mark en-route from state '{trip.JobState}'. " +
                "Expected Accepted or PickedUp.");
        }

        return await JobDetailMapper.BuildAsync(trip, db, ct);
    }
}

// ── File-level helpers ────────────────────────────────────────────────────────

file static class JobNotify
{
    public static async Task PushRiderAsync(
        IApplicationDbContext db, IPushService push,
        string riderId, string title, string body, string tripId,
        CancellationToken ct)
    {
        // Deliveries run on trips too, but the sender opens the package.
        var trip = await db.Trips.FirstOrDefaultAsync(t => t.Id == tripId, ct);
        var package = trip?.Vertical == Vertical.Package
            ? await Packages.Helpers.PackageTripSync.FindByTripAsync(db, trip, ct)
            : null;

        await Notices.SendAsync(db, push, riderId, title, body,
            type:     package == null ? "ride.status_changed" : "package.status_changed",
            entityId: package?.Id ?? tripId,
            deepLink: package == null ? $"izigo://ride/{tripId}" : $"izigo://package/{package.Id}",
            NotificationGroup.Trip, ct);
    }

    public static string? MaskPhone(string? phone)
    {
        if (phone == null || phone.Length < 6) return null;
        return phone[..4] + " •• •• " + phone[^2..];
    }
}
