using Antiphon.Server.Application.Services;
using Hangfire;

namespace Antiphon.Server.Infrastructure.Agents;

/// <summary>
/// CARD-2711 Hangfire entry point for the nightly repository git maintenance. Automatic retry is off:
/// a deferred or failed night is retried by the next night's run, never sooner.
/// </summary>
public sealed class RepositoryGitMaintenanceJob(RepositoryGitMaintenanceService service)
{
    [AutomaticRetry(Attempts = 0)]
    public Task<IReadOnlyList<RepositoryGitMaintenanceObservation>> RunAsync(CancellationToken cancellationToken) =>
        service.RunAsync(cancellationToken);
}
