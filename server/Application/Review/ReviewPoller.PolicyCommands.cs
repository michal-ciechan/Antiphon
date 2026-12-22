using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewPoller
{
    private string SkipReasonRequest => $"Give a reason to skip this PR, for example `{options.Value.Prefix} skip reviewed in pairing`.";

    private static async Task<IReadOnlyList<ReviewTriggerOverride>> ActiveOverridesAsync(IReviewTriggerStore? store, string id,
        int pr, CancellationToken ct) => store is null ? [] : await store.ActiveOverridesAsync(id, pr, ct);

    private async Task PostBudgetNoticeAsync(IReviewPollingStore store, IUnitOfWork work, CodeHostBinding binding,
        string repositoryId, int pr, string head, ReviewTriggerOutcome outcome, CancellationToken ct)
    {
        if (!binding.Host.Capabilities.CanPostConversation)
            return;
        var id = $"daily-review-budget:{pr}";
        var reply = $"{outcome.Reason}. `{options.Value.Prefix} review` still starts a review.\n\n{ReviewCommand.AnswerTag(id)}";
        await using (var claim = await work.BeginAsync(ct, joinExisting: false))
        {
            if (!await store.TryClaimAsync(repositoryId, id, pr, Now(), ct))
                return;
            await store.SetReplyAsync(repositoryId, id, reply, ct);
            await claim.CommitAsync(ct);
        }
        await AcknowledgeAsync(store, work, binding, binding.Target.Repo, repositoryId, id, pr, reply, ct, head);
    }

    private async Task RequestSkipReasonAsync(IReviewPollingStore store, IUnitOfWork work, CodeHostBinding binding,
        string repositoryId, int pr, string head, ReviewTriggerOutcome outcome, CancellationToken ct)
    {
        if (!binding.Host.Capabilities.CanPostConversation || outcome.Locks?.GetValueOrDefault("allowSkipLabel") is not { } origin)
            return;
        var id = $"skip-reason:{pr}:{origin.Scope}:{origin.Key}:{origin.Revision}";
        var reply = $"{SkipReasonRequest}\n\n{ReviewCommand.AnswerTag(id)}";
        await using (var claim = await work.BeginAsync(ct, joinExisting: false))
        {
            if (!await store.TryClaimAsync(repositoryId, id, pr, Now(), ct))
                return;
            await store.SetReplyAsync(repositoryId, id, reply, ct);
            await claim.CommitAsync(ct);
        }
        await AcknowledgeAsync(store, work, binding, binding.Target.Repo, repositoryId, id, pr, reply, ct, head);
    }

    private async Task<(string Reply, Guid? QueuedRun)> ChangePrPolicyAsync(IReviewPollingStore pollingStore,
        IReviewTriggerStore decisions, IUnitOfWork work, CodeHostBinding binding, ReviewPollingRepo repo, string id, CodeHostOpenPullRequest pr,
        ReviewTrackedState tracked, Guid? runId, string actor, ReviewCommand command, bool enrolled,
        CodeHostPullRequest? fresh, CancellationToken ct, DateTimeOffset? until = null)
    {
        if (command.Verb == ReviewCommand.Skip && string.IsNullOrWhiteSpace(command.Steer))
            return (SkipReasonRequest, null);

        var trigger = command.Verb switch
        {
            ReviewCommand.Skip => ReviewTriggerEvent.Skip,
            ReviewCommand.Unskip => ReviewTriggerEvent.Unskip,
            ReviewCommand.Pause => ReviewTriggerEvent.Pause,
            _ => ReviewTriggerEvent.Resume,
        };
        var field = trigger is ReviewTriggerEvent.Skip or ReviewTriggerEvent.Unskip ? "allowSkipLabel" : "updates";
        var rules = await RulesAsync(repo, id, pr.AuthorLogin, ct);
        var facts = await FileFactsAsync(binding, id, pr.Number, Facts(pr), enrolled, tracked, rules, fresh, ct);
        var before = Decide(enrolled, tracked, facts, trigger, rules);
        // Join a PR command's claim or own the run-page transaction. The override, decision,
        // run reason and outbox must commit together before either caller announces the change.
        await using var change = await work.BeginAsync(ct);
        var active = await decisions.ActiveOverridesAsync(id, pr.Number, ct);
        var previous = active.LastOrDefault(item => item.Fields.Contains(field));
        var origin = previous?.Rule ?? before.Locks?.GetValueOrDefault(field) ?? before.Provenance[field];
        var now = time.GetUtcNow();
        var replacement = trigger switch
        {
            ReviewTriggerEvent.Skip => new ReviewTriggerOverride(Guid.NewGuid(), id, repo.Repo, pr.Number, null,
                origin, [field], command.Steer!, actor, now),
            ReviewTriggerEvent.Pause => new ReviewTriggerOverride(Guid.NewGuid(), id, repo.Repo, pr.Number, null,
                origin, [field], command.Steer ?? ReviewPause.CommandReason, actor, now, ExpiresAt: until),
            _ => null,
        };
        var changed = await decisions.ChangePrOverrideAsync(id, pr.Number, field, replacement, actor, now, ct);
        active = await decisions.ActiveOverridesAsync(id, pr.Number, ct);
        var reply = trigger switch
        {
            ReviewTriggerEvent.Skip => $"Review skipped: {command.Steer}",
            ReviewTriggerEvent.Unskip => "Review skip removed.",
            ReviewTriggerEvent.Pause => "Automatic review updates paused.",
            _ => "Automatic review updates resumed according to the trigger policy.",
        };
        // A Resume removes the override. Keep the supplied reason on the decision, separate from the public reply.
        var reason = trigger == ReviewTriggerEvent.Resume && command.Steer is { Length: > 0 } why ? why : reply;
        var outcome = Decide(enrolled, tracked, facts, trigger, rules,
            overrides: active.Concat(changed).ToArray()) with { Reason = reason, DecidingRule = origin };
        await RecordDecisionAsync(decisions, repo, id, pr, trigger, outcome, ct);
        if (trigger is ReviewTriggerEvent.Pause or ReviewTriggerEvent.Resume)
            await StagePauseAsync(pollingStore, id, pr.Number, trigger == ReviewTriggerEvent.Pause, actor, ct);
        await change.CommitAsync(ct);

        if (trigger != ReviewTriggerEvent.Unskip)
            return (reply, null);

        var evaluate = tracked == ReviewTrackedState.ClosedWithPr ? ReviewTriggerEvent.Reopened : ReviewTriggerEvent.Opened;
        outcome = Decide(enrolled, tracked, facts, evaluate, rules, overrides: active);
        if (outcome.NeedsChangedPaths)
        {
            var filter = new ReviewPollingRepo
            {
                IncludePaths = outcome.Effective.IncludePaths!.ToList(),
                ExcludePaths = outcome.Effective.ExcludePaths!.ToList(),
                PathMatch = outcome.Effective.PathMatch!,
            };
            var passes = await PassesPathFilterAsync(binding, filter, state.For(repo), pr, ct);
            outcome = Decide(enrolled, tracked, facts, evaluate, rules, passes, active);
        }
        if (outcome.Result == ReviewTriggerResult.StartRun)
        {
            ReviewRunDetailDto run;
            try
            {
                run = await WithClaimedServiceAsync(pollingStore, actor, service => service.CreateRunAsync(
                    new CreateReviewRunRequest(repo.Host, repo.Repo, pr.Number), "opened", null, id, ct, fresh: fresh, triggerSource: "comment"), ct);
            }
            catch (ConflictException ex) when (ex.Code == ReviewHeadRunRule.ErrorCode)
            {
                // GitHub #209: this head already has a run with a posted outcome; a second one is started from Antiphon with newRun.
                return ($"{reply} No review started: {ex.Message}", null);
            }
            await RecordDecisionAsync(decisions, repo, id, pr, evaluate, outcome, ct);
            return (reply + " Review started.", run.Id);
        }
        if (outcome.Result == ReviewTriggerResult.NewRound && runId is { } existing)
        {
            await WithClaimedServiceAsync(pollingStore, actor, service =>
                service.RequestRoundAsync(existing, null, actor, null, ct, fresh, reopen: true), ct);
            return (reply + " A review round was queued.", existing);
        }
        return (reply, null);
    }
}
