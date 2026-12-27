using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Promotions.Helpers;
using Izigo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Izigo.Infrastructure.Jobs.Processors;

/// <summary>
/// Pays what a finished trip earned besides the fare. Job type: "rewards:{trip or co-ride booking id}".
/// A clash with another payment throws; Hangfire tries again and nothing is paid twice.
/// </summary>
public class RewardsJobProcessor(
    ApplicationDbContext db, IPushService push, IRealtimeService realtime, IOptions<AppSettings> settings)
{
    public async Task ProcessAsync(string jobId, CancellationToken ct)
    {
        var job = await db.BackgroundJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || job.Status != "queued") return;

        await TripRewards.PayAsync(db, push, realtime, settings.Value, job.Type[TripRewards.JobPrefix.Length..], ct);

        job.Status      = "completed";
        job.Progress    = 100;
        job.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}
