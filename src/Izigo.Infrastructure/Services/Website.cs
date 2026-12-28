using Izigo.Application.Common.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Izigo.Infrastructure.Services;

/// <summary>
/// The public website is made of plain files, so a new article needs a new build.
/// Website:BuildHook is the address its host (Vercel, Netlify) gives for that.
/// </summary>
public class Website(IConfiguration config, IHttpClientFactory http, ILogger<Website> logger) : IWebsite
{
    private readonly string? _hook = config["Website:BuildHook"]?.Trim();

    public bool Connected => Uri.TryCreate(_hook, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.IsLoopback);

    public string? Url => config["Website:Url"]?.Trim().TrimEnd('/') is { Length: > 0 } url ? url : null;

    public async Task<string> RebuildAsync(CancellationToken ct = default)
    {
        if (!Connected) return "not_connected";
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            using var res = await http.CreateClient("website").PostAsync(_hook, null, limit.Token);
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
}
