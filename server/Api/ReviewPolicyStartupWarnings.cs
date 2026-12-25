using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api;

/// <summary>
/// GitHub #200: logs, once at startup, what <see cref="ReviewPolicySettingsValidator.Warnings"/> finds in <c>Review:Policy</c> but
/// does not refuse: <c>Post</c> rows that compare different <c>PlacementScore</c> values, so findings can change bars between rounds.
/// </summary>
internal sealed class ReviewPolicyStartupWarnings(IOptions<ReviewPolicySettings> policy, ILogger<ReviewPolicyStartupWarnings> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var warning in ReviewPolicySettingsValidator.Warnings(policy.Value))
            logger.LogWarning("{Warning}", warning);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
