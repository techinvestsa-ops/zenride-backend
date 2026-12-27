using Izigo.Application.Common.Helpers;
using System.Text.Json;
using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Payments.Helpers;

/// <summary>What a gateway says about one payment. <see cref="Amount"/> is null when it did not say.</summary>
public record GatewayEvent(string? PaymentRef, string EventId, string EventType, PaymentStatus Outcome, long? Amount);

/// <summary>
/// The one place a gateway's answer changes a payment and credits a wallet,
/// used by live webhooks and by an admin replaying one.
/// </summary>
public static class PaymentSettlement
{
    /// <summary>Reads a stored or incoming webhook. Null for a gateway we do not use.</summary>
    public static async Task<GatewayEvent?> ReadAsync(
        IPaymentGateway gateway, string gatewayName, string rawPayload, CancellationToken ct) =>
        gatewayName.ToLowerInvariant() switch
        {
            "wave"     => ReadWave(rawPayload),
            "cinetpay" => await ReadCinetPayAsync(gateway, rawPayload, ct),
            _          => null,
        };

    /// <summary>Applies the outcome; crediting happens once however often the event arrives.</summary>
    public static async Task ApplyAsync(
        IApplicationDbContext db, Payment payment, GatewayEvent evt, string gatewayName, CancellationToken ct)
    {
        if (payment.Status == PaymentStatus.Succeeded || evt.Outcome == PaymentStatus.Processing)
            return;

        if (evt.Outcome != PaymentStatus.Succeeded)
        {
            payment.Status        = PaymentStatus.Failed;
            payment.FailureReason = $"{gatewayName}: {evt.EventType}";
            return;
        }

        if (evt.Amount is { } paid && paid < payment.Amount)
        {
            payment.Status        = PaymentStatus.Failed;
            payment.FailureReason = $"{gatewayName}: paid {paid}, expected {payment.Amount}";
            return;
        }

        payment.Status        = PaymentStatus.Succeeded;
        payment.FailureReason = null;
        if (payment.Purpose != "topup") return;

        var wallet = await db.Wallets.FirstOrDefaultAsync(w => w.UserId == payment.UserId, ct)
            ?? throw new InvalidOperationException($"No wallet for paid top-up {payment.Id}.");
        wallet.Balance += payment.Amount;
        db.WalletTransactions.Add(new WalletTransaction
        {
            WalletId     = wallet.Id,
            Type         = WalletTransactionType.Topup,
            Amount       = payment.Amount,
            BalanceAfter = wallet.Balance,
            Title        = "Top-up",
            Subtitle     = $"via {gatewayName}",
            ReferenceId  = payment.Id,
            Status       = PaymentStatus.Succeeded,
        });
        await Notices.KeepAsync(db, payment.UserId, "Money added",
            $"{payment.Amount:N0} {wallet.Currency} is now in your wallet", "wallet.topup", null,
            NotificationGroup.Payment, ct);
    }

    // {"id":"EV_…","type":"checkout.session.completed","data":{"client_reference":…,"amount":"…",
    //  "checkout_status":"complete","payment_status":"succeeded"}}
    private static GatewayEvent ReadWave(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
        var type = Text(root, "type") ?? "unknown";

        var outcome = Text(data, "payment_status") switch
        {
            "succeeded" when Text(data, "checkout_status") is null or "complete" => PaymentStatus.Succeeded,
            "cancelled"  => PaymentStatus.Failed,
            _            => type.EndsWith("payment_failed") ? PaymentStatus.Failed : PaymentStatus.Processing,
        };
        long? amount = decimal.TryParse(Text(data, "amount"), System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var a) ? (long)a : null;
        var reference = Text(data, "client_reference");
        return new GatewayEvent(reference, Text(root, "id") ?? $"wave:{reference}:{type}", type, outcome, amount);
    }

    // CinetPay's notification only says "something changed for this transaction"
    // (form-encoded). The status is asked for, never taken from the request.
    private static async Task<GatewayEvent> ReadCinetPayAsync(
        IPaymentGateway gateway, string raw, CancellationToken ct)
    {
        string? reference;
        if (raw.TrimStart().StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(raw);
            reference = Text(doc.RootElement, "cpm_trans_id");
        }
        else
        {
            reference = raw.Split('&')
                .Select(pair => pair.Split('=', 2))
                .Where(kv => kv.Length == 2 && kv[0] == "cpm_trans_id")
                .Select(kv => Uri.UnescapeDataString(kv[1].Replace('+', ' ')))
                .FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(reference))
            throw new ArgumentException("VALIDATION_ERROR: cpm_trans_id is missing.");

        var check = await gateway.CheckCinetPayAsync(reference, ct);
        return new GatewayEvent(reference, $"cinetpay:{reference}:{check.GatewayStatus}",
            check.GatewayStatus, check.Outcome, check.Amount);
    }

    private static string? Text(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Null ? null : v.GetRawText()
            : null;
}
