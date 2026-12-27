using FluentAssertions;
using Izigo.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Izigo.Application.Tests.Infrastructure;

public class LocalFileStorageServiceTests : IDisposable
{
    private IConfiguration _config = null!;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "izigo-storage-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private LocalFileStorageService Build(string? baseUrl = null, HttpContext? context = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:LocalPath"] = _root,
                ["Storage:BaseUrl"]   = baseUrl ?? "http://localhost:5000/uploads",
                ["Jwt:Secret"]        = "test-secret",
            })
            .Build();
        _config = config;
        return new LocalFileStorageService(config,
            new HttpContextAccessor { HttpContext = context },
            NullLogger<LocalFileStorageService>.Instance);
    }

    private static HttpContext Request(string host, string scheme = "http", string? forwardedProto = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = scheme;
        ctx.Request.Host = new HostString(host);
        if (forwardedProto is not null) ctx.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
        return ctx;
    }

    [Fact]
    public void ResolveRoot_TreatsAnEmptyLocalPathAsUnset()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:LocalPath"] = "" })
            .Build();

        LocalFileStorageService.ResolveRoot(config).Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Upload_WritesUnderTheRootThatIsServed_AndReturnsAnUploadsPath()
    {
        var url = await Build().UploadAsync(new MemoryStream([1, 2, 3]), "kyc/u1/a.jpg", "image/jpeg");

        url.Should().Be("/uploads/kyc/u1/a.jpg");
        File.Exists(Path.Combine(_root, "kyc", "u1", "a.jpg")).Should().BeTrue();
    }

    [Theory]
    [InlineData("kyc/u1/a.jpg")]
    [InlineData("/uploads/kyc/u1/a.jpg")]
    [InlineData("http://localhost:5000/uploads/kyc/u1/a.jpg")]
    [InlineData("https://old-host.example/uploads/kyc/u1/a.jpg")]
    public void GetSignedUrl_BuildsOneAbsoluteUrlOnTheApiHost(string stored)
    {
        var storage = Build(context: Request("api.example", forwardedProto: "https"));

        storage.GetSignedUrl(stored).Should().StartWith("https://api.example/uploads/kyc/u1/a.jpg?exp=");
    }

    [Fact]
    public void GetSignedUrl_UsesAConfiguredPublicBaseUrl()
    {
        var storage = Build(baseUrl: "https://cdn.example/files", context: Request("api.example"));

        storage.GetSignedUrl("https://cdn.example/files/kyc/u1/a.jpg").Should().Be("https://cdn.example/files/kyc/u1/a.jpg");
        storage.GetSignedUrl("/uploads/kyc/u1/a.jpg").Should().Be("https://cdn.example/files/kyc/u1/a.jpg");
    }

    [Fact]
    public void GetSignedUrl_FallsBackToARelativePathOutsideARequest()
    {
        Build().GetSignedUrl("/uploads/kyc/u1/a.jpg").Should().StartWith("/uploads/kyc/u1/a.jpg?exp=");
    }

    private bool Serve(string url)
    {
        var uri = new Uri(new Uri("https://api.example"), url);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        return LocalFileStorageService.MayServe(_config, uri.AbsolutePath["/uploads/".Length..],
            query.TryGetValue("exp", out var e) ? e.ToString() : null,
            query.TryGetValue("sig", out var s) ? s.ToString() : null);
    }

    [Fact]
    public void IdDocuments_OpenOnlyWithAValidUnexpiredLink()
    {
        var storage = Build();
        var link = storage.GetSignedUrl("kyc/u1/a.jpg");

        Serve(link).Should().BeTrue();
        Serve("/uploads/kyc/u1/a.jpg").Should().BeFalse();
        Serve(link.Replace("u1", "u2")).Should().BeFalse();
        Serve(storage.GetSignedUrl("kyc/u1/a.jpg", expiryMinutes: -1)).Should().BeFalse();
        Serve("/uploads/reports/daily.csv").Should().BeFalse();
        Serve("/uploads/avatars/u1/me.jpg").Should().BeTrue();
        // A signed link the app sends back is recognised and signed afresh.
        Serve(storage.GetSignedUrl(link)).Should().BeTrue();
    }
}
