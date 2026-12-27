using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Payments.Commands;
using Izigo.Application.Features.Payments.Dtos;
using Izigo.Application.Features.Realtime.Dtos;
using Izigo.Application.Features.Wallets.Dtos;
using Izigo.Application.Features.Wallets.Queries;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Wallets.Commands;

// ── POST /wallet/topup ────────────────────────────────────────────────────────

public record TopUpCommand(string UserId, TopUpRequest Request) : IRequest<PaymentIntentDto>;

public class TopUpHandler(IApplicationDbContext db, IMediator mediator)
    : IRequestHandler<TopUpCommand, PaymentIntentDto>
{
    public async Task<PaymentIntentDto> Handle(TopUpCommand cmd, CancellationToken ct)
    {
        var req = cmd.Request;
        var wallet = await WalletHelper.GetOrCreateAsync(cmd.UserId, db, ct);

        if (wallet.IsLocked)
            throw new InvalidOperationException("CONFLICT: Wallet is locked. Contact support.");

        if (req.Amount < wallet.MinTopup)
            throw new ArgumentException($"VALIDATION_ERROR: Minimum top-up is {wallet.MinTopup} {wallet.Currency}.");

        if (wallet.Balance + req.Amount > wallet.MaxBalance)
            throw new InvalidOperationException(
                $"CONFLICT: Top-up would exceed maximum wallet balance of {wallet.MaxBalance}.");

        return await mediator.Send(new CreatePaymentIntentCommand(cmd.UserId,
            new CreatePaymentIntentRequest(
                Purpose: "topup",
                ReferenceId: wallet.Id,
                Amount: req.Amount,
                Currency: wallet.Currency,
                Method: req.Method,
                Phone: req.Phone,
                IdempotencyKey: req.IdempotencyKey)), ct);
    }
}

// ── POST /wallet/transfer ─────────────────────────────────────────────────────

public record TransferCommand(string SenderId, TransferRequest Request) : IRequest<WalletTransactionDto>;

public class TransferHandler(IApplicationDbContext db, IRealtimeService realtime)
    : IRequestHandler<TransferCommand, WalletTransactionDto>
{
    public async Task<WalletTransactionDto> Handle(TransferCommand cmd, CancellationToken ct)
    {
        var req = cmd.Request;

        // Idempotency
        if (req.IdempotencyKey != null)
        {
            var existing = await db.WalletTransactions
                .FirstOrDefaultAsync(t => t.ReferenceId == $"transfer:{req.IdempotencyKey}", ct);
            if (existing != null)
                return new WalletTransactionDto(existing.Id, "transfer_out",
                    existing.Amount, existing.BalanceAfter, existing.Title,
                    existing.Subtitle, existing.Status.ToString().ToLower(),
                    existing.ReferenceId, existing.CreatedAt);
        }

        // A negative amount would pull money out of the recipient's wallet.
        if (req.Amount <= 0)
            throw new ArgumentException("VALIDATION_ERROR: Transfer amount must be greater than zero.");
        if (req.RecipientUserId == cmd.SenderId)
            throw new ArgumentException("VALIDATION_ERROR: You cannot transfer to yourself.");

        // Only to a real, active account: GetOrCreate would otherwise open a
        // wallet for any id and the money would be stranded there.
        var recipientActive = await db.Users.AnyAsync(
            u => u.Id == req.RecipientUserId && u.Status == Domain.Enums.UserStatus.Active, ct);
        if (!recipientActive)
            throw new KeyNotFoundException("Recipient not found.");

        var senderWallet = await WalletHelper.GetOrCreateAsync(cmd.SenderId, db, ct);
        var recipientWallet = await WalletHelper.GetOrCreateAsync(req.RecipientUserId, db, ct);
        if (recipientWallet.IsLocked)
            throw new InvalidOperationException("CONFLICT: The recipient's wallet cannot receive transfers right now.");

        if (senderWallet.IsLocked)
            throw new InvalidOperationException("CONFLICT: Your wallet is locked.");

        if (senderWallet.Balance < req.Amount)
            throw new InvalidOperationException("CONFLICT: INSUFFICIENT_BALANCE");

        if (req.Amount > 200_000)
            throw new ArgumentException("VALIDATION_ERROR: Transfer exceeds maximum limit of 200,000.");

        senderWallet.Balance -= req.Amount;
        recipientWallet.Balance += req.Amount;

        var refId = $"transfer:{req.IdempotencyKey ?? Guid.CreateVersion7().ToString("N")}";

        var recipientUser = await db.Users.FirstOrDefaultAsync(u => u.Id == req.RecipientUserId, ct);
        var recipientName = recipientUser?.FullName ?? "User";

        var outTx = new WalletTransaction
        {
            WalletId     = senderWallet.Id,
            Type         = WalletTransactionType.TransferOut,
            Amount       = -req.Amount,
            BalanceAfter = senderWallet.Balance,
            Title        = $"Transfer to {recipientName}",
            Subtitle     = req.Note,
            ReferenceId  = refId,
            Status       = PaymentStatus.Succeeded,
        };

        db.WalletTransactions.Add(outTx);
        db.WalletTransactions.Add(new WalletTransaction
        {
            WalletId     = recipientWallet.Id,
            Type         = WalletTransactionType.TransferIn,
            Amount       = req.Amount,
            BalanceAfter = recipientWallet.Balance,
            Title        = "Transfer received",
            Subtitle     = req.Note,
            ReferenceId  = refId,
            Status       = PaymentStatus.Succeeded,
        });

        var senderName = await db.Users.Where(u => u.Id == cmd.SenderId).Select(u => u.FirstName).FirstOrDefaultAsync(ct);
        await Notices.KeepAsync(db, req.RecipientUserId, "Money received",
            $"{(string.IsNullOrWhiteSpace(senderName) ? "ZenRide" : senderName)} sent you {req.Amount:N0} {recipientWallet.Currency}",
            "wallet.transfer_in", null, NotificationGroup.Payment, ct);
        await db.SaveChangesAsync(ct);

        // wallet.balance_changed → both parties' private channels
        var senderEvent = new WalletBalanceChangedEvent(senderWallet.Balance, -req.Amount, outTx.Id);
        await realtime.PublishToUserAsync(cmd.SenderId, "wallet.balance_changed", senderEvent, ct);

        return new WalletTransactionDto(outTx.Id, "transfer_out",
            outTx.Amount, outTx.BalanceAfter, outTx.Title,
            outTx.Subtitle, "succeeded", outTx.ReferenceId, outTx.CreatedAt);
    }
}

