using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Payments.Dtos;
using Izigo.Application.Features.Payments.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Payments.Commands;

// ── POST /payment-methods ─────────────────────────────────────────────────────

public record AddPaymentMethodCommand(string UserId, AddPaymentMethodRequest Request)
    : IRequest<PaymentMethodDto>;

public class AddPaymentMethodHandler(IApplicationDbContext db)
    : IRequestHandler<AddPaymentMethodCommand, PaymentMethodDto>
{
    public async Task<PaymentMethodDto> Handle(AddPaymentMethodCommand cmd, CancellationToken ct)
    {
        var req = cmd.Request;

        // Prevent duplicate mobile money numbers
        if (req.Phone != null)
        {
            var duplicate = await db.UserPaymentMethods
                .AnyAsync(m => m.UserId == cmd.UserId && m.Phone == req.Phone && m.Type == req.Type, ct);
            if (duplicate)
                throw new InvalidOperationException("CONFLICT: This payment method is already saved.");
        }

        var isFirst = !await db.UserPaymentMethods.AnyAsync(m => m.UserId == cmd.UserId, ct);

        var label = req.Type switch
        {
            "card"         => $"Card •••• {req.Last4 ?? "????"}",
            "orange_money" => $"Orange Money {req.Phone}",
            "moov_money"   => $"Moov Money {req.Phone}",
            "mtn_momo"     => $"MTN MoMo {req.Phone}",
            "wave"         => $"Wave {req.Phone}",
            _              => req.Type
        };

        var method = new UserPaymentMethod
        {
            UserId       = cmd.UserId,
            Type         = req.Type,
            Label        = label,
            Last4        = req.Last4,
            Phone        = req.Phone,
            GatewayToken = req.CardToken,
            IsDefault    = isFirst,
            IsVerified   = req.Phone != null,   // mobile money verified immediately; cards need gateway confirm
        };

        db.UserPaymentMethods.Add(method);
        await db.SaveChangesAsync(ct);

        return new PaymentMethodDto(method.Id, method.Type, method.Label, method.IsDefault, method.IsVerified);
    }
}

// ── PATCH /payment-methods/{id}/default ──────────────────────────────────────

public record SetDefaultPaymentMethodCommand(string UserId, string MethodId) : IRequest;

public class SetDefaultPaymentMethodHandler(IApplicationDbContext db)
    : IRequestHandler<SetDefaultPaymentMethodCommand>
{
    public async Task Handle(SetDefaultPaymentMethodCommand cmd, CancellationToken ct)
    {
        var methods = await db.UserPaymentMethods
            .Where(m => m.UserId == cmd.UserId)
            .ToListAsync(ct);

        var target = methods.FirstOrDefault(m => m.Id == cmd.MethodId)
            ?? throw new KeyNotFoundException("Payment method not found.");

        foreach (var m in methods) m.IsDefault = false;
        target.IsDefault = true;

        await db.SaveChangesAsync(ct);
    }
}

// ── DELETE /payment-methods/{id} ─────────────────────────────────────────────

public record DeletePaymentMethodCommand(string UserId, string MethodId) : IRequest;

public class DeletePaymentMethodHandler(IApplicationDbContext db)
    : IRequestHandler<DeletePaymentMethodCommand>
{
    public async Task Handle(DeletePaymentMethodCommand cmd, CancellationToken ct)
    {
        var method = await db.UserPaymentMethods
            .FirstOrDefaultAsync(m => m.Id == cmd.MethodId && m.UserId == cmd.UserId, ct)
            ?? throw new KeyNotFoundException("Payment method not found.");

        db.UserPaymentMethods.Remove(method);
        await db.SaveChangesAsync(ct);
    }
}

// ── POST /payments/intents ────────────────────────────────────────────────────

public record CreatePaymentIntentCommand(string UserId, CreatePaymentIntentRequest Request)
    : IRequest<PaymentIntentDto>;

