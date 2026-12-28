using System.Text.RegularExpressions;
using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Izigo.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Izigo.Infrastructure.Services;

/// <summary>Sends through the real provider and notes whether it worked, so the team can see it.</summary>
public class CountedSmsService(ISmsService inner, IServiceScopeFactory scopes, ILogger<CountedSmsService> logger) : ISmsService
{
    public bool NotSetUp => inner.NotSetUp;
    public string Provider => inner.Provider;

    public async Task SendAsync(string to, string message, CancellationToken ct = default)
    {
        if (inner.NotSetUp)
        {
            await inner.SendAsync(to, message, ct);   // only logs
            return;
        }
        try
        {
            await inner.SendAsync(to, message, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await NoteAsync(false, Safe(e.Message));
            throw;
        }
        await NoteAsync(true, null);
    }

    /// <summary>Providers repeat the phone number, and sometimes the text with its code, in their answers.</summary>
    public static string Safe(string error)
    {
        var text = Regex.Replace(Regex.Replace(error, @"[{\[].*", "", RegexOptions.Singleline), @"\+?\d[\d\s]{3,}", "…").Trim(' ', ':');
        return text.Length > 160 ? text[..160] : text;
    }

    private async Task NoteAsync(bool sent, string? error)
    {
        try
        {
            // Its own connection: the caller may be halfway through saving something else.
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.TextMessages.Add(new TextMessage { Sent = sent, Error = error });
            await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[SMS] Could not note the result of a text");   // the text itself matters more
        }
    }
}
