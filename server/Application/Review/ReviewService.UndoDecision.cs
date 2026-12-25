using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #370: undoing a gate's approval until the pull request is merged.</summary>
public sealed partial class ReviewService
{
    /// <summary>The outcome an undone gate execution keeps, so nothing takes it for an approval.</summary>
    public const string UndoneOutcome = "undone";

    /// <summary>
    /// Undoes an approval: the gate keeps who approved it and who undid that, whatever the run waited on is closed, and the gate opens again
    /// in the same round. The approval status goes back to pending, the bot's approving review is dismissed and the PR is told. Refused once
    /// the pull request merged, a new round started or the head moved.
    /// </summary>
    public async Task<ReviewRunDetailDto> UndoDecisionAsync(Guid gateId, CancellationToken ct)
    {
        var runId = (await store.FindGateAsync(Scope, gateId, ct) ?? throw reads.NotFound("Review gate", gateId)).RunId;
        using var syncGate = await EnterRunSyncAsync(runId, ct);
        var run = await store.FindRunAsync(Scope, runId, ReviewRunGraph.Detail, tracked: true, ct) ?? throw reads.NotFound("Review gate", gateId);
        var gate = run.Gates.FirstOrDefault(g => g.Id == gateId) ?? throw reads.NotFound("Review gate", gateId);
        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var subject = await GateSubjectAsync(run.Subject.Host, run.Subject.Repo, run.Subject.AuthorLogin, ct);
        if (RefusedViewerReason(subject with { PermissionRefusal = null }) is { } author)
            throw new ForbiddenException(author, "review_gate_not_decider");
        if (subject.PermissionRefusal is { } refusal)
            throw new ForbiddenException(refusal, "review_gate_repo_permission");
        if (CannotUndoReason(run, gate) is { } reason)
            throw new ConflictException(reason, "review_gate_cannot_undo");

        // The run learns of a merge or a push only at its next refresh, so ask the code host now.
        var readStatus = run.Status;
        var binding = router.AuditWrites(router.Resolve(run.Subject), run.Id, run.Subject.HeadSha);
        var pr = await ReadIntakeAsync(() => binding.Host.GetPullRequestAsync(binding.Target, ct));
        if (pr.State != CodeHostPullRequestState.Open)
            throw new ConflictException($"The pull request is already {pr.State.ToString().ToLowerInvariant()}, so the approval cannot be undone.",
                "review_gate_cannot_undo");
        if (!string.Equals(pr.HeadSha, run.Subject.HeadSha, StringComparison.OrdinalIgnoreCase))
            throw new ConflictException("There is a newer push. It withdraws the approval by itself and starts the next round.", "review_gate_cannot_undo");

        var now = Now();
        var why = $"{viewer.Login} undid the approval";
        var current = run.Iterations.Max(i => i.Iteration);
        await SupersedeGatesAsync(run, why, now, ct, run.Gates.Where(g => g.Status != ReviewQueueItemStatus.Done && g.Kind == ReviewGateKind.MergeGate).ToList());
        foreach (var parked in run.Nodes.Where(n => n.Iteration == current && n.ItemKey == null && n.Status == ReviewNodeStatus.Waiting))
            (parked.Status, parked.CompletedAt, parked.Summary) = (ReviewNodeStatus.Skipped, now, $"superseded: {why}");

        var via = ReviewViewer.Via(viewer.ByoaKeyId);
        gate.UndoneAt = now;
        gate.UndoneBy = viewer.Login + via;
        var approved = run.Nodes.Where(n => n.NodeId == gate.NodeId && n.Iteration == current && n.ItemKey == null).MaxBy(n => n.Sequence)!;
        // Its output is the approval record: left in place it would still read as an approval of this head.
        approved.Status = ReviewNodeStatus.Skipped;
        approved.Outcome = UndoneOutcome;
        approved.OutputJson = ReviewWalk.ToJson(new GateOutput(gate.Id, gate.Reasons) { SummaryPosted = true });
        approved.Summary = $"{approved.Summary}\nUndone by {viewer.Login}{via}".Trim();

        // The gate's own code opens it again. The reasons are carried over; the summary was posted when it first opened.
        work.AddNodeExecution(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            NodeId = approved.NodeId,
            Iteration = current,
            Sequence = NextSequence(run),
            Kind = approved.Kind,
            Status = ReviewNodeStatus.Pending,
            OutputJson = ReviewWalk.ToJson(new GateOutput(Guid.Empty, gate.Reasons) { SummaryPosted = true }),
        });
        run.Status = ReviewRunStatus.Queued;
        run.Stage = ReviewStage.HumanGate;
        run.WaitingOn = ReviewWaitingOn.Bot;
        run.UpdatedAt = now;
        if (!await SaveParkedClaimAsync(run.Id, readStatus, current, ct))
            throw new ConflictException($"Review run {run.Id} changed while this was read (a merge, a push or a decision). Look again before undoing.",
                "review_run_busy");

