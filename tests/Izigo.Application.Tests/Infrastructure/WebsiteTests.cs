using System.Net;
using FluentAssertions;
using Izigo.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Izigo.Application.Tests.Infrastructure;

public class WebsiteTests
{
    private sealed class Host(HttpStatusCode? answer) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpRequestMessage? Asked;
        public string? Body;
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Asked = req;
            Body = req.Content is null ? null : await req.Content.ReadAsStringAsync(ct);
            return answer is { } a ? new(a) : throw new HttpRequestException("down");
        }
    }

    private static Website Site(Host host, params (string Key, string Value)[] settings) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => KeyValuePair.Create("Website:" + s.Key, (string?)s.Value))).Build(),
            host, NullLogger<Website>.Instance);

    [Fact]
    public async Task On_azure_github_is_asked_to_build_it()
    {
        var host = new Host(HttpStatusCode.NoContent);
        var site = Site(host, ("GitHubRepo", "owner/zenride-website"), ("GitHubToken", "t0ken"));
        site.Connected.Should().BeTrue();
        (await site.RebuildAsync()).Should().Be("started");
        host.Asked!.RequestUri.Should().Be("https://api.github.com/repos/owner/zenride-website/actions/workflows/deploy.yml/dispatches");
        host.Asked.Headers.Authorization!.ToString().Should().Be("Bearer t0ken");
        host.Asked.Headers.UserAgent.Should().NotBeEmpty();
        host.Body.Should().Be("{\"ref\":\"main\"}");
    }

    [Fact]
    public async Task Another_host_gives_an_address_to_call()
    {
        var host = new Host(HttpStatusCode.OK);
        (await Site(host, ("BuildHook", "https://host.example/hook")).RebuildAsync()).Should().Be("started");
        host.Asked!.RequestUri.Should().Be("https://host.example/hook");
        host.Asked.Headers.Authorization.Should().BeNull();
    }

    [Theory]
    [InlineData("owner/site", "")]
    [InlineData("", "t0ken")]
    [InlineData("https://github.com/owner/site", "t0ken")]
    [InlineData("owner/../x", "t0ken")]
    public async Task Half_the_settings_is_not_connected(string repo, string token)
    {
        var host = new Host(HttpStatusCode.OK);
        var site = Site(host, ("GitHubRepo", repo), ("GitHubToken", token));
        site.Connected.Should().BeFalse();
        (await site.RebuildAsync()).Should().Be("not_connected");
        host.Asked.Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(null)]
    public async Task A_refusal_or_no_answer_is_reported(HttpStatusCode? answer) =>
        (await Site(new Host(answer), ("GitHubRepo", "owner/site"), ("GitHubToken", "old")).RebuildAsync()).Should().Be("failed");
}
