using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Izigo.Application.Common.Exceptions;
using Izigo.Application.Features.Admin.Finance.Commands;
using Izigo.Application.Features.Payments.Commands;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Persistence;
using Izigo.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Payments;

/// <summary>Real gateway class, fake network: who can credit a wallet, and how often.</summary>
public class PaymentWebhookTests
{
    private const string Secret = "wave_test_secret";

    private sealed class FakeHttp(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    private static PaymentGatewayService Gateway(string cinetPayAnswer = "{}", bool configured = true, string env = "Production")
    {
        var http = new Mock<IHttpClientFactory>();
        http.Setup(h => h.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new FakeHttp(cinetPayAnswer)));
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns(env);
        var values = configured
            ? new Dictionary<string, string?>
            {
                ["PaymentGateway:Wave:WebhookSecret"] = Secret,
                ["PaymentGateway:CinetPay:ApiKey"] = "k",
                ["PaymentGateway:CinetPay:SiteId"] = "s",
            }
            : [];
        return new PaymentGatewayService(http.Object,
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(),
            host.Object, NullLogger<PaymentGatewayService>.Instance);
    }

    private static async Task<(ApplicationDbContext Db, Payment Payment)> TopUp(string gateway)
    {
        var db = DbContextFactory.Create();
        db.Wallets.Add(new Izigo.Domain.Entities.Wallet { UserId = "u1", Balance = 0 });
        var payment = new Payment
        {
            UserId = "u1", Purpose = "topup", Amount = 5000, Gateway = gateway, Status = PaymentStatus.Processing,
        };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return (db, payment);
    }

    private static string WaveBody(string id, string amount = "5000", string status = "succeeded") =>
        $$$"""{"id":"EV_1","type":"checkout.session.completed","data":{"id":"cos-1","amount":"{{{amount}}}","checkout_status":"complete","payment_status":"{{{status}}}","client_reference":"{{{id}}}"}}""";

