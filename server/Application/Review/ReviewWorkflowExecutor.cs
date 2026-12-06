using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// The workflow executor (design 3.4): a hosted service, not Hangfire, that walks a run's workflow
/// snapshot node by node from intake to merge, and publishes <c>ReviewRunChanged</c> on every
/// transition. Each node is a step keyed by its yaml <c>run</c> name; gates, waits and fan-outs are
/// handled by kind.
/// <para>
/// The walk follows the latest top-level execution of the run's current iteration (by
/// <see cref="ReviewNodeExecution.Sequence"/>): a Pending or Running one is run, a Succeeded or
/// Skipped one is followed along the edge labelled with its outcome (else its unlabelled edge), and
/// a Waiting gate or wait has parked the run. A gate decision (the decision API) or an event
/// (Refresh: push, base-moved, merge, close) completes the parked execution with the decision or
/// event as its outcome and queues the run again. An edge back to the entry node starts a new
/// iteration; an edge with <c>maxIterations</c> ends the run past the limit unless a live overflow gate is configured.
/// </para>
/// <para>
/// Lease: a run is claimed by one conditional UPDATE that moves it from Queued to Running, or takes
/// over a Running run not updated for <c>Review:Executor:LeaseSeconds</c>, so two servers on one
/// database never walk the same run. Every transition renews it. A run whose iterations never pinned
/// a head through a code host (the demo data) is never claimed.
/// </para>
/// <para>
/// A failure is loud: the node is marked Failed with the reason as its summary and the run becomes
/// Failed. Nothing is defaulted. Refresh retries a failed run. Each pass also syncs pending finding
/// responses to the code host (<see cref="ReviewFindingSync"/>).
/// </para>
/// </summary>
public sealed class ReviewWorkflowExecutor(
    IServiceScopeFactory scopes,
    ReviewExecutorSignal signal,
    IOptions<ReviewExecutorSettings> options,
    TimeProvider time,
    ILogger<ReviewWorkflowExecutor> logger, ReviewTriggerSnapshot? triggers = null) : BackgroundService
{
    private const int MaxRunsPerPass = 20;
    private const int MaxStepsPerWalk = 64;
    private readonly MemoryCache _extensionCalls = new(new MemoryCacheOptions { SizeLimit = 64 });

    public override void Dispose()
    {
        base.Dispose();
        _extensionCalls.Dispose();
    }

    /// <summary>The steps this executor implements, for diagnostics and tests.</summary>
    public static IReadOnlyCollection<string> StepNames => ReviewWorkflowSteps.Names;

    private TimeSpan Lease => TimeSpan.FromSeconds(Math.Max(30, options.Value.LeaseSeconds));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("The review workflow executor is disabled (Review:Executor:Enabled).");
            return;
        }

        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "A review workflow executor pass failed; the next poll retries.");
            }

            try
            {
                await signal.WaitAsync(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollSeconds)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass: claims and walks every run with work, oldest update first, then syncs responses. Returns the runs walked.</summary>
    public async Task<int> RunPendingAsync(CancellationToken ct)
    {
        List<Guid> candidates;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var staleBefore = Now() - Lease;
            candidates = await Claimable(db.ReviewRuns.AsNoTracking(), staleBefore)
                .Where(r => r.Iterations.Any(i => i.HeadSha != null))
                .OrderBy(r => r.UpdatedAt)
                .Select(r => r.Id)
                .Take(MaxRunsPerPass)
                .ToListAsync(ct);
        }

        var walked = 0;
        foreach (var runId in candidates)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var emitEvents = scope.ServiceProvider.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true;
            var claimed = await ClaimAsync(db, runId, emitEvents, ct);
            if (claimed != 1)
                continue;
            try
            {
                await WalkAsync(scope.ServiceProvider, runId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Review run {RunId}: the executor failed outside a node", runId);
                await FailRunAsync(runId, $"Executor error: {ex.Message}", ct);
            }

            walked++;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReviewTaskGateway>().ReconcileSupersededAsync(null, ct);
            await scope.ServiceProvider.GetRequiredService<ReviewFindingSync>().SyncAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Review finding sync failed; the next pass retries.");
        }

        return walked;
    }

    /// <summary>
    /// An error outside a node's own handling (a broken graph, a database failure): the running node
    /// and the run are marked Failed from a fresh scope, so the lease does not retry it forever.
    /// </summary>
    private async Task FailRunAsync(Guid runId, string reason, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = Now();
            var emitEvents = scope.ServiceProvider.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await ReviewWalk.LockIterationWriteAsync(db, runId, ct);
            var running = db.ReviewNodeExecutions.Where(n => n.RunId == runId && n.Status == ReviewNodeStatus.Running);
            await ReviewOutboxCapture.UpdateNodesAsync(db, running, emitEvents,
                nodes => nodes.ExecuteUpdateAsync(update => update.SetProperty(n => n.Status, ReviewNodeStatus.Failed)
                    .SetProperty(n => n.Summary, reason).SetProperty(n => n.CompletedAt, now), ct), ct);
            var run = await db.ReviewRuns.SingleOrDefaultAsync(r => r.Id == runId
                && r.Status != ReviewRunStatus.Closed && r.Status != ReviewRunStatus.Merged, ct);
            if (run is not null)
            {
                run.Status = ReviewRunStatus.Failed;
                run.WaitingOn = null;
                run.UpdatedAt = now;
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            await scope.ServiceProvider.GetRequiredService<IEventBus>()
                .PublishToAllAsync(ReviewService.RunChangedEvent, new ReviewRunChangedEvent(runId), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Review run {RunId} could not be marked failed", runId);
        }
    }

    /// <summary>Runs that are queued, or running under a lapsed lease. Parked and finished runs wait for an event.</summary>
    private static IQueryable<ReviewRun> Claimable(IQueryable<ReviewRun> runs, DateTime staleBefore) =>
        runs.Where(r => r.Status == ReviewRunStatus.Queued || (r.Status == ReviewRunStatus.Running && r.UpdatedAt < staleBefore));

    private async Task<int> ClaimAsync(AppDbContext db, Guid runId, bool emitEvents, CancellationToken ct)
    {
        var now = Now();
        var claimable = Claimable(db.ReviewRuns, now - Lease).Where(r => r.Id == runId);
        if (!emitEvents)
            return await claimable.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.Running)
                .SetProperty(r => r.UpdatedAt, now), ct);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var queued = await claimable.Where(r => r.Status == ReviewRunStatus.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.Running).SetProperty(r => r.UpdatedAt, now), ct);
        if (queued == 0)
        {
            var reclaimed = await claimable.Where(r => r.Status == ReviewRunStatus.Running)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdatedAt, now), ct);
            await transaction.CommitAsync(ct);
            return reclaimed;
        }

        var claim = await db.ReviewRuns.Where(r => r.Id == runId).Select(r => new
        {
            r.Status, r.Stage, r.Round, r.DryRun,
            // Use the same frontier ordering as the walk, excluding reviewer children.
            ResumingPoll = r.Nodes
                .Where(n => n.ItemKey == null && !r.Iterations.Any(i => i.Iteration > n.Iteration))
                .OrderByDescending(n => n.Sequence)
                .ThenByDescending(n => n.StartedAt ?? DateTime.MaxValue)
                .Select(n => n.Kind == ReviewNodeKind.FanOut && n.Status == ReviewNodeStatus.Waiting)
                .FirstOrDefault(),
        }).SingleAsync(ct);
        if (!claim.ResumingPoll)
        {
            ReviewOutboxCapture.Enqueue(db, runId, "review.run.status_changed",
                new { status = claim.Status.ToString(), stage = claim.Stage.ToString(), claim.Round, claim.DryRun });
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return queued;
    }

    private async Task WalkAsync(IServiceProvider services, Guid runId, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.Include(r => r.Subject).Include(r => r.Iterations).Include(r => r.Nodes)
            .AsSplitQuery().SingleAsync(r => r.Id == runId, ct);
        var iteration = run.Iterations.MaxBy(i => i.Iteration)
            ?? throw new InvalidOperationException($"Review run {runId} has no iteration.");
        var workflow = await services.GetRequiredService<ReviewWorkflowService>().LoadPinnedAsync(db, run.WorkflowRevisionId, ct);
        var calls = _extensionCalls.GetOrCreate((runId, iteration.Iteration), entry =>
        {
            entry.Size = 1;
            entry.SlidingExpiration = TimeSpan.FromMinutes(30);
            return new ReviewExtensionCallCache();
        });
        var walk = new ReviewWalk(services, db, run, iteration, workflow, time) { ExtensionCalls = calls!, PinTemplates = true };

        try
        {
            await WalkStepsAsync(walk, workflow, runId, ct);
        }
        catch (RunFinishedUnderWalkException)
        {
            logger.LogInformation("Review run {RunId} was closed or merged during its walk; the walk's changes were discarded.", runId);
        }
    }

    private async Task WalkStepsAsync(ReviewWalk walk, WorkflowDefinition workflow, Guid runId, CancellationToken ct)
    {
        for (var step = 0; step < MaxStepsPerWalk; step++)
        {
            if (walk.GraphSwitched)
                return;
            if (await SupersededAsync(walk, ct))
                return;

            var frontier = walk.Frontier();
            if (frontier is null)
            {
                var entry = workflow.Node(walk.EntryNodeId)!;
                walk.NewExecution(entry.Id, entry.Kind);
                continue;
            }

            var node = workflow.Node(frontier.NodeId)
                ?? throw new InvalidOperationException($"Workflow '{workflow.Name}' has no node '{frontier.NodeId}'.");
            switch (frontier.Status)
            {
                case ReviewNodeStatus.Pending:
                case ReviewNodeStatus.Running:
                case ReviewNodeStatus.Waiting when node.Kind == ReviewNodeKind.FanOut:
                    if (!await StepAsync(walk, node, frontier, ct))
                        return;
                    break;
                case ReviewNodeStatus.Waiting:
                    await ParkAgainAsync(walk, node, ct);
                    return;
                case ReviewNodeStatus.Succeeded:
                case ReviewNodeStatus.Skipped:
                case ReviewNodeStatus.FailedContinued:
                    // A merge gate's approve is "merge it": the PR was approved before the gate opened.
                    if (node.Kind == ReviewNodeKind.Gate && frontier.Outcome == ReviewGateRule.ApproveOutcome && ReviewDecideSteps.GateKindOf(node) != ReviewGateKind.MergeGate)
                        await ReviewDecideSteps.ApplyGateApprovalAsync(walk, frontier, ct);
                    if (!await FollowAsync(walk, node, frontier, ct))
                        return;
                    break;
                default:
                    walk.Run.Status = ReviewRunStatus.Failed;
                    walk.Run.WaitingOn = null;
                    walk.Run.UpdatedAt = Now();
                    await SaveAndPublishAsync(walk, ct);
                    return;
            }
        }

        throw new InvalidOperationException($"Review run {runId} did not park within {MaxStepsPerWalk} steps.");
    }

    /// <summary>Runs one node. False when the walk stops: the node failed, parked the run, or is polling.</summary>
    private async Task<bool> StepAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var now = Now();
        execution.Kind = node.Kind;
        execution.StartedAt ??= now;
        if (execution.Status != ReviewNodeStatus.Waiting)
        {
            execution.CompletedAt = null;
            execution.Outcome = null;
            execution.Summary = null;
            execution.Warnings = null;
        }

        execution.Status = ReviewNodeStatus.Running;
        walk.Run.Status = ReviewRunStatus.Running;
        walk.Run.Stage = StageOf(node, walk.Run.Stage);
        walk.Run.WaitingOn = ReviewWaitingOn.Bot;
        walk.Run.UpdatedAt = now;
        await SaveAndPublishAsync(walk, ct);

        var isVerify = node.Run == ReviewPublishConfiguration.VerifyStep;
        Func<TimeSpan>? verifyTimeRemaining = null;
        using var verifyDeadline = isVerify ? StartVerifyDeadline(now + Lease, out verifyTimeRemaining) : null;
        walk.VerifyDeadline = verifyDeadline?.Token ?? default;
        walk.VerifyTimeRemaining = verifyTimeRemaining;
        NodeResult result;
        walk.Warnings.Clear();
        walk.TemplateRender = null;
        // GitHub #118: the step's model calls see the run's cache directive; good answers are stored after the step.
        // GitHub #136: the execution is the origin stamped on the answers this step stores.
        var cacheContext = new Cache.ReviewModelCacheContext(walk.Run.Id, walk.Run.DryRun, walk.Run.ModelCache, execution.Id, execution.NodeId,
            execution.ItemKey, execution.Iteration);
        var runId = walk.Run.Id;
        try
        {
            using (ReviewModelCallArtifacts.Enter(walk.Services.GetService<IReviewArtifactStore>(),
                ReviewArtifactLocation.For(walk.Run, execution),
                walk.Services.GetService<IOptions<ReviewArtifactSettings>>()?.Value.ExcludePullRequestText == true,
                walk.Services.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true ? RecordModelCallAsync : null,
                walk.VerifyDeadline))
            using (Cache.ReviewModelCacheScope.Enter(cacheContext))
                result = await RunNodeAsync(walk, node, execution, ct);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            var interruptedCalls = isVerify && ex is CompletionChainCanceledException chain ? chain.Calls : [];
            await ReleaseAsync(walk, execution, interruptedCalls);
            throw;
        }
        catch (Exception ex)
        {
            if (ex is not (CodeHostException or DecisionChainException or ReviewAgentRunnerException))
                logger.LogError(ex, "Review run {RunId} node {NodeId} threw", walk.Run.Id, node.Id);
            result = NodeResult.Fail(ex is CodeHostException ? $"Code host: {ex.Message}" : ex.Message);
        }

        async Task RecordModelCallAsync(Guid? callId, object data)
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReviewOutboxDispatcher>()
                .CaptureModelCallAsync(runId, callId, data, walk.VerifyDeadline);
        }

        using var evidenceBudget = isVerify ? CancellationTokenSource.CreateLinkedTokenSource(ct, walk.VerifyDeadline) : null;
        if (walk.Services.GetService<Cache.ReviewModelCache>() is { } modelCache)
            await RetainOptionalEvidenceAsync(token => modelCache.CommitAsync(cacheContext, token));
        if (cacheContext.Summary() is { } cached)
        {
            execution.CacheStatus = cached.Status;
            execution.CacheKey = cached.Key;
            execution.CacheSavedUsd = cached.SavedUsd;
        }

        if (await SupersededAsync(walk, ct))
            return false;

        if (walk.TemplateRender is { } render && walk.Services.GetService<IReviewArtifactStore>() is { Enabled: true } artifactStore
            && walk.Services.GetService<IOptions<ReviewArtifactSettings>>()?.Value.ExcludePullRequestText != true)
        {
            var snapshot = ReviewWalk.ToJson(render);
            if (System.Text.Encoding.UTF8.GetByteCount(snapshot) <= artifactStore.MaxBytes)
                await RetainOptionalEvidenceAsync(token => artifactStore.WriteAsync(
                    ReviewArtifactLocation.For(walk.Run, execution), 1, ReviewArtifactParts.TemplateRender, snapshot, token));
        }

        // onFailure: continue (Review:Policy:OnFailure or the workflow) turns a failure into a fallback:
        // the run goes on along the node's fallback output, else its unlabelled edge.
        if (result.Kind == NodeResultKind.Failed && walk.ContinuesOnFailure(node))
            result = new NodeResult(NodeResultKind.Succeeded, ReviewWorkflowRouting.FailureOutcome(node), "Continued without this step.", result.Output, result.Usage)
            {
                Degraded = result.Summary,
            };

        now = Now();
        execution.Outcome = result.Outcome;
        execution.Summary = result.Degraded is { } degraded
            ? $"Failed, continued (onFailure: continue): {degraded}\n{result.Summary}"
            : result.Summary;
        execution.Warnings = walk.Warnings.Count > 0 ? walk.Warnings.ToArray() : null;
        // Already-open browser bundles read refused statuses from the summary.
        if (execution.Warnings is { } warnings)
            execution.Summary = $"{execution.Summary}\n{string.Join("\n", warnings)}";
        // GitHub #104 answer traces and GitHub #128 chain calls (Decision and Completion only) ride beside the step's output.
        if (NodeDecisionFields.StoredOutput(execution.Kind, result.Output, result.Usage, isVerify ? execution : null) is { } stored)
            execution.OutputJson = stored;
        // GitHub #136: the step's cache lookups (key manifests) and the reason for a miss or hit ride beside the output too.
        if (cacheContext.Lookups is { Count: > 0 } lookups)
            await RetainOptionalEvidenceAsync(token =>
                Cache.ReviewModelCacheExplainer.AttachAsync(walk.Db, walk.Run.Subject, execution, lookups, now, logger, token));
        if (result.Usage is { } usage)
            RecordUsage(walk, execution, usage, append: isVerify);

        walk.Run.UpdatedAt = now;
        var proceed = false;
        switch (result.Kind)
        {
            case NodeResultKind.Succeeded:
            case NodeResultKind.Skipped:
                execution.Status = result.Degraded is not null ? ReviewNodeStatus.FailedContinued
                    : result.Kind == NodeResultKind.Succeeded ? ReviewNodeStatus.Succeeded
                    : ReviewNodeStatus.Skipped;
                execution.CompletedAt = now;
                if (result.FinalStatus is { } finalStatus)
                {
                    Finish(walk.Run, finalStatus, now);
                    break;
                }
                if (walk.Run.Status is not (ReviewRunStatus.Running or ReviewRunStatus.Approved))
                    walk.Run.Status = ReviewRunStatus.Running;
                proceed = true;
                break;
            case NodeResultKind.Waiting:
                execution.Status = ReviewNodeStatus.Waiting;
                Park(walk.Run, result.Park!);
                break;
            case NodeResultKind.Polling:
                execution.Status = ReviewNodeStatus.Waiting;
                walk.Run.Status = ReviewRunStatus.Queued;
                walk.Run.WaitingOn = ReviewWaitingOn.Bot;
                break;
            default:
                execution.Status = ReviewNodeStatus.Failed;
                execution.CompletedAt = now;
                walk.Run.Status = ReviewRunStatus.Failed;
                walk.Run.WaitingOn = null;
                logger.LogWarning("Review run {RunId} failed at {NodeId}: {Reason}", walk.Run.Id, node.Id, result.Summary);
                await ReportFailureAsync(walk, node, result.Summary, ct);
                break;
        }

        if (walk.Services.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true)
            CaptureNodeEffects(walk.Db, execution, result.Output);

        await SaveAndPublishAsync(walk, ct);
        return proceed;

        async Task RetainOptionalEvidenceAsync(Func<CancellationToken, Task> retain)
        {
            if (walk.VerifyDeadline.IsCancellationRequested && !ct.IsCancellationRequested)
                return;

            try
            {
                await retain(evidenceBudget?.Token ?? ct);
            }
            catch (OperationCanceledException) when (walk.VerifyDeadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Spend and the terminal result still have to be committed inside the remaining lease.
            }
        }
    }

    internal static void CaptureNodeEffects(AppDbContext db, ReviewNodeExecution execution, object? output)
    {
        switch (output)
        {
            case ApprovalVerdict approval:
                ReviewOutboxCapture.Enqueue(db, execution.RunId, "review.needs_human.decided",
                    new { execution.NodeId, execution.Iteration, needed = approval.Required, approval.Reasons, approval.PolicySource });
                break;
            case SimpleChangeOutput simple:
                ReviewOutboxCapture.Enqueue(db, execution.RunId,
                    simple.Simple ? "review.simple_change.matched" : "review.simple_change.rejected",
                    new
                    {
                        execution.NodeId, execution.Iteration, simple.PolicySource, simple.RuleIds,
                        simple.Broken,
                        files = simple.Files.Select(file => new { file.Path, file.RuleId, file.Keys, file.Values }),
                        mismatches = simple.Mismatches?.Select(m => new { m.RuleId, m.Path, m.Key, m.Value, m.Kind, m.RequiresHuman }),
                    });
                break;
            case VerifyOutput verify:
                foreach (var (drop, index) in verify.Dropped.Select((drop, index) => (drop, index)))
                    ReviewOutboxCapture.Enqueue(db, execution.RunId, "review.finding.dropped_by_verifier",
                        new
                        {
                            executionId = execution.Id, execution.NodeId, execution.Iteration, index,
                            drop.Group, drop.Check, drop.File, drop.Line, drop.Anchor, drop.VerifierProbability,
                        });
                break;
        }
    }

    /// <summary>
    /// A failed run says so on the PR, so its review status does not stay pending. Best effort: the
    /// run has already failed, so a refused status changes nothing.
    /// </summary>
    private async Task ReportFailureAsync(ReviewWalk walk, WorkflowNode node, string reason, CancellationToken ct)
    {
        try
        {
            var text = $"Failed at {node.Id}: {reason}".ReplaceLineEndings(" ");
            await walk.SetStatusAsync(ReviewWalk.ReviewStatusContext, CodeHostStatusState.Error, text.Length <= 140 ? text : text[..137] + "...", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation("Review run {RunId}: the failure status was not posted: {Reason}", walk.Run.Id, ex.Message);
        }
    }

    private static Task<NodeResult> RunNodeAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (walk.Run.DryRun && StageOf(node, ReviewStage.Done) == ReviewStage.BranchMaintenance)
            return Task.FromResult(NodeResult.Stop(ReviewRunStatus.Closed, "dry-run-complete",
                $"Dry run: stopped before branch maintenance at {node.Id}."));

        if (ReviewPublishConfiguration.HasInvalidKind(node))
            return Task.FromResult(NodeResult.Fail(ReviewPublishConfiguration.KindError));

        return ReviewWorkflowSteps.Resolve(node) is { } step
            ? step.Run(walk, node, execution, ct)
            : Task.FromResult(NodeResult.Fail($"The executor has no step for '{node.Run ?? node.Id}' ({node.Kind})."));
    }

    /// <summary>
    /// Follows the edge for the execution's outcome. A back edge into the entry node starts the next
    /// iteration. Past an edge's <c>maxIterations</c>, a live run may open a configured overflow gate.
    /// Returns false when the walk ends.
    /// </summary>
    private async Task<bool> FollowAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var edges = walk.Workflow.Edges.Where(e => e.From == node.Id).ToList();
        var outcome = execution.Outcome;
        var edge = ReviewWorkflowRouting.NextEdge(edges, outcome);
        if (edge is null)
        {
            if (ReviewWorkflowRouting.TerminalStatus(outcome) is { } status)
            {
                Finish(walk.Run, status, Now());
                await SaveAndPublishAsync(walk, ct);
                return false;
            }

            execution.Status = ReviewNodeStatus.Failed;
            execution.Summary = $"{execution.Summary}\nNo edge leaves '{node.Id}' for outcome '{outcome ?? "(none)"}'.".Trim();
            walk.Run.Status = ReviewRunStatus.Failed;
            walk.Run.WaitingOn = null;
            walk.Run.UpdatedAt = Now();
            await SaveAndPublishAsync(walk, ct);
            return false;
        }

        var target = edge.To;
        string? overflowReason = null;
        if (edge.MaxIterations is { } max)
        {
            var traversals = walk.Run.Nodes.Count(n => n.NodeId == node.Id && n.ItemKey == null && n.Status is ReviewNodeStatus.Succeeded or ReviewNodeStatus.FailedContinued
                && ReviewWorkflowRouting.NextEdge(edges, n.Outcome) == edge);
            if (traversals > max)
            {
                overflowReason = $"{edge.From} -> {edge.To} passed its limit of {max} iterations (D-2)";
                if (walk.Run.DryRun || edge.Overflow is null)
                {
                    execution.Outcome = "loop-limit";
                    execution.Summary = $"{execution.Summary}\nLoop limit reached: {overflowReason}.".Trim();
                    Finish(walk.Run, ReviewRunStatus.Closed, Now());
                    await SaveAndPublishAsync(walk, ct);
                    return false;
                }

                target = edge.Overflow;
            }
        }

        if (target == walk.EntryNodeId)
        {
            await StartIterationAsync(walk, node, outcome, ct);
        }
        else
        {
            var next = walk.Workflow.Node(target) ?? throw new InvalidOperationException($"Workflow '{walk.Workflow.Name}' has no node '{target}'.");
            var created = walk.NewExecution(next.Id, next.Kind);
            if (overflowReason is not null)
                created.OutputJson = ReviewWalk.ToJson(new GateOutput(Guid.Empty, [overflowReason]));
        }

        walk.Run.UpdatedAt = Now();
        await SaveAndPublishAsync(walk, ct);
        return true;
    }

    /// <summary>
    /// A back edge into intake: the next iteration (design 3.2). A push or another round is the next
    /// round; a recheck or an affected base drift re-reviews in the same round.
    /// </summary>
    private async Task StartIterationAsync(ReviewWalk walk, WorkflowNode from, string? outcome, CancellationToken ct)
    {
        var run = walk.Run;
        var trigger = ReviewWorkflowRouting.IterationTrigger(from, outcome);
        run.BehindHeadSha = null;
        run.BehindSince = null;
        if (trigger is "push" or "another-round")
            run.Round += 1;
        if (trigger == "another-round")
            run.BotOnlyRounds = 0;
        var number = Math.Max(run.Nodes.Select(n => n.Iteration).DefaultIfEmpty(0).Max(), run.Iterations.Select(i => i.Iteration).DefaultIfEmpty(0).Max()) + 1;
        var iteration = new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = number, Round = run.Round, Trigger = trigger, StartedAt = Now() };
        walk.Db.ReviewIterations.Add(iteration);
        if (!run.Iterations.Contains(iteration))
            run.Iterations.Add(iteration);
        walk.MoveTo(iteration);
        var entry = walk.Workflow.Node(walk.EntryNodeId)!;
        walk.NewExecution(entry.Id, entry.Kind);
        run.Status = ReviewRunStatus.Running;
        run.Stage = ReviewStage.Intake;
        run.WaitingOn = ReviewWaitingOn.Bot;

        // GH-62 S4: a revision saved for this run's next round is pinned as that round starts. Every graph's entry is
        // `intake` (the S3 entry guard), so the pending intake execution is valid in both; this walk stops and the run is
        // queued, so the next walk loads the new graph.
        if (trigger is "push" or "another-round" && run.PendingWorkflowRevisionId is { } pending)
        {
            var revision = await walk.Db.ReviewWorkflowRevisions.AsNoTracking().Where(w => w.Id == pending)
                .Select(w => new { w.Id, w.Name, w.Hash }).FirstOrDefaultAsync(ct);
            run.PendingWorkflowRevisionId = null;
            if (revision is not null)
            {
                (run.WorkflowRevisionId, run.WorkflowName, run.WorkflowHash) = (revision.Id, revision.Name, revision.Hash);
                run.Status = ReviewRunStatus.Queued;
                walk.GraphSwitched = true;
            }
        }
    }

    /// <summary>A queued run whose frontier is still a parked gate or wait (no event yet): parks it again.</summary>
    private async Task ParkAgainAsync(ReviewWalk walk, WorkflowNode node, CancellationToken ct)
    {
        Park(walk.Run, node.Kind == ReviewNodeKind.Gate
            ? new ParkState(ReviewRunStatus.AtGate, ReviewStage.HumanGate, ReviewWaitingOn.Humans)
            : node.ListParam("on").Contains("merge")
                ? new ParkState(ReviewRunStatus.AwaitingMerge, ReviewStage.BranchMaintenance, ReviewWaitingOn.Author)
                : new ParkState(ReviewRunStatus.AwaitingFixes, ReviewStage.AwaitingFixes, ReviewWaitingOn.Author));
        walk.Run.UpdatedAt = Now();
        await SaveAndPublishAsync(walk, ct);
    }

    private static void Park(ReviewRun run, ParkState park)
    {
        run.Status = park.Status;
        run.Stage = park.Stage;
        run.WaitingOn = park.WaitingOn;
    }

    /// <summary>Marks a run terminal and clears its waiting state.</summary>
    public static void Finish(ReviewRun run, ReviewRunStatus status, DateTime now)
    {
        run.Status = status;
        run.Stage = ReviewStage.Done;
        run.WaitingOn = null;
        run.UpdatedAt = now;
    }

    /// <summary>
    /// True when the run moved on under this walk: a newer iteration (a Refresh saw a push) or a
    /// status this executor did not set. The running node is marked Skipped and the walk ends.
    /// </summary>
    private async Task<bool> SupersededAsync(ReviewWalk walk, CancellationToken ct)
    {
        var current = await walk.Db.ReviewRuns.AsNoTracking().Where(r => r.Id == walk.Run.Id)
            .Select(r => new { r.Status, Latest = r.Iterations.Max(i => i.Iteration) })
            .SingleAsync(ct);
        if (current.Latest <= walk.Iteration.Iteration && current.Status is ReviewRunStatus.Running or ReviewRunStatus.Approved)
            return false;

        var advanced = current.Latest > walk.Iteration.Iteration;
        var summary = advanced ? $"superseded by iteration {current.Latest}" : $"stopped: the run is {current.Status}";
        var now = Now();
        // Use the persisted status so a stale executor cannot replace a refresh's retirement.
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var emitEvents = scope.ServiceProvider.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await ReviewWalk.LockIterationWriteAsync(db, walk.Run.Id, ct);
        var retiring = db.ReviewNodeExecutions
            .Where(node => node.RunId == walk.Run.Id && node.Iteration == walk.Iteration.Iteration
                && (node.Status == ReviewNodeStatus.Running
                    || advanced && node.Kind == ReviewNodeKind.Agent && node.ItemKey != null
                    && (node.Status == ReviewNodeStatus.Pending || node.Status == ReviewNodeStatus.Waiting)));
        var updated = await ReviewOutboxCapture.UpdateNodesAsync(db, retiring, emitEvents,
            nodes => nodes.ExecuteUpdateAsync(update => update
                .SetProperty(node => node.Status, ReviewNodeStatus.Skipped)
                .SetProperty(node => node.Outcome, node => advanced && node.Kind == ReviewNodeKind.Agent && node.ItemKey != null
                    ? ReviewNodeExecution.SupersededOutcome : node.Outcome)
                .SetProperty(node => node.CompletedAt, now)
                .SetProperty(node => node.Summary, summary), ct), ct);
        if (emitEvents && updated > 0)
            await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (updated > 0)
            await PublishAsync(walk, ct);

        return true;
    }

    private CancellationTokenSource StartVerifyDeadline(DateTime leaseExpiry, out Func<TimeSpan> timeRemaining)
    {
        // Reserve time for the seat's bounded cancellation and the final database write.
        var started = time.GetTimestamp();
        var budget = leaseExpiry - Now() - TimeSpan.FromSeconds(15);
        timeRemaining = () => budget - time.GetElapsedTime(started);
        var remaining = timeRemaining();
        if (remaining > TimeSpan.Zero)
            return new CancellationTokenSource(remaining, time);

        var expired = new CancellationTokenSource();
        expired.Cancel();
        return expired;
    }

    private static void RecordUsage(ReviewWalk walk, ReviewNodeExecution execution, NodeUsage usage, bool append)
    {
        execution.Provider = usage.Provider;
        execution.Model = usage.Model;
        execution.Transport = usage.Transport;
        execution.InputTokens = (append ? execution.InputTokens : 0) + usage.InputTokens;
        execution.OutputTokens = (append ? execution.OutputTokens : 0) + usage.OutputTokens;
        execution.CostUsd = (append ? execution.CostUsd : 0m) + usage.CostUsd;
        execution.CostBasis = usage.CostBasis;
        walk.Run.CostUsd += usage.CostUsd;
    }

    /// <summary>Commits interrupted Verify charges together with the Pending/Queued handoff.</summary>
    private async Task ReleaseAsync(ReviewWalk walk, ReviewNodeExecution execution, IReadOnlyList<DecisionCall> interruptedCalls)
    {
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (interruptedCalls.Count > 0)
            {
                var usage = NodeUsage.From(interruptedCalls, interruptedCalls.Sum(call => call.CostUsd)) with
                {
                    Provider = null, Model = null, Transport = null, CostBasis = "actual",
                };
                execution.OutputJson = NodeDecisionFields.Write(null, [], interruptedCalls, execution);
                RecordUsage(walk, execution, usage, append: true);
            }
            execution.Status = ReviewNodeStatus.Pending;
            walk.Run.Status = ReviewRunStatus.Queued;
            await walk.SaveIfOpenAsync(budget.Token);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Review run {RunId} was not released on shutdown; its lease will lapse", walk.Run.Id);
        }
    }

    private static ReviewStage StageOf(WorkflowNode node, ReviewStage current) => (node.Kind, node.Run) switch
    {
        (_, "Intake" or "Delta" or "FixVerify" or "FileConventions" or "SimpleChange") => ReviewStage.Intake,
        (_, "Categorise") => ReviewStage.Categorise,
        (_, "SelectChecks" or "GroupChecks" or "BuildPacks") => ReviewStage.Select,
        (ReviewNodeKind.FanOut or ReviewNodeKind.Agent, _) => ReviewStage.Review,
        (_, "CollateFindings") => ReviewStage.Collate,
        (_, "VerifyFindings") => ReviewStage.Verify,
        (ReviewNodeKind.Prompt, _) or (_, "Publish" or "RouteAfterRound") => ReviewStage.Publish,
        (_, "NeedsHumanApproval" or "BotApprove") => ReviewStage.Approval,
        (ReviewNodeKind.Gate, _) => ReviewStage.HumanGate,
        (_, "RecordBaseDrift") => ReviewStage.AwaitingFixes,
        (_, "CheckBaseMoved" or "BaseDriftCheck" or "UpdateBranch" or "Merge") => ReviewStage.BranchMaintenance,
        _ => current,
    };

    /// <summary>
    /// Saves and publishes a transition. A run closed or merged under the walk keeps that status: its
    /// changes are discarded and the walk stops (GH-56 D-6), so no further node, and no code host
    /// write, starts after a close.
    /// </summary>
    private async Task SaveAndPublishAsync(ReviewWalk walk, CancellationToken ct)
    {
        if (!await walk.SaveIfOpenAsync(ct))
            throw new RunFinishedUnderWalkException();
        if (walk.Run.Status is ReviewRunStatus.Closed or ReviewRunStatus.Merged)
            triggers?.TrackingChanged();
        await CaptureEvalStateAsync(walk, ct);
        await PublishAsync(walk, ct);
    }

    private static async Task CaptureEvalStateAsync(ReviewWalk walk, CancellationToken ct)
    {
        var run = walk.Run;
        if (run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running
            || ReviewEvals.ParseTrigger(run.Iterations.FirstOrDefault(i => i.Iteration == 1)?.Trigger) is null
            || walk.Services.GetService<IReviewArtifactStore>() is not { Enabled: true } artifacts
            || ReviewEvalArtifactReplay.Location(run) is not { } location)
            return;

        try
        {
            var findings = await walk.Db.ReviewFindings.AsNoTracking().Where(f => f.RunId == run.Id).ToListAsync(ct);
            var selected = ReviewWalk.Output<SelectOutput>(run.Nodes.Where(n => n.NodeId == "select"
                && n.Kind == ReviewNodeKind.Decision && n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null)
                .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).FirstOrDefault())?.Selected ?? [];
            var verifyIds = walk.Workflow.Nodes.Where(n => n.Run == "VerifyFindings").Select(n => n.Id).ToHashSet();
            var state = ReviewEvalArtifactReplay.Project(run, findings, selected,
                ReviewEvalArtifactReplay.Decisions(run.Nodes.Where(n => verifyIds.Contains(n.NodeId))),
                run.Nodes.Sum(n => n.CacheSavedUsd));
            state = ReviewEvalArtifactReplay.WithPackEvidence(state, run,
                run.Nodes.Where(n => walk.Workflow.Node(n.NodeId)?.Run == ReviewWorkflowSteps.BuildPacks));
            var exclude = walk.Services.GetService<IOptions<ReviewArtifactSettings>>()?.Value.ExcludePullRequestText == true;
            await ReviewEvalArtifactReplay.SaveAsync(artifacts, location, state, exclude, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            walk.Services.GetRequiredService<ILogger<ReviewWorkflowExecutor>>().LogWarning(
                "Could not retain eval state for {RunId}: {ErrorType}", run.Id, ex.GetType().Name);
        }
    }

    /// <summary>The run was closed or merged while this walk ran; the walk ends without saving.</summary>
    private sealed class RunFinishedUnderWalkException : Exception;

    private static Task PublishAsync(ReviewWalk walk, CancellationToken ct) =>
        walk.Services.GetRequiredService<IEventBus>()
            .PublishToAllAsync(ReviewService.RunChangedEvent, new ReviewRunChangedEvent(walk.Run.Id), ct);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
