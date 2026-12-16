using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// An informational commit status. A pause changes scheduling only, so it must neither block a reviewed
/// commit nor overwrite the review result, a pending approval or the bot-round-limit gate.
/// </summary>
internal static class ReviewPauseStatus
{
    public static async Task PublishNewHeadAsync(IReviewServiceStore store, ReviewRun run, CodeHostBinding binding, string head,
        ILogger? logger, CancellationToken ct)
    {
        if (!run.DryRun && binding.Host.Capabilities.SupportsCommitStatuses
            && run.GitHubRepositoryKey is { } key && run.GitHubPrNumber is { } number
            && (await store.ActivePausesAsync([(key, number)], ct)).Count > 0)
            await PublishAsync(binding, head, true, logger, ct);
    }

    public static async Task PublishAsync(CodeHostBinding binding, string head, bool paused, ILogger? logger, CancellationToken ct)
    {
        if (!binding.Host.Capabilities.SupportsCommitStatuses || string.IsNullOrEmpty(head))
            return;

        var description = paused ? "Automatic review rounds paused" : "Automatic review rounds follow the trigger policy";
        try
        {
            await binding.Host.SetCommitStatusAsync(binding.Target, head,
                new CodeHostCommitStatus("antiphon/automatic-rounds", CodeHostStatusState.Success, description, null), ct);
        }
        catch (CodeHostException ex)
        {
            logger?.LogWarning(ex, "Could not set the automatic rounds status on {Repo}#{Pr}", binding.Target.Repo, binding.Target.PrNumber);
        }
    }
}