// ── POST /wallet/withdraw ─────────────────────────────────────────────────────

public record WithdrawCommand(string UserId, WithdrawRequest Request) : IRequest<WalletTransactionDto>;

public class WithdrawHandler(IApplicationDbContext db, IRealtimeService realtime)
    : IRequestHandler<WithdrawCommand, WalletTransactionDto>
{
    public async Task<WalletTransactionDto> Handle(WithdrawCommand cmd, CancellationToken ct)
    {
        var req = cmd.Request;
        var wallet = await WalletHelper.GetOrCreateAsync(cmd.UserId, db, ct);

        // A negative amount would reverse the money flow.
        if (req.Amount <= 0)
            throw new ArgumentException("VALIDATION_ERROR: Withdrawal amount must be greater than zero.");

        if (wallet.IsLocked)
            throw new InvalidOperationException("CONFLICT: Wallet is locked.");

        if (wallet.Balance < req.Amount)
            throw new InvalidOperationException("CONFLICT: INSUFFICIENT_BALANCE");

        var payMethod = await db.UserPaymentMethods
            .FirstOrDefaultAsync(m => m.Id == req.PaymentMethodId && m.UserId == cmd.UserId, ct)
            ?? throw new KeyNotFoundException("Payment method not found.");

        wallet.Balance      -= req.Amount;
        wallet.PendingOut   += req.Amount;

        var tx = new WalletTransaction
        {
            WalletId     = wallet.Id,
            Type         = WalletTransactionType.Withdrawal,
            Amount       = -req.Amount,
            BalanceAfter = wallet.Balance,
            Title        = $"Withdrawal to {payMethod.Label}",
            ReferenceId  = req.IdempotencyKey,
            Status       = PaymentStatus.Processing,   // confirmed when payout completes
        };

        db.WalletTransactions.Add(tx);

        // Nothing pays riders out automatically, so ops get a ticket in the same
        // save; without it the money left the wallet and nobody knew.
        db.SupportTickets.Add(new SupportTicket
        {
            UserId      = cmd.UserId,
            UserRole    = "rider",
            Category    = "wallet_withdrawal",
            Description = $"Pay out {req.Amount:N0} {wallet.Currency} to {payMethod.Label}. Wallet transaction {tx.Id}.",
            Reference   = $"TKT-{Guid.CreateVersion7():N}"[..12],
        });
        await db.SaveChangesAsync(ct);

        // wallet.balance_changed → rider's private channel
        await realtime.PublishToUserAsync(cmd.UserId, "wallet.balance_changed",
            new WalletBalanceChangedEvent(wallet.Balance, -req.Amount, tx.Id), ct);

        return new WalletTransactionDto(tx.Id, "withdrawal",
            tx.Amount, tx.BalanceAfter, tx.Title,
            tx.Subtitle, "processing", tx.ReferenceId, tx.CreatedAt);
    }
}
