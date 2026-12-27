using Hangfire;
using Izigo.Application.Features.Sharing;

namespace Izigo.Infrastructure.Jobs.Processors;

/// <summary>Every minute; never two at once, or a contact could be texted twice.</summary>
public class TripWatchJob(TripWatch watch)
{
    [DisableConcurrentExecution(timeoutInSeconds: 5)]
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken ct) => watch.RunAsync(DateTime.UtcNow, ct);
}
