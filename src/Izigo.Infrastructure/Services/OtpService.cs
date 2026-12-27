using Izigo.Application.Common;
using Izigo.Application.Common.Exceptions;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Izigo.Infrastructure.Services;

// Generates the OTP code and routes delivery:
//   identifier contains '@'  →  email OTP via IEmailService
//   everything else          →  SMS via ISmsService
public class OtpService(
    ISmsService sms,
    IEmailService email,
    IOptions<OtpSettings> otpOptions,
    ILogger<OtpService> logger) : IOtpService
{
    public async Task<string> GenerateAndSendAsync(
        string identifier, string purpose, CancellationToken ct = default)
    {
        var code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100_000, 1_000_000).ToString();

        try
        {
            if (identifier.Contains('@'))
                await SendByEmailAsync(identifier, code, ct);
            else
                await SendBySmsAsync(identifier, purpose, code, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (otpOptions.Value.ExposeDevCode)
            {
                logger.LogWarning(ex, "[OTP] Delivery failed to={Identifier}; continuing because ExposeDevCode is on", identifier);
                return code;
            }

            logger.LogError(ex, "[OTP] Delivery failed to={Identifier}", identifier);
            throw new SmsUnavailableException(
                "We couldn't send your verification code right now. Please try again in a moment.", ex);
        }

        return code;
    }

    // ── Delivery ──────────────────────────────────────────────────────────────

    private Task SendBySmsAsync(string phone, string purpose, string code, CancellationToken ct)
    {
        var message = BuildSmsMessage(purpose, code);
        logger.LogInformation("[OTP] Sending SMS to={Phone} purpose={Purpose}", phone, purpose);
        return sms.SendAsync(phone, message, ct);
    }

    private Task SendByEmailAsync(string emailAddr, string code, CancellationToken ct)
    {
        logger.LogInformation("[OTP] Sending email OTP to={Email}", emailAddr);
        return email.SendAsync(
            to:       emailAddr,
            toName:   emailAddr,
            subject:  "Your Zenride verification code",
            htmlBody: EmailTemplates.EmailVerification(code),
            ct:       ct);
    }

    // ── Message copy ──────────────────────────────────────────────────────────

    private static string BuildSmsMessage(string purpose, string code) =>
        purpose.ToLowerInvariant() switch
        {
            "password_reset"               => $"{code} is your Zenride password reset code. Valid 5 min. Do not share.",
            "verifyphone" or "verify_phone" => $"{code} is your Zenride phone verification code. Valid 10 min. Do not share.",
            _                              => $"{code} is your Zenride code. Valid 5 min. Do not share."
        };
}