    private static string WaveSignature(string body, long? at = null, string secret = Secret)
    {
        var t = at ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hex = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(t + body)));
        return $"t={t},v1={hex.ToLowerInvariant()}";
    }

    private static string CinetPay(string code, string status, string amount = "5000") =>
        $$$"""{"code":"{{{code}}}","message":"x","data":{"amount":"{{{amount}}}","status":"{{{status}}}"}}""";

    [Fact]
    public async Task Wave_SignedEvent_CreditsOnce()
    {
        var (db, payment) = await TopUp("wave");
        using var _ = db;
        var body = WaveBody(payment.Id);
        var handler = new HandleWebhookHandler(db, Gateway());

        await handler.Handle(new HandleWebhookCommand("wave", body, WaveSignature(body)), default);
        await handler.Handle(new HandleWebhookCommand("wave", body, WaveSignature(body)), default);

        db.Wallets.Single().Balance.Should().Be(5000);
        payment.Status.Should().Be(PaymentStatus.Succeeded);
    }

    [Fact]
    public async Task Wave_RefusesForgedOldAndUnsignedEvents()
    {
        var (db, payment) = await TopUp("wave");
        using var _ = db;
        var body = WaveBody(payment.Id);
        var old = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();

        foreach (var signature in new[] { null, "", "t=1,v1=00", WaveSignature(body, secret: "wrong"), WaveSignature(body, old) })
        {
            var act = () => new HandleWebhookHandler(db, Gateway())
                .Handle(new HandleWebhookCommand("wave", body, signature), default);
            await act.Should().ThrowAsync<UnauthorizedAccessException>();
        }
        db.Wallets.Single().Balance.Should().Be(0);
    }

    [Fact]
    public async Task Wave_WithoutASecretConfigured_RefusesEverything()
    {
        var (db, payment) = await TopUp("wave");
        using var _ = db;
        var body = WaveBody(payment.Id);
        var act = () => new HandleWebhookHandler(db, Gateway(configured: false))
            .Handle(new HandleWebhookCommand("wave", body, WaveSignature(body)), default);
        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task Wave_PayingLessThanAsked_IsNotCredited()
    {
        var (db, payment) = await TopUp("wave");
        using var _ = db;
        var body = WaveBody(payment.Id, amount: "5");
        await new HandleWebhookHandler(db, Gateway()).Handle(new HandleWebhookCommand("wave", body, WaveSignature(body)), default);

        db.Wallets.Single().Balance.Should().Be(0);
        payment.Status.Should().Be(PaymentStatus.Failed);
    }

    [Fact]
    public async Task UnknownGateway_CannotMarkAPaymentPaid()
    {
        var (db, payment) = await TopUp("cinetpay");
        using var _ = db;
        var body = $$"""{"transaction_id":"{{payment.Id}}","status":"SUCCESS"}""";
        var act = () => new HandleWebhookHandler(db, Gateway()).Handle(new HandleWebhookCommand("anything", body, null), default);
        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        db.Wallets.Single().Balance.Should().Be(0);
    }

    [Theory]
    [InlineData("00", "ACCEPTED", PaymentStatus.Succeeded, 5000)]
    [InlineData("627", "REFUSED", PaymentStatus.Failed, 0)]
    [InlineData("623", "PENDING", PaymentStatus.Processing, 0)]
    public async Task CinetPay_BelievesTheStatusCheck_NotTheNotification(string code, string status, PaymentStatus expected, long balance)
    {
        var (db, payment) = await TopUp("cinetpay");
        using var _ = db;
        var claim = $"cpm_site_id=s&cpm_trans_id={payment.Id}&cpm_result=00&cpm_trans_status=ACCEPTED";

        await new HandleWebhookHandler(db, Gateway(CinetPay(code, status)))
            .Handle(new HandleWebhookCommand("cinetpay", claim, null), default);

        payment.Status.Should().Be(expected);
        db.Wallets.Single().Balance.Should().Be(balance);
    }

    [Fact]
    public async Task CinetPay_PendingThenAccepted_IsCredited()
    {
        var (db, payment) = await TopUp("cinetpay");
        using var _ = db;
        var body = $"cpm_trans_id={payment.Id}";
        await new HandleWebhookHandler(db, Gateway(CinetPay("623", "PENDING"))).Handle(new HandleWebhookCommand("cinetpay", body, null), default);
        await new HandleWebhookHandler(db, Gateway(CinetPay("00", "ACCEPTED"))).Handle(new HandleWebhookCommand("cinetpay", body, null), default);
        db.Wallets.Single().Balance.Should().Be(5000);
    }

    [Theory]
    [InlineData("wave")]
    [InlineData("orange_money")]
    [InlineData("card")]
    public async Task WithoutCredentials_ProductionRefusesInsteadOfFaking(string method)
    {
        var start = (string env) => Gateway(configured: false, env: env).InitiateAsync("pay_123456", 1000, "XOF", method, null, null);

        await start.Invoking(s => s("Production")).Should().ThrowAsync<PaymentUnavailableException>();
        (await start("Development")).Status.Should().NotBe("succeeded");
    }

    [Fact]
    public async Task AdminReplay_CreditsTheWallet_AndRefusesAFailedPayment()
    {
        var (db, payment) = await TopUp("wave");
        using var _ = db;
        db.WebhookEvents.Add(new WebhookEvent { PaymentId = payment.Id, Gateway = "wave", EventId = "a", RawPayload = WaveBody(payment.Id, status: "cancelled") });
        await db.SaveChangesAsync();
        var handler = new ReplayWebhookHandler(db, FakeServices.Audit(), Gateway());

        (await handler.Handle(new ReplayWebhookCommand(payment.Id, "a", "s", "S"), default)).Success.Should().BeFalse();
        db.Wallets.Single().Balance.Should().Be(0);

        db.WebhookEvents.Add(new WebhookEvent { PaymentId = payment.Id, Gateway = "wave", EventId = "b", RawPayload = WaveBody(payment.Id) });
        await db.SaveChangesAsync();
        (await handler.Handle(new ReplayWebhookCommand(payment.Id, "b", "s", "S"), default)).Success.Should().BeTrue();
        db.Wallets.Single().Balance.Should().Be(5000);
    }

    [Fact]
    public async Task Payout_BulkApproveThenMarkPaid()
    {
        using var db = DbContextFactory.Create();
        var pending = new Payout { DriverId = "d1", GrossAmount = 1000, NetAmount = 1000 };
        var done = new Payout { DriverId = "d2", GrossAmount = 1000, NetAmount = 1000, Status = PaymentStatus.Succeeded };
        db.Payouts.AddRange(pending, done);
        await db.SaveChangesAsync();

        await new BulkApprovePayoutsHandler(db, FakeServices.Audit())
            .Handle(new BulkApprovePayoutsCommand([pending.Id, done.Id], "s", "S", "ci"), default);
        pending.Status.Should().Be(PaymentStatus.Processing);
        db.BackgroundJobs.Single().Error.Should().Contain(done.Id);

        var paid = await new MarkPayoutPaidHandler(db, FakeServices.Audit())
            .Handle(new MarkPayoutPaidCommand(pending.Id, "TX-9", "s", "S", "ci"), default);
        paid.Success.Should().BeTrue();
        pending.Status.Should().Be(PaymentStatus.Succeeded);
        pending.ProviderReference.Should().Be("TX-9");
        db.PayoutAttempts.Single().Status.Should().Be(PaymentStatus.Succeeded);
    }
}