public class CreatePaymentIntentHandler(IApplicationDbContext db, IPaymentGateway gateway)
    : IRequestHandler<CreatePaymentIntentCommand, PaymentIntentDto>
{
    public async Task<PaymentIntentDto> Handle(CreatePaymentIntentCommand cmd, CancellationToken ct)
    {
        var req = cmd.Request;

        // A negative amount would reverse the money flow.
        if (req.Amount <= 0)
            throw new ArgumentException("VALIDATION_ERROR: Payment amount must be greater than zero.");

        if (!Enum.TryParse<PaymentMethod>(req.Method.Replace("_", ""), true, out var method))
            throw new ArgumentException("VALIDATION_ERROR: Invalid payment method.");

        // A top-up brings money in from outside; cash or the wallet itself cannot.
        if (req.Purpose == "topup" && method is (PaymentMethod.Cash or PaymentMethod.Wallet))
            throw new ArgumentException("VALIDATION_ERROR: Top up with mobile money or a card.");

        // Idempotency: return existing intent for same key
        if (req.IdempotencyKey != null)
        {
            var existing = await db.Payments
                .FirstOrDefaultAsync(p => p.IdempotencyKey == req.IdempotencyKey &&
                                          p.UserId == cmd.UserId, ct);
            if (existing != null)
                return new PaymentIntentDto(existing.Id, existing.Status.ToString().ToLower(),
                    existing.CheckoutUrl, existing.UssdCode, existing.DeepLink, existing.OtpRequired);
        }

        var payment = new Payment
        {
            UserId          = cmd.UserId,
            Purpose         = req.Purpose,
            ReferenceId     = req.ReferenceId,
            Amount          = req.Amount,
            Currency        = req.Currency,
            Method          = method,
            Status          = Domain.Enums.PaymentStatus.Pending,
            IdempotencyKey  = req.IdempotencyKey,
            Market          = "ci",
        };

        // Set before calling out: the webhook can arrive before the call returns.
        payment.Gateway = req.Method switch
        {
            "wave"             => "wave",
            "cash" or "wallet" => "internal",
            _                  => "cinetpay"
        };

        db.Payments.Add(payment);
        await db.SaveChangesAsync(ct);

        PaymentInitResult result;
        try
        {
            result = await gateway.InitiateAsync(
                payment.Id, req.Amount, req.Currency,
                req.Method, req.Phone, returnUrl: null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Free the key, or a retry would be handed this dead payment.
            payment.Status         = Domain.Enums.PaymentStatus.Failed;
            payment.FailureReason  = ex.Message;
            payment.IdempotencyKey = null;
            await db.SaveChangesAsync(ct);
            throw;
        }

        payment.Status       = result.Status == "succeeded"
                               ? Domain.Enums.PaymentStatus.Succeeded
                               : Domain.Enums.PaymentStatus.Processing;
        payment.CheckoutUrl  = result.CheckoutUrl;
        payment.UssdCode     = result.UssdCode;
        payment.DeepLink     = result.DeepLink;
        payment.OtpRequired  = result.OtpRequired;

        await db.SaveChangesAsync(ct);

        return new PaymentIntentDto(payment.Id, result.Status,
            result.CheckoutUrl, result.UssdCode, result.DeepLink, result.OtpRequired);
    }
}

// ── POST /payments/{id}/cancel ────────────────────────────────────────────────

public record CancelPaymentCommand(string UserId, string PaymentId) : IRequest;

public class CancelPaymentHandler(IApplicationDbContext db)
    : IRequestHandler<CancelPaymentCommand>
{
    public async Task Handle(CancelPaymentCommand cmd, CancellationToken ct)
    {
        var payment = await db.Payments
            .FirstOrDefaultAsync(p => p.Id == cmd.PaymentId && p.UserId == cmd.UserId, ct)
            ?? throw new KeyNotFoundException("Payment not found.");

        if (payment.Status == Domain.Enums.PaymentStatus.Succeeded)
            throw new InvalidOperationException("CONFLICT: Cannot cancel a completed payment.");

        if (payment.Status == Domain.Enums.PaymentStatus.Cancelled)
            return;   // idempotent

        payment.Status = Domain.Enums.PaymentStatus.Cancelled;
        await db.SaveChangesAsync(ct);
    }
}

// ── POST /webhooks/{gateway} ──────────────────────────────────────────────────

public record HandleWebhookCommand(string Gateway, string RawPayload, string? Signature)
    : IRequest;

public class HandleWebhookHandler(IApplicationDbContext db, IPaymentGateway gateway)
    : IRequestHandler<HandleWebhookCommand>
{
    public async Task Handle(HandleWebhookCommand cmd, CancellationToken ct)
    {
        if (!gateway.VerifyWebhookSignature(cmd.Gateway, cmd.RawPayload, cmd.Signature))
            throw new UnauthorizedAccessException("FORBIDDEN: Invalid webhook signature.");

        var evt = await PaymentSettlement.ReadAsync(gateway, cmd.Gateway, cmd.RawPayload, ct)
            ?? throw new KeyNotFoundException("Unknown payment gateway.");

        // Gateways resend events; the same one is only handled once.
        if (await db.WebhookEvents.AnyAsync(e => e.EventId == evt.EventId && e.IsProcessed, ct))
            return;

        // Only our own payment id counts, and only for the gateway it was sent to.
        var gatewayName = cmd.Gateway.ToLowerInvariant();
        var payment = evt.PaymentRef is null
            ? null
            : await db.Payments.FirstOrDefaultAsync(p => p.Id == evt.PaymentRef && p.Gateway == gatewayName, ct);

        db.WebhookEvents.Add(new WebhookEvent
        {
            PaymentId   = payment?.Id ?? evt.PaymentRef ?? "unknown",
            Gateway     = gatewayName,
            EventId     = evt.EventId,
            EventType   = evt.EventType,
            RawPayload  = cmd.RawPayload,
            IsProcessed = true,
            ProcessedAt = DateTime.UtcNow,
        });

        if (payment != null)
            await PaymentSettlement.ApplyAsync(db, payment, evt, gatewayName, ct);

        await db.SaveChangesAsync(ct);
    }
}
