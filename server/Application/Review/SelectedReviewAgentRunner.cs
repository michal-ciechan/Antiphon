using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// The scoped <see cref="IReviewAgentRunner"/>: hands each call to the transport
/// <c>Review:Agents:Transport</c> names. It is deliberately not disposable. A scoped factory that
/// returned the singleton <see cref="CliReviewAgentRunner"/> directly made every scope dispose it
/// when the scope ended: the executor's pass ended, and its <c>Dispose</c> cancelled the reviewer
/// that the pass had just started. The singleton is now disposed only with the container, at
/// shutdown.
/// GitHub #173: the transport is chosen per reviewer (<see cref="ReviewAgentSettings.TransportFor"/>: the run's own, then the
/// group, repo, tier and instance), and a poll goes to the runner whose handle it holds.
/// </summary>
public sealed class SelectedReviewAgentRunner(IServiceProvider services, IOptions<ReviewAgentSettings> settings) : IReviewAgentRunner
{
    public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct) =>
        Selected(request).RunAsync(request, ct);

    /// <summary>GitHub #279: the runner whose handle it is stops it: a CLI or API call by its prefix, a delegated task by its id.</summary>
    public Task<ReviewAgentUsage?> StopAsync(string handle, CancellationToken ct) =>
        handle.StartsWith(CliReviewAgentRunner.HandlePrefix, StringComparison.Ordinal)
            ? services.GetRequiredService<CliReviewAgentRunner>().StopAsync(handle, ct)
            : handle.StartsWith(ApiReviewAgentRunner.HandlePrefix, StringComparison.Ordinal)
                ? services.GetRequiredService<ApiReviewAgentRunner>().StopAsync(handle, ct)
                : Guid.TryParse(handle, out _)
                    ? services.GetRequiredService<DelegationReviewAgentRunner>().StopAsync(handle, ct)
                    : Task.FromResult<ReviewAgentUsage?>(null);

    /// <summary>CARD-2316: a CLI handle's stop goes to the CLI runner with its run, which can read a saved answer after a restart.</summary>
    public Task<ReviewAgentUsage?> StopAsync(Guid runId, string handle, CancellationToken ct) =>
        handle.StartsWith(CliReviewAgentRunner.HandlePrefix, StringComparison.Ordinal)
            ? services.GetRequiredService<CliReviewAgentRunner>().StopAsync(runId, handle, ct)
            : StopAsync(handle, ct);

    /// <summary>CARD-2316: the runner the request's transport picks reserves the handle (the delegation transport does not).</summary>
    public string? ReserveHandle(ReviewAgentRequest request) => Selected(request).ReserveHandle(request);

    /// <summary>GitHub #368: the runner the run's transport picks (for its repo) makes the head reachable where it checks it out.</summary>
    public Task<string?> TryReachHeadAsync(ReviewAgentRequest probe, CancellationToken ct) => Selected(probe).TryReachHeadAsync(probe, ct);

    private IReviewAgentRunner Selected(ReviewAgentRequest request)
    {
        if (request.Handle is { Length: > 0 } handle)
        {
            if (handle.StartsWith(ApiReviewAgentRunner.HandlePrefix, StringComparison.Ordinal))
                return services.GetRequiredService<ApiReviewAgentRunner>();
            if (handle.StartsWith(CliReviewAgentRunner.HandlePrefix, StringComparison.Ordinal))
                return services.GetRequiredService<CliReviewAgentRunner>();
        }

        return TransportOf(settings.Value, request) switch
        {
            ReviewAgentTransports.Api => services.GetRequiredService<ApiReviewAgentRunner>(),
            ReviewAgentTransports.Cli => services.GetRequiredService<CliReviewAgentRunner>(),
            _ => services.GetRequiredService<DelegationReviewAgentRunner>(),
        };
    }

    /// <summary>GitHub #173: the transport <paramref name="request"/> runs on.</summary>
    public static string TransportOf(ReviewAgentSettings settings, ReviewAgentRequest request) =>
        settings.TransportFor(request.Transport, request.SettingsGroupKey, request.Repo, request.Tier).Transport;
}
