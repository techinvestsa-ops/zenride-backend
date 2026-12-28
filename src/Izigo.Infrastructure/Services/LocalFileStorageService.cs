using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Izigo.Application.Common.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Izigo.Infrastructure.Services;

// Stores files on the local disk and serves them at /uploads (see Program.cs).
// Profile photos and blog pictures are public. Everything else (ID scans, reports) opens only with
// a link from GetSignedUrl, which expires. Move to Azure Blob / S3 before running
// more than one API instance: the disk is not shared.
public class LocalFileStorageService(
    IConfiguration config,
    IHttpContextAccessor httpContext,
    ILogger<LocalFileStorageService> logger) : IFileStorageService
{
    private const string UploadsPath = "/uploads";

    private readonly string _root = ResolveRoot(config);

    private readonly string _baseUrl = (config["Storage:BaseUrl"] ?? "").Trim().TrimEnd('/');

    /// <summary>
    /// The folder uploads are written to and served from. Program.cs uses this too, so the
    /// two cannot disagree. On Azure App Service /tmp and wwwroot are wiped on restart and
    /// deploy, so files go under $HOME (/home), which persists.
    /// </summary>
    public static string ResolveRoot(IConfiguration config)
    {
        var configured = config["Storage:LocalPath"]?.Trim();
        if (!string.IsNullOrEmpty(configured))
            return configured;

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME"))
            && !string.IsNullOrEmpty(home))
            return Path.Combine(home, "data", "izigo-uploads");

        return Path.Combine(Path.GetTempPath(), "izigo-uploads");
    }

    public async Task<string> UploadAsync(Stream stream, string key, string contentType,
        CancellationToken ct = default)
    {
        var normalizedKey = NormalizeKey(key);
        var filePath = Path.Combine(_root, normalizedKey.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

        await using var file = File.Create(filePath);
        await stream.CopyToAsync(file, ct);

        logger.LogInformation("Stored {Key} ({ContentType}, {Bytes} bytes)", normalizedKey, contentType, file.Length);
        return PublicUrl(normalizedKey);
    }

    /// <summary>
    /// Absolute URL for a stored file, because the admin dashboard runs on another host.
    /// Accepts a bare key, the "/uploads/…" path UploadAsync returns, or a full URL.
    /// </summary>
    public string GetSignedUrl(string fileKey, int expiryMinutes = 15)
    {
        var key = KeyFromReference(fileKey);
        var url = PublicUrl(key);
        if (!IsPublic(key) && !UsesBaseUrl)
        {
            var expires = DateTimeOffset.UtcNow.AddMinutes(expiryMinutes).ToUnixTimeSeconds();
            url = $"{url}?exp={expires}&sig={Sign(config, key, expires)}";
        }
        if (!url.StartsWith('/'))
            return url;

        var request = httpContext.HttpContext?.Request;
        if (request is null || !request.Host.HasValue)
            return url;

        // App Service terminates TLS at its front end and forwards plain HTTP.
        var scheme = request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? request.Scheme;
        return $"{scheme}://{request.Host}{url}";
    }

    /// <summary>
    /// Same-host relative path unless Storage:BaseUrl names a real public host, so deployed
    /// APIs never persist localhost URLs.
    /// </summary>
    private string PublicUrl(string normalizedKey) =>
        UsesBaseUrl ? $"{_baseUrl}/{normalizedKey}" : $"{UploadsPath}/{normalizedKey}";

    private static bool IsPublic(string key) =>
        key.StartsWith("avatars/", StringComparison.Ordinal) || key.StartsWith("blog/", StringComparison.Ordinal);

    /// <summary>Whether a request for /uploads/{key} may be served.</summary>
    public static bool MayServe(IConfiguration config, string key, string? exp, string? sig)
    {
        if (IsPublic(key)) return true;
        return long.TryParse(exp, NumberStyles.None, CultureInfo.InvariantCulture, out var expires)
            && expires >= DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            && sig is not null
            && CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(sig), Encoding.ASCII.GetBytes(Sign(config, key, expires)));
    }

    private static string Sign(IConfiguration config, string key, long expires)
    {
        var secret = config["Storage:SigningKey"];
        if (string.IsNullOrWhiteSpace(secret)) secret = config["Jwt:Secret"];
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Storage:SigningKey or Jwt:Secret is required to sign file links.");
        return Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes($"uploads:{secret}"), Encoding.UTF8.GetBytes($"{key}\n{expires}")));
    }

    private bool UsesBaseUrl =>
        _baseUrl.Length > 0
        && !_baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
        && !_baseUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeKey(string key) => key.Replace('\\', '/').TrimStart('/');

    private string KeyFromReference(string reference)
    {
        var value = reference.Trim().Split('?', 2)[0];   // a signed link sent back to us
        if (UsesBaseUrl && value.StartsWith(_baseUrl + "/", StringComparison.OrdinalIgnoreCase))
            return NormalizeKey(value[(_baseUrl.Length + 1)..]);

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            value = uri.AbsolutePath;

        value = NormalizeKey(value);
        var prefix = UploadsPath.TrimStart('/') + "/";
        return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? value[prefix.Length..]
            : value;
    }
}