        await SetApprovalPendingAsync(run, $"{why}; a person decides again", ct);
        await PostUndoneAsync(run, gate, binding, ct);
        await PublishAsync(run.Id, ct);
        executor.Wake();
        return await GetRunAsync(run.Id, ct);
    }

    /// <summary>Why this gate's decision cannot be undone, or null. The live state on the code host is checked again when it is undone.</summary>
    internal static string? CannotUndoReason(ReviewRun run, ReviewGate gate)
    {
        if (gate.Status != ReviewQueueItemStatus.Done || gate.Decision is null)
            return "It is not decided yet.";
        if (gate.UndoneAt is not null)
            return "It is already undone.";
        if (gate.Kind is not (ReviewGateKind.ApprovalGate or ReviewGateKind.ReviewGate))
            return "Only an approval of the change can be undone.";
        if (run.Status == ReviewRunStatus.Merged)
            return "The pull request is already merged.";
        if (gate.Decision == ReviewGateDecision.Close)
            return "The review is closed. Reopen it instead.";
        var current = run.Iterations.MaxBy(i => i.Iteration);
        if (gate.Decision == ReviewGateDecision.AnotherRound || current is null || gate.Iteration != current.Iteration)
            return "The next round already started.";
        if (ReviewHostApproval.DecidedGate(ReviewHostApproval.Read(gate.HostApprovalJson)))
            return "It was approved on the code host. Dismiss that review there.";
        // Parked for the merge: at the merge gate or waiting for the merge itself. Anything else is still being worked on.
        var parked = Parked(run, current);
        var forMerge = run.Status == ReviewRunStatus.AwaitingMerge
            || (run.Status == ReviewRunStatus.AtGate && run.Gates.Any(g => g.Status != ReviewQueueItemStatus.Done && g.Kind == ReviewGateKind.MergeGate));
        return parked is null || !forMerge || parked.NodeId == gate.NodeId
            ? "The approval is still being processed. Try again in a moment."
            : null;
    }

    /// <summary>Dismisses the bot's approving review and says on the PR what happened. Best effort: the gate is open again either way.</summary>
    private async Task PostUndoneAsync(ReviewRun run, ReviewGate gate, CodeHostBinding binding, CancellationToken ct)
    {
        if (run.DryRun || run.Subject.PrNumber is null)
            return;
        var left = "";
        try
        {
            if (binding.Host.Capabilities.CanApprove)
                await binding.Host.DismissApprovalAsync(binding.Target, run.Subject.HeadSha, $"{gate.UndoneBy} undid the approval in Antiphon.", ct);
        }
        catch (CodeHostException ex)
        {
            logger?.LogWarning("Review run {RunId}: the approving review was not dismissed after gate {GateId} was undone: {Message}", run.Id, gate.Id, ex.Message);
            left = " The approving review could not be dismissed here, so dismiss it by hand.";
        }

        try
        {
            if (binding.Host.Capabilities.CanPostConversation)
                await binding.Host.PostConversationCommentAsync(binding.Target, ReviewGateSummary.HostApprovalBody(gate.Kind,
                    $"{ReviewSummaryRenderer.Literal(gate.UndoneBy!)} undid the approval by {ReviewSummaryRenderer.Literal(gate.DecidedBy ?? "a person")}. "
                    + $"It needs a decision again before it is merged.{left}", ReviewRunUrl.Create(settings.Value.PublicBaseUrl, run.Id)), ct);
        }
        catch (CodeHostException ex)
        {
            logger?.LogWarning("Review run {RunId}: undoing gate {GateId} was not posted to the code host: {Message}", run.Id, gate.Id, ex.Message);
        }
    }
}
