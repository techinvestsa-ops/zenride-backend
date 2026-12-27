using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Izigo.Application.Common.Exceptions;
using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Izigo.Infrastructure.Services;

/// <summary>
/// Routes payments to CinetPay (mobile money + card) or Wave based on method.
/// When credentials are absent, development gets stub responses so the rest of the flow
/// still works; anywhere else the payment is refused rather than faked.
/// Swap-ready: the interface is kept minimal so an alternative gateway can replace this
/// class without touching any handler.
/// </summary>
public class PaymentGatewayService(
    IHttpClientFactory http,
    IConfiguration config,
    IHostEnvironment env,
    ILogger<PaymentGatewayService> logger) : IPaymentGateway
{
    private static readonly JsonSerializerOptions _opts =
        new(JsonSerializerDefaults.Web);

    // ── Public interface ──────────────────────────────────────────────────────

    public async Task<PaymentInitResult> InitiateAsync(
        string paymentId, long amount, string currency,
        string method, string? phone, string? returnUrl,
        CancellationToken ct = default)
    {
        return method switch
        {
            "cash" or "wallet" =>
                new PaymentInitResult(paymentId, "succeeded",
                    null, null, null, false),

            "wave" =>
                await InitiateWaveAsync(paymentId, amount, currency, ct),

            _ =>   // orange_money | moov_money | mtn_momo | card
                await InitiateCinetPayAsync(paymentId, amount, currency, method, phone, ct)
        };
    }

    public bool VerifyWebhookSignature(string gateway, string rawPayload, string? signature)
    {
        return gateway.ToLower() switch
        {
            "wave"      => VerifyWaveSignature(rawPayload, signature),
            "cinetpay"  => VerifyCinetPaySignature(rawPayload, signature),
            _           => false
        };
    }

    // ── CinetPay ─────────────────────────────────────────────────────────────

    private async Task<PaymentInitResult> InitiateCinetPayAsync(
        string paymentId, long amount, string currency,
        string method, string? phone, CancellationToken ct)
    {
        var apiKey    = config["PaymentGateway:CinetPay:ApiKey"];
        var siteId    = config["PaymentGateway:CinetPay:SiteId"];
        var notifyUrl = config["PaymentGateway:CinetPay:NotifyUrl"]
                        ?? "https://api.izigo.app/api/v1/webhooks/cinetpay";
        var returnUrl = config["PaymentGateway:CinetPay:ReturnUrl"]
                        ?? "https://app.izigo.app/payment/callback";

        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(siteId))
        {
            RefuseUnlessDevelopment("CinetPay");
            logger.LogWarning(
                "[Payment:DEV] CinetPay not configured — stub response for paymentId={Id} method={Method}",
                paymentId, method);

            return method == "card"
                ? new PaymentInitResult(paymentId, "pending",
                    CheckoutUrl: $"https://secure.cinetpay.com/payment/stub/{paymentId}",
                    null, null, false)
                : new PaymentInitResult(paymentId, "processing",
                    null, UssdCode: $"#144*4*6*{paymentId[^6..]}#", null, false);
        }

        // CinetPay uses "MOBILE_MONEY" for all mobile channels; "ALL" enables card too
        var channels = method == "card" ? "ALL" : "MOBILE_MONEY";

        var body = new
        {
            apikey         = apiKey,
            site_id        = siteId,
            transaction_id = paymentId,
            amount,
            currency,
            description    = "ZenRide payment",
            return_url     = returnUrl,
            notify_url     = notifyUrl,
            channels,
            // Pass phone for mobile money pre-fill (optional — CinetPay shows it on their page)
            customer_phone_number = phone
        };

        try
        {
            var client   = http.CreateClient("payment");
            var response = await client.PostAsJsonAsync(
                "https://api-checkout.cinetpay.com/v2/payment", body, _opts, ct);

            var raw = await response.Content.ReadAsStringAsync(ct);
            logger.LogDebug("[CinetPay] raw response: {Raw}", raw);

            using var doc  = JsonDocument.Parse(raw);
            var code       = doc.RootElement.GetProperty("code").GetString();

            if (code != "201")
            {
                var msg = doc.RootElement.TryGetProperty("message", out var m)
                    ? m.GetString() : "Unknown error";
                logger.LogError("[CinetPay] initiation failed: {Code} {Msg}", code, msg);
                throw new PaymentUnavailableException($"Payment gateway error: {msg}");
            }

            var data       = doc.RootElement.GetProperty("data");
            var paymentUrl = data.TryGetProperty("payment_url", out var u) ? u.GetString() : null;

            return method == "card"
                ? new PaymentInitResult(paymentId, "pending", paymentUrl, null, null, false)
                : new PaymentInitResult(paymentId, "processing", null, null,
                    DeepLink: paymentUrl, false);
        }
        catch (Exception ex) when (ex is not (PaymentUnavailableException or OperationCanceledException))
        {
            logger.LogError(ex, "[CinetPay] HTTP error for paymentId={Id}", paymentId);
            throw new PaymentUnavailableException("Payment gateway unreachable. Please try again.");
        }
    }

    // Nothing in a CinetPay notification proves who sent it (cpm_site_id is not a
    // secret), so it is accepted only as a prompt to ask CinetPay for the status.
    private bool VerifyCinetPaySignature(string rawPayload, string? _) =>
        !string.IsNullOrWhiteSpace(rawPayload);

    public async Task<GatewayCheckResult> CheckCinetPayAsync(string paymentId, CancellationToken ct = default)
    {
        var apiKey = config["PaymentGateway:CinetPay:ApiKey"];
        var siteId = config["PaymentGateway:CinetPay:SiteId"];
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(siteId))
            throw new PaymentUnavailableException("CinetPay is not configured.");

        try
        {
            var response = await http.CreateClient("payment").PostAsJsonAsync(
                "https://api-checkout.cinetpay.com/v2/payment/check",
                new { apikey = apiKey, site_id = siteId, transaction_id = paymentId }, _opts, ct);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));

            var code   = Text(doc.RootElement, "code");
            var data   = doc.RootElement.TryGetProperty("data", out var d) ? d : default;
            var status = Text(data, "status")?.ToUpperInvariant() ?? $"CODE_{code}";
            var outcome = status switch
            {
                "ACCEPTED" when code == "00" => PaymentStatus.Succeeded,
                "REFUSED" or "CANCELLED" or "CANCELED" => PaymentStatus.Failed,
                _ => PaymentStatus.Processing,
            };
            long? amount = decimal.TryParse(Text(data, "amount"), System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var a) ? (long)a : null;
            return new GatewayCheckResult(outcome, status, amount);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "[CinetPay] status check failed for paymentId={Id}", paymentId);
            throw new PaymentUnavailableException("Payment gateway unreachable. Please try again.", ex);
        }
    }

    private static string? Text(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()
            : null;

    private void RefuseUnlessDevelopment(string gateway)
    {
        if (env.IsDevelopment()) return;
        logger.LogError("[Payment] {Gateway} has no credentials; payment refused", gateway);
        throw new PaymentUnavailableException("This payment method is not available right now. Please choose another.");
    }

    // ── Wave ─────────────────────────────────────────────────────────────────

    private async Task<PaymentInitResult> InitiateWaveAsync(
        string paymentId, long amount, string currency, CancellationToken ct)
    {
        var apiKey     = config["PaymentGateway:Wave:ApiKey"];
        var successUrl = config["PaymentGateway:Wave:SuccessUrl"]
                         ?? "https://app.izigo.app/payment/callback?status=success";
        var errorUrl   = config["PaymentGateway:Wave:ErrorUrl"]
                         ?? "https://app.izigo.app/payment/callback?status=error";
        var webhookUrl = config["PaymentGateway:Wave:WebhookUrl"]
                         ?? "https://api.izigo.app/api/v1/webhooks/wave";

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            RefuseUnlessDevelopment("Wave");
            logger.LogWarning(
                "[Payment:DEV] Wave not configured — stub response for paymentId={Id}", paymentId);
            return new PaymentInitResult(paymentId, "processing",
                null, null, DeepLink: $"https://pay.wave.com/m/stub/{paymentId}", false);
        }

        // Wave amount is a string (decimal representation)
        var body = new
        {
            currency,
            amount           = amount.ToString(),
            success_url      = successUrl,
            error_url        = errorUrl,
            client_reference = paymentId,   // we'll use this to match the webhook
            webhook_url      = webhookUrl
        };

        try
        {
            var client = http.CreateClient("payment");
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

            var response = await client.PostAsJsonAsync(
                "https://api.wave.com/v1/checkout/sessions", body, _opts, ct);

            var raw = await response.Content.ReadAsStringAsync(ct);
            logger.LogDebug("[Wave] raw response: {Raw}", raw);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("[Wave] initiation failed: {Status} {Raw}",
                    (int)response.StatusCode, raw);
                throw new PaymentUnavailableException("Wave payment gateway error. Please try again.");
            }

            using var doc       = JsonDocument.Parse(raw);
            var launchUrl       = doc.RootElement.TryGetProperty("wave_launch_url", out var u)
                                  ? u.GetString() : null;

            return new PaymentInitResult(paymentId, "processing",
                null, null, DeepLink: launchUrl, false);
        }
        catch (Exception ex) when (ex is not (PaymentUnavailableException or OperationCanceledException))
        {
            logger.LogError(ex, "[Wave] HTTP error for paymentId={Id}", paymentId);
            throw new PaymentUnavailableException("Payment gateway unreachable. Please try again.");
        }
    }

    // Wave-Signature: t=<unix>,v1=<hex>[,v1=<hex>…] where v1 = HMAC-SHA256(secret, t + raw body).
    // Several v1 values appear while a secret is being rotated. https://docs.wave.com/webhook
    private bool VerifyWaveSignature(string rawPayload, string? signature)
    {
        var secret = config["PaymentGateway:Wave:WebhookSecret"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            logger.LogError("[Wave] PaymentGateway:Wave:WebhookSecret is not set: webhook refused");
            return false;
        }

        if (string.IsNullOrWhiteSpace(signature))
            return false;

        var parts = signature.Split(',', StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2)
            .ToList();
        var timestamp = parts.FirstOrDefault(p => p[0] == "t")?[1];
        if (!long.TryParse(timestamp, out var sentAt) ||
            Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - sentAt) > 300)
        {
            logger.LogWarning("[Wave] signature timestamp missing or too old");
            return false;
        }

        var expected = Encoding.UTF8.GetBytes(Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + rawPayload))).ToLowerInvariant());
        var ok = parts.Where(p => p[0] == "v1").Any(p =>
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(p[1].ToLowerInvariant()), expected));

        if (!ok)
            logger.LogWarning("[Wave] signature mismatch");
        return ok;
    }
}
