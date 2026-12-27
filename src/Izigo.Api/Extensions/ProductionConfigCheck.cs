
namespace Izigo.Api.Extensions;

/// <summary>
/// Says at startup what is missing for real users, instead of leaving it to be
/// found as failed logins, payments or pushes. Never prints a value.
/// </summary>
public static class ProductionConfigCheck
{
    public static void Log(IConfiguration config)
    {
        foreach (var problem in Problems(config))
            Serilog.Log.Error("[Config] {Problem}", problem);
    }

    public static IEnumerable<string> Problems(IConfiguration config)
    {
        // The values in appsettings.json are in the repository, so they are not secrets.
        var committed = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .Build();

        if (Missing("Jwt:Secret") || config["Jwt:Secret"] == committed["Jwt:Secret"])
            yield return "Jwt:Secret is the one in the repository: anyone who has seen it can sign in as any user or admin. Set Jwt__Secret to a new random value of 32+ characters.";
        if (Missing("Seed:SuperAdminPassword") || config["Seed:SuperAdminPassword"] == committed["Seed:SuperAdminPassword"])
            yield return "Seed:SuperAdminPassword is the one in the repository. Set Seed__SuperAdminPassword before the first start, and change the admin password if it was already used.";
        if (Missing("Sms:ApiKey"))
            yield return "Sms:ApiKey is not set: login codes are not sent.";
        if (Missing("Fcm:ProjectId") || Missing("Fcm:ServiceAccountJson"))
            yield return "Fcm is not set: no push notifications are sent.";
        if (Missing("GoogleMaps:ApiKey") || config["GoogleMaps:ApiKey"] == committed["GoogleMaps:ApiKey"])
            yield return "GoogleMaps:ApiKey is missing or the one in the repository. Set GoogleMaps__ApiKey to a new server key.";
        if (Missing("GoogleMaps:WebKey"))
            yield return "GoogleMaps:WebKey is not set: the shared trip page shows a simple drawn map. Create a key limited to the website and the Maps JavaScript API.";
        if (Missing("PaymentGateway:CinetPay:ApiKey") || Missing("PaymentGateway:CinetPay:SiteId"))
            yield return "CinetPay is not set: mobile money and card top-ups are refused.";
        if (Missing("PaymentGateway:Wave:ApiKey") || Missing("PaymentGateway:Wave:WebhookSecret"))
            yield return "Wave is not set: Wave top-ups are refused or never confirmed.";
        if (config.GetValue<bool>("Otp:ExposeDevCode"))
            yield return "Otp:ExposeDevCode is on: login codes are returned to whoever asks for them.";

        bool Missing(string key) => string.IsNullOrWhiteSpace(config[key]);
    }
}
