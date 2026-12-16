using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewPoller
{
    /// <summary>The longest pause reason accepted on the run page or in a PR command.</summary>
    public const int MaxPauseReasonLength = 500;
    private static string PauseReasonTooLong => $"A pause reason is at most {MaxPauseReasonLength} characters.";

    /// <summary>
    /// CARD-2540 (GitHub #297): Pause and Resume on the run page. They record the same PR override as <c>/antiphon pause</c> and
    /// <c>resume</c>, with the same trigger decision (its Pause or Resume event goes on the review stream) and run policy reason. The
    /// actor is the person, and a pause may carry a reason. A short PR comment says who paused automatic rounds, why, and how to bring
    /// them back, or that they resumed. A manual round ("Review latest changes") leaves the pause in place. Returns 409 on a dry run, a
    /// finished run, or a run not on a pull request.
    /// </summary>
    public async Task ChangePauseAsync(ReviewRunSummaryDto run, bool pause, string? reason, string actor, CancellationToken ct)
    {
        if (run.DryRun)
            throw new ConflictException($"Review run {run.Id} is a dry run; it takes no automatic rounds to pause.", "review_run_dry_run");
        if (ReviewRunActivityRule.IsTerminal(run.Status))
            throw new ConflictException($"Review run {run.Id} is {run.Status}; it takes no more rounds.", "review_run_finished");
        if (run.Subject.PrNumber is not { } number || string.IsNullOrEmpty(run.Subject.RepositoryKey))
            throw new ConflictException($"Review run {run.Id} is not on a pull request; it has no automatic rounds.", "review_run_not_pr");
        var why = pause ? reason?.Trim() ?? "" : "";
        if (why.Length > MaxPauseReasonLength)
            throw new BadRequestException(PauseReasonTooLong);

        var repositoryId = run.Subject.RepositoryKey;
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var decisions = services.GetService<IReviewTriggerStore>()
            ?? throw new ConflictException("PR trigger overrides are unavailable.", "review_trigger_unavailable");
        var router = services.GetRequiredService<CodeHostRouter>();
        var repo = new ReviewPollingRepo { Host = run.Subject.Host, Repo = run.Subject.Repo };
        var binding = router.Resolve(repo.Host, repo.Repo, number, null, null);
        // The same per-repository gate as a command or an event for this PR, so a pause and a push decision do not interleave.
        var gate = state.GateForIdentity(repositoryId);
        await gate.WaitAsync(ct);
        try
        {
            var pr = await ReadPrAsync(binding, repositoryId, number, ct);
            binding = router.AuditWrites(binding with { Target = binding.Target with { Repository = pr.Repository, PrNumber = number } });
            var enrolled = policy is null || policy.IsEnrolled(await policy.GetAsync(ct), repositoryId, repo);
            var command = new ReviewCommand(pause ? ReviewCommand.Pause : ReviewCommand.Resume, why);
            var (reply, _) = await ChangePrPolicyAsync(services.GetRequiredService<IReviewPollingStore>(), decisions, binding, repo, repositoryId,
                OpenPr(number, pr), ReviewTrackedState.Open, run.Id, actor, command, enrolled, pr, ct);
            await ReviewPauseStatus.PublishAsync(binding, pr.HeadSha, pause, logger, ct);
            if (binding.Host.Capabilities.CanPostConversation)
                await BestEffortAsync(() => binding.Host.PostConversationCommentAsync(binding.Target with { HeadRef = pr.HeadSha },
                    pause ? reply : PauseComment(false, actor, why), ct), repo.Repo, $"pause:{run.Id}");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The shared PR pause announcement and run-page resume comment. The typed reason is posted inert.</summary>
    internal string PauseComment(bool pause, string actor, string reason)
    {
        var prefix = options.Value.Prefix;
        return pause
            ? $"⏸ **Automatic review rounds are paused by {actor}{(reason.Length > 0 ? $": {ReviewPause.Inert(reason)}" : "")}**\n\nNew commits do not start a "
              + $"review round. Comment `{prefix} recheck` to review the latest changes once, or `{prefix} resume` (or Resume on the "
              + "Antiphon run page) to bring automatic rounds back."
            : $"▶ **Automatic review rounds resumed by {actor}**\n\nNew commits start review rounds again, according to the trigger policy.";
    }
}
