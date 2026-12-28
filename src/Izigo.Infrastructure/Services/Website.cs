using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Izigo.Application.Common.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Izigo.Infrastructure.Services;

/// <summary>
/// The public website is made of plain files, so a new article needs a new build.
/// On Azure, GitHub builds it: Website:GitHubRepo ("owner/name") and Website:GitHubToken,
/// a token that may only run actions in that repository. Other hosts (Vercel, Netlify)
/// give an address to call instead: Website:BuildHook.
/// </summary>
public partial class Website(IConfiguration config, IHttpClientFactory http, ILogger<Website> logger) : IWebsite
{
    private readonly string? _hook = config["Website:BuildHook"]?.Trim();

    private readonly string _repo = config["Website:GitHubRepo"]?.Trim() ?? "";
    private readonly string? _token = config["Website:GitHubToken"]?.Trim();

    [GeneratedRegex("^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$")] private static partial Regex RepoShape();

    private bool ByGitHub => !string.IsNullOrEmpty(_token) && RepoShape().IsMatch(_repo);
    private bool ByHook => Uri.TryCreate(_hook, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.IsLoopback);

    public bool Connected => ByGitHub || ByHook;

    public string? Url => config["Website:Url"]?.Trim().TrimEnd('/') is { Length: > 0 } url ? url : null;

    public async Task<string> RebuildAsync(CancellationToken ct = default)
    {
        if (!Connected) return "not_connected";
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            using var res = await http.CreateClient("website").SendAsync(Request(), limit.Token);
            if (res.IsSuccessStatusCode) return "started";
            logger.LogWarning("The website host answered {Status} to a build request", (int)res.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            // Not the exception itself: its text can hold the secret address.
            logger.LogWarning("The website host did not answer a build request ({Kind})", e.GetType().Name);
        }
        return "failed";
    }

    private HttpRequestMessage Request()
    {
        if (!ByGitHub) return new(HttpMethod.Post, _hook);
        var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.github.com/repos/{_repo}/actions/workflows/deploy.yml/dispatches")
        {
            Content = JsonContent.Create(new { @ref = "main" }),
        };
        req.Headers.Authorization = new("Bearer", _token);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.UserAgent.ParseAdd("website-publisher");
        return req;
    }
}
