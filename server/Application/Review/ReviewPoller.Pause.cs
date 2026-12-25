using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewPoller
{
    /// <summary>Length limit for pause and resume reasons.</summary>
    public const int MaxPauseReasonLength = 500;

    private static string? PauseReasonError(string reason, bool pause)
    {
        var action = pause ? "pause" : "resume";
        if (reason.Length > MaxPauseReasonLength)
            return $"A {action} reason is at most {MaxPauseReasonLength} characters.";
        // PostgreSQL cannot represent U+0000 in either the override text or the decision's jsonb.
        return reason.Contains('\0') ? $"A {action} reason cannot contain a null character." : null;
    }

    /// <summary>GitHub #297: the most expired pauses one auto-resume pass takes; the rest wait for the next pass.</summary>
    internal const int MaxAutoResumesPerPass = 50;

    /// <summary>
    /// CARD-2540 (GitHub #297): Pause and Resume on the run page. They record the same PR override as <c>/antiphon pause</c> and
    /// <c>resume</c>, with the same trigger decision (its Pause or Resume event goes on the review stream) and run policy reason. The
    /// actor is the person, and a pause may carry a reason and an auto-resume time (<paramref name="until"/>: in the future, at most
    /// <see cref="ReviewPause.MaxUntil"/> ahead; <see cref="ResumeExpiredPausesAsync"/> resumes it then). A short PR comment says who
    /// paused automatic rounds, why, until when, and how to bring them back, or that they resumed. A manual round ("Review latest
    /// changes") leaves the pause in place. Returns 409 on a dry run, a finished run, or a run not on a pull request.
    /// </summary>
    public async Task ChangePauseAsync(ReviewRunSummaryDto run, bool pause, string? reason, string actor, CancellationToken ct,
        DateTimeOffset? until = null)
    {
        if (run.DryRun)
            throw new ConflictException($"Review run {run.Id} is a dry run; it takes no automatic rounds to pause.", "review_run_dry_run");
        if (ReviewRunActivityRule.IsTerminal(run.Status))
            throw new ConflictException($"Review run {run.Id} is {run.Status}; it takes no more rounds.", "review_run_finished");
        if (run.Subject.PrNumber is null || string.IsNullOrEmpty(run.Subject.RepositoryKey))
            throw new ConflictException($"Review run {run.Id} is not on a pull request; it has no automatic rounds.", "review_run_not_pr");
        var why = reason?.Trim() ?? "";
        if (PauseReasonError(why, pause) is { } error)
            throw new BadRequestException(error);
        if (pause && until is { } at)
        {
            var now = time.GetUtcNow();
            if (at <= now)
                throw new BadRequestException("An auto-resume time must be in the future.");
            if (at > now + ReviewPause.MaxUntil)
                throw new BadRequestException($"An auto-resume time is at most {ReviewPause.MaxUntil.TotalDays:0} days ahead.");
        }
        await ChangePauseCoreAsync(run, pause, why, pause ? until : null, actor, expired: null, ct);
    }

    /// <summary>
    /// GitHub #297: resumes the pauses whose auto-resume time has come, as Resume on the run page does (the Resume decision on the review
    /// stream, the run's indicators cleared, a PR comment), with <see cref="ReviewPause.AutoResumeActor"/> as the actor. A pause on a PR
    /// with no live run, or one the full resume fails for, just ends. The background pass runs it every minute; returns how many ended.
    /// </summary>
    public async Task<int> ResumeExpiredPausesAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IReviewTriggerStore>() is not { } decisions)
            return 0;
        var expired = await decisions.ExpiredPausesAsync(time.GetUtcNow(), MaxAutoResumesPerPass, ct);
        var ended = 0;
        foreach (var (pause, runId) in expired)
        {
            try
            {
                var run = runId is { } id
                    ? await ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider,
                        new ReviewViewer(ReviewPause.AutoResumeActor, null, [])).GetRunAsync(id, ct)
                    : null;
                if (run is null || run.DryRun || ReviewRunActivityRule.IsTerminal(run.Status) || run.Subject.PrNumber is null
                    || string.IsNullOrEmpty(run.Subject.RepositoryKey))
                    await decisions.ChangePrOverrideAsync(pause.RepositoryId, pause.Pr!.Value, ReviewPause.Field, null,
                        ReviewPause.AutoResumeActor, time.GetUtcNow(), ct);
                else
                    await ChangePauseCoreAsync(run, pause: false, "", null, ReviewPause.AutoResumeActor, expired: pause, ct);
                ended++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The time has come, so the pause ends even when the PR cannot be read or told.
                logger.LogWarning(ex, "The pause on {Repo}#{Pr} reached its auto-resume time and ended without a PR comment", pause.Repo,
                    pause.Pr);
                await decisions.ChangePrOverrideAsync(pause.RepositoryId, pause.Pr!.Value, ReviewPause.Field, null,
                    ReviewPause.AutoResumeActor, time.GetUtcNow(), ct);
                ended++;
            }
        }
        return ended;
    }

    private async Task ChangePauseCoreAsync(ReviewRunSummaryDto run, bool pause, string why, DateTimeOffset? until, string actor,
        ReviewTriggerOverride? expired, CancellationToken ct)
    {
        var number = run.Subject.PrNumber!.Value;
        var repositoryId = run.Subject.RepositoryKey!;
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var decisions = services.GetService<IReviewTriggerStore>()
            ?? throw new ConflictException("PR trigger overrides are unavailable.", "review_trigger_unavailable");
        var router = services.GetRequiredService<CodeHostRouter>();
        var repo = new ReviewPollingRepo { Host = run.Subject.Host, Repo = run.Subject.Repo };
        var binding = router.Resolve(repo.Host, repo.Repo, number, null, null);
        // The same PR lock as a command or an event for this PR, so a pause and a push decision do not interleave (GitHub #322).
        using var lease = await state.GateForIdentity(repositoryId).EnterPrAsync(number, ct);
        // An auto-resume ends only the pause that expired: a person may have resumed it, or paused again, meanwhile.
        if (expired is not null && ReviewPause.Of(await decisions.ActiveOverridesAsync(repositoryId, number, ct))?.Id != expired.Id)
            return;
        var pr = await ReadPrAsync(binding, repositoryId, number, ct);
        binding = router.AuditWrites(binding with { Target = binding.Target with { Repository = pr.Repository, PrNumber = number } });
        var enrolled = policy is null || policy.IsEnrolled(await policy.GetAsync(ct), repositoryId, repo);
        var command = new ReviewCommand(pause ? ReviewCommand.Pause : ReviewCommand.Resume, why);
        await ChangePrPolicyAsync(services.GetRequiredService<IReviewPollingStore>(), decisions, services.GetRequiredService<IUnitOfWork>(),
            binding, repo, repositoryId, OpenPr(number, pr), ReviewTrackedState.Open, run.Id, actor, command, enrolled, pr, ct, until);
        if (binding.Host.Capabilities.CanPostConversation)
        {
            var gate = run.OpenGate is { Kind: ReviewGateKind.ApprovalGate or ReviewGateKind.ReviewGate } open
                ? (run as ReviewRunDetailDto)?.Gates.FirstOrDefault(g => g.Id == open.Id) : null;
            await BestEffortAsync(() => binding.Host.PostConversationCommentAsync(binding.Target with { HeadRef = pr.HeadSha },
                expired is null ? PauseComment(pause, actor, why, until, gate) : AutoResumeComment(expired), ct), repo.Repo, $"pause:{run.Id}");
        }
        await UpdatePauseStatusAsync(binding, run.Id, pause, actor, ct);
    }

    // Read the committed behind head under the repository gate. A caught-up approval or a human hold owns its own status.
    private async Task UpdatePauseStatusAsync(CodeHostBinding binding, Guid? requestedRunId, bool pause, string actor, CancellationToken ct)
    {
        if (!binding.Host.Capabilities.SupportsCommitStatuses)
            return;
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        // Only the run page names a run. A PR command targets the live review even if a dry run started later.
        if (requestedRunId is null && binding.Target is { Repository: { } repository, PrNumber: { } number })
            requestedRunId = await services.GetRequiredService<IReviewServiceStore>().FindOpenRunAsync(repository.Key, number, ct);
        if (requestedRunId is not { } runId)
            return;
        var store = services.GetRequiredService<IReviewStore>();
        var run = await store.FindRunAsync(ReviewRunScope.Instance, runId, ReviewRunGraph.Run, tracked: false, ct);
        if (run?.BehindHeadSha is not { } behind || run.DryRun || ReviewRunActivityRule.IsTerminal(run.Status))
            return;
        string? advice = null;
        if (run.Status == ReviewRunStatus.AtGate)
        {
            var detail = await store.FindRunAsync(ReviewRunScope.Instance, runId, ReviewRunGraph.Detail, tracked: false, ct);
            if (detail is null || detail.BehindHeadSha != behind)
                return;
            var current = detail.Iterations.MaxBy(i => i.Iteration);
            var (gate, held) = ReviewService.HumanGate(detail, detail.Gates, current is null ? null : ReviewService.Parked(detail, current));
            if (held)
                return;
            if (gate is not null)
            {
                var workflow = await services.GetRequiredService<ReviewWorkflowService>().LoadPinnedAsync(store, detail.WorkflowRevisionId, ct);
                advice = ReviewBehindNotice.GateAdvice(ReviewService.OffersAnotherRound(gate, workflow));
            }
        }
        var link = ReviewRunUrl.Create(services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, runId);
        var description = pause ? ReviewPause.StatusDescription(actor, advice) : ReviewBehindNotice.Status(null, advice);
        await BestEffortAsync(() => binding.Host.SetCommitStatusAsync(binding.Target, behind, new CodeHostCommitStatus(
            Execution.ReviewWalk.ApprovalStatusContext, CodeHostStatusState.Pending, description, link), ct),
            binding.Target.Repo, $"pause-status:{runId}");
    }

    /// <summary>The shared pause announcement and run-page resume comment. Post the supplied reason as inert text.</summary>
    internal string PauseComment(bool pause, string actor, string reason, DateTimeOffset? until = null, ReviewGateDto? gate = null)
    {
        var prefix = options.Value.Prefix;
        var by = reason.Length > 0 ? $"{actor}: {ReviewPause.Inert(reason)}" : actor;
        var action = gate is null ? $"Comment `{prefix} recheck` to review the latest changes once, or"
            : $"{ReviewBehindNotice.GateAdvice(gate.AllowedDecisions.Contains(ReviewGateDecision.AnotherRound))} Comment";
        return pause
            ? $"⏸ **Automatic review rounds are paused by {by}**\n\nNew commits do not start a "
              + $"review round{(until is { } at ? $" until {ReviewPause.When(at)}, when automatic rounds resume by themselves" : "")}. "
              + $"{action} `{prefix} resume` (or Resume on the Antiphon run page) to bring "
              + "automatic rounds back."
            : $"▶ **Automatic review rounds resumed by {by}**\n\nNew commits start review rounds again, according to the trigger policy.";
    }

    /// <summary>GitHub #297: the PR comment when a pause reaches its auto-resume time.</summary>
    internal static string AutoResumeComment(ReviewTriggerOverride pause) =>
        $"▶ **Automatic review rounds resumed**\n\nThe pause by {pause.Actor} ended at {ReviewPause.When(pause.ExpiresAt ?? pause.CreatedAt)}, as it was "
        + "set to. New commits start review rounds again, according to the trigger policy.";
}
