using Antiphon.Server.Application.Services;
using Hangfire;

namespace Antiphon.Server.Infrastructure.Agents;

/// <summary>CARD-0271 Hangfire entry point for the master CI sweep. No retry: the next tick reads again.</summary>
public sealed class MasterCiSweepJob(MasterCiSweep sweep)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => sweep.RunAsync(cancellationToken);
}
