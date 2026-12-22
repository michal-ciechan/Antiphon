using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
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
/// a head through a code host (the demo data) is never claimed. CARD-2309: each claim writes its own id
/// (<see cref="ReviewRun.ExecutorClaimId"/>) and every commit of the walk checks it under the run's write lock, so an
/// executor whose lease another executor took over commits nothing and ends quietly.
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
    ILogger<ReviewWorkflowExecutor> logger,
    ReviewTriggerSnapshot? triggers = null,
    IOptions<ReviewEvalBudgetSettings>? budget = null,
    ReviewActivationEvalGate? activation = null) : BackgroundService
{
    private readonly IOptions<ReviewEvalBudgetSettings>? _evalBudget = budget;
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
        // CARD-2493: Review:Executor is live. Enabled, PollSeconds and LeaseSeconds are read every tick, so turning the executor on or
        // off, or changing its cadence, needs no restart; while it is off a tick claims nothing.
        await Task.Yield();
        bool? enabled = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var on = options.Value.Enabled;
            if (on != enabled && (enabled is not null || !on))
                logger.LogInformation(on
                    ? "The review workflow executor is enabled (Review:Executor:Enabled)."
                    : "The review workflow executor is disabled (Review:Executor:Enabled).");
            enabled = on;
            if (on)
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
            var store = scope.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>();
            var staleBefore = Now() - Lease;
            candidates = await store.ClaimableRunIdsAsync(staleBefore, ct);
        }

        var settings = _evalBudget?.Value;
        var walked = settings is not null && (settings.MaxConcurrent > 1 || settings.MaxSuiteUsd is not null)
            ? await BudgetedPassAsync(candidates, settings, ct)
            : await OneAtATimeAsync(candidates, ct);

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

        if (activation is { Enabled: true })
            await activation.AdvanceAsync(ct);
        return walked;
    }

    /// <summary>The default pass: one claim, then its walk, before the next candidate. No spend query.</summary>
    private async Task<int> OneAtATimeAsync(List<Guid> candidates, CancellationToken ct)
    {
        var walked = 0;
        foreach (var runId in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (await ClaimAndWalkAsync(runId, ct))
                walked++;
        }

        return walked;
    }

    /// <summary>
    /// GitHub #94: eval cases that share an id share a window of at most <see cref="ReviewEvalBudgetSettings.MaxConcurrent"/>.
    /// Spend is read immediately before each claim. A null eval id is walked alone and is not spend-queried.
    /// </summary>
    private async Task<int> BudgetedPassAsync(List<Guid> candidates, ReviewEvalBudgetSettings budget, CancellationToken ct)
    {
        // A refused count of 0 would never fill a window and would spin.
        var cap = Math.Max(1, budget.MaxConcurrent);
        var walked = 0;
        var index = 0;
        while (index < candidates.Count)
        {
            ct.ThrowIfCancellationRequested();
            var evalId = await EvalIdOfAsync(candidates[index], ct);
            if (evalId is null)
            {
                if (await ClaimIfAdmittedAsync(candidates[index], ReviewEvalBudget.Walk, ct) is { } claimed && await WalkClaimedAsync(claimed.RunId, claimed.ClaimId, ct))
                    walked++;
                index++;
                continue;
            }

            var window = new List<Guid>();
            while (index < candidates.Count && window.Count < cap)
            {
                var nextId = await EvalIdOfAsync(candidates[index], ct);
                if (!string.Equals(nextId, evalId, StringComparison.Ordinal))
                    break;
                window.Add(candidates[index]);
                index++;
            }

            var admitted = new List<(Guid RunId, Guid ClaimId)>();
            foreach (var runId in window)
            {
                var spent = await TerminalSpendOfAsync(evalId, ct);
                var decision = ReviewEvalBudget.Admit(spent, budget.MaxSuiteUsd, cap);
                if (await ClaimIfAdmittedAsync(runId, decision, ct) is { } id)
                    admitted.Add(id);
            }

            foreach (var (runId, claimId) in admitted)
            {
                if (await WalkClaimedAsync(runId, claimId, ct))
                    walked++;
            }
        }

        return walked;
    }

    /// <summary>Claims when admitted. A skip of a still-queued case does not walk it, including when the skip lost the race.</summary>
    private async Task<(Guid RunId, Guid ClaimId)?> ClaimIfAdmittedAsync(Guid runId, string decision, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IReviewWorkflowExecutorStore>();
        if (decision == ReviewEvalBudget.Skip)
        {
            var state = await store.ClaimStateAsync(runId, ct);
            if (state.Status == ReviewRunStatus.Running)
            {
                var events = services.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true;
                var (claimed, claimId) = await ClaimAsync(services, runId, events, ct);
                return claimed == 1 ? (runId, claimId) : null;
            }

            if (state.Status == ReviewRunStatus.Queued)
            {
                await store.SkipQueuedAsync(runId, Now(), ct);
                return null;
            }

            return null;
        }

        var emitEvents = services.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true;
        var (admittedClaim, admittedId) = await ClaimAsync(services, runId, emitEvents, ct);
        return admittedClaim == 1 ? (runId, admittedId) : null;
    }

    private async Task<string?> EvalIdOfAsync(Guid runId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>().EvalIdAsync(runId, ct);
    }

    private async Task<decimal> TerminalSpendOfAsync(string evalId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>().TerminalSpendAsync(evalId, ct);
    }

    /// <summary>One claim then its walk, on one scope. Returns whether the run was walked.</summary>
    private async Task<bool> ClaimAndWalkAsync(Guid runId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var emitEvents = scope.ServiceProvider.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true;
        var (claimed, claimId) = await ClaimAsync(scope.ServiceProvider, runId, emitEvents, ct);
        if (claimed != 1)
            return false;
        return await WalkOnScopeAsync(scope.ServiceProvider, runId, claimId, ct);
    }

    private async Task<bool> WalkClaimedAsync(Guid runId, Guid claimId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await WalkOnScopeAsync(scope.ServiceProvider, runId, claimId, ct);
    }

    private async Task<bool> WalkOnScopeAsync(IServiceProvider services, Guid runId, Guid claimId, CancellationToken ct)
    {
        try
        {
            await WalkAsync(services, runId, claimId, ct);
        }
        catch (ApprovalPendingException pending)
        {
            if (pending.InnerException is { } error)
                logger.LogWarning(error, "Review run {RunId} will resume required status delivery after lease expiry", runId);
            else
                logger.LogInformation("Review run {RunId} will resume after required status delivery", runId);
        }
        catch (RunFinishedUnderWalkException finished)
        {
            logger.LogInformation("Review run {RunId} finished during its walk. The walk's changes were discarded.", runId);
            if (finished.Payment is { } payment)
                await SettleLatePaymentAsync(payment, "run completion", ct);
        }
        catch (ClaimLostException lost)
        {
            // CARD-2309: another executor took the lease over; the run goes on under its new owner, so it is not failed.
            logger.LogInformation("Review run {RunId}: another executor took over its claim; this walk's changes were discarded.", runId);
            if (lost.Payment is { } payment)
                await SettleLatePaymentAsync(payment, "takeover", ct);
        }
        catch (VerifyPaymentSaveException ex)
        {
            // Recovery outlives caller cancellation. Failure recording gets a separate budget and rechecks
            // the claim under a new lock because another executor may take over between the two transactions.
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var (outcome, takenOver) = await RecoverPaymentAsync(ex.Payment, recovery.Token);
            logger.LogError(ex, "Review run {RunId}: uncertain verifier payment {AttemptId}, settlement {Outcome}, stopping the walk",
                runId, ex.Payment.AttemptId, outcome);
            if (!takenOver)
            {
                using var failure = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await FailRunAsync(runId, claimId, ex.Message, ex.Payment.ExecutionId, failure.Token);
                }
                catch (OperationCanceledException timeout) when (failure.IsCancellationRequested)
                {
                    logger.LogError(timeout, "Review run {RunId}: failure recording timed out", runId);
                }
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Review run {RunId}: the executor failed outside a node", runId);
            await FailRunAsync(runId, claimId, $"Executor error: {ex.Message}", null, ct);
        }

        return true;
    }

    private async Task SettleLatePaymentAsync(VerifyPayment payment, string reason, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var (outcome, _) = await RecoverPaymentAsync(payment, budget.Token);
        if (outcome == VerifySettlement.Unresolved)
            logger.LogError("Review run {RunId}: late attempt {AttemptId} spent {CostUsd} USD, settlement {Outcome}",
                payment.RunId, payment.AttemptId, payment.CostUsd, outcome);
        else
            logger.LogWarning("Review run {RunId}: attempt {AttemptId} spent {CostUsd} USD after {Reason}, "
                + "added to the run total ({Outcome})", payment.RunId, payment.AttemptId, payment.CostUsd, reason, outcome);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Settle one live finish under an independent budget. A successor owns every field except the run's spend.</summary>
    internal async Task<(VerifySettlement Outcome, bool TakenOver)> RecoverPaymentAsync(VerifyPayment payment, CancellationToken ct)
    {
        if (!payment.IsValid)
            return (VerifySettlement.Unresolved, false);

        var takenOver = false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var work = services.GetRequiredService<IUnitOfWork>();
            var store = services.GetRequiredService<IReviewWorkflowExecutorStore>();
            await using var transaction = await work.BeginAsync(ct, joinExisting: false);
            await services.GetRequiredService<IReviewWalkStore>().LockRunWriteAsync(payment.RunId, ct);
            var (run, receipt) = await store.ReadVerifyPaymentAsync(payment, ct);
            if (run?.ExecutorClaimId is not { } claim || claim == Guid.Empty)
                return (VerifySettlement.Unresolved, false);
            takenOver = claim != payment.ClaimId;
            if (receipt is not null)
            {
                var matches = receipt.RunId == payment.RunId && receipt.ExecutionId == payment.ExecutionId
                    && receipt.ClaimId == payment.ClaimId && receipt.CostUsd == payment.CostUsd;
                return (matches ? VerifySettlement.AlreadyRecorded : VerifySettlement.Unresolved, takenOver);
            }

            // The original writer could only have committed the money together with this key.
            await store.StageVerifyPaymentAsync(run, payment, runOnly: true, ct);
            await work.SaveAsync(ct);
            await transaction.CommitAsync(ct);
            return (VerifySettlement.Recorded, takenOver);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Review run {RunId}: verifier payment {AttemptId} settlement Unresolved",
                payment.RunId, payment.AttemptId);
            return (VerifySettlement.Unresolved, takenOver);
        }
    }

    /// <summary>
    /// An error outside a node's own handling (a broken graph, a database failure): the running node
    /// and the run are marked Failed from a fresh scope, so the lease does not retry it forever. CARD-2309: only while this
    /// executor still holds <paramref name="claimId"/>, read under the run's write lock; a run another executor took over is left alone.
    /// </summary>
    private async Task FailRunAsync(Guid runId, Guid claimId, string reason, Guid? payingExecutionId, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>();
            var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var now = Now();
            await using var transaction = await work.BeginAsync(ct, joinExisting: false);
            var walkStore = scope.ServiceProvider.GetRequiredService<IReviewWalkStore>();
            await walkStore.LockRunWriteAsync(runId, ct);
            if (!await walkStore.HoldsClaimAsync(runId, claimId, ct))
            {
                logger.LogInformation("Review run {RunId}: another executor took over its claim, so it was not marked failed ({Reason})", runId, reason);
                return;
            }

            ReviewRun? run;
            if (payingExecutionId is { } payer)
            {
                // A push can advance the iteration without replacing the claim or retiring the old Verify node.
                run = await store.TrackedWalkRunAsync(runId, ct);
                if (run.Status != ReviewRunStatus.Running
                    || ReviewWalk.FrontierOf(run, run.Iterations.Max(i => i.Iteration)) is not { Status: ReviewNodeStatus.Running } active
                    || active.Id != payer)
                    return;

                active.Status = ReviewNodeStatus.Failed;
                active.Summary = reason;
                active.CompletedAt = now;
            }
            else
            {
                var emitEvents = scope.ServiceProvider.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true;
                await store.FailRunningNodesAsync(runId, reason, now, emitEvents, ct);
                run = await store.TrackedOpenRunAsync(runId, ct);
            }
            if (run is not null)
            {
                run.Status = ReviewRunStatus.Failed;
                run.WaitingOn = null;
                run.UpdatedAt = now;
            }
            await work.SaveAsync(ct);
            await transaction.CommitAsync(ct);
            await scope.ServiceProvider.GetRequiredService<IEventBus>()
                .PublishToAllAsync(ReviewService.RunChangedEvent, new ReviewRunChangedEvent(runId), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Review run {RunId} could not be marked failed", runId);
        }
    }

    /// <summary>
    /// Claims the run (queued, or running under a lapsed lease): one conditional update, or, when review events are on, the
    /// queued claim and its status event in one transaction (a lapsed lease is renewed without an event).
    /// </summary>
    private async Task<(int Claimed, Guid ClaimId)> ClaimAsync(IServiceProvider services, Guid runId, bool emitEvents, CancellationToken ct)
    {
        var store = services.GetRequiredService<IReviewWorkflowExecutorStore>();
        var now = Now();
        var staleBefore = now - Lease;
        // CARD-2309: each claim mints its own id; the walk carries it and every commit is fenced by it.
        var claimId = Guid.NewGuid();
        if (!emitEvents)
            return (await store.ClaimAsync(runId, claimId, now, staleBefore, ct), claimId);

        var work = services.GetRequiredService<IUnitOfWork>();
        await using var transaction = await work.BeginAsync(ct, joinExisting: false);
        var queued = await store.ClaimQueuedAsync(runId, claimId, now, staleBefore, ct);
        if (queued == 0)
        {
            var reclaimed = await store.ReclaimRunningAsync(runId, claimId, now, staleBefore, ct);
            await transaction.CommitAsync(ct);
            return (reclaimed, claimId);
        }

        var claim = await store.ClaimStateAsync(runId, ct);
        if (!claim.ResumingPoll)
        {
            store.EnqueueOutbox(runId, "review.run.status_changed",
                new { status = claim.Status.ToString(), stage = claim.Stage.ToString(), claim.Round, claim.DryRun });
            await work.SaveAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return (queued, claimId);
    }

    /// <summary>
    /// The walk's executor store: the scoped one, over the same unit of work as the walk's store (the executor's own reads and
    /// the outbox capture run on it).
    /// </summary>
    private static IReviewWorkflowExecutorStore Store(ReviewWalk walk) => walk.Services.GetRequiredService<IReviewWorkflowExecutorStore>();

    private async Task WalkAsync(IServiceProvider services, Guid runId, Guid claimId, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.Workflow(runId);
        var run = await services.GetRequiredService<IReviewWorkflowExecutorStore>().TrackedWalkRunAsync(runId, ct);
        if (run is { DryRun: true, EvalId: not null }
            && ReviewRunOverrides.Read(run.RunOverrides) is { ActivationEval: true, ActivationSourcePin: { } pin })
        {
            var config = services.GetRequiredService<IOptions<ReviewSettings>>().Value.Sources.FirstOrDefault(source => source.Name == pin.Name);
            if (config is null || ReviewActivationEvalGate.Fingerprint(config) != pin.SourceFingerprint)
                throw new InvalidOperationException("The source configuration changed before the activation eval could read its pinned checks.");
            services.GetRequiredService<ReviewActivationEvalContext>().Pin = pin;
        }

        var iteration = run.Iterations.MaxBy(i => i.Iteration)
            ?? throw new InvalidOperationException($"Review run {runId} has no iteration.");
        var workflow = await services.GetRequiredService<ReviewWorkflowService>().LoadPinnedAsync(services.GetRequiredService<IReviewStore>(), run.WorkflowRevisionId, ct);
        var calls = _extensionCalls.GetOrCreate((runId, iteration.Iteration), entry =>
        {
            entry.Size = 1;
            entry.SlidingExpiration = TimeSpan.FromMinutes(30);
            return new ReviewExtensionCallCache();
        });
        var walk = new ReviewWalk(services, services.GetRequiredService<IReviewWalkStore>(), services.GetRequiredService<IUnitOfWork>(), run, iteration,
            workflow, time) { ExtensionCalls = calls!, PinTemplates = true, ClaimId = claimId };

        await WalkStepsAsync(walk, workflow, runId, ct);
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
                    {
                        walk.Warnings.Clear();
                        try
                        {
                            await ReviewDecideSteps.ApplyGateApprovalAsync(walk, frontier, ct);
                        }
                        catch (Exception ex) when (ex is CodeHostException or ApprovalRefusedException)
                        {
                            frontier.Status = ReviewNodeStatus.Failed;
                            frontier.Summary = $"Code host: {ex.Message}";
                            walk.Run.Status = ReviewRunStatus.Failed;
                            walk.Run.WaitingOn = null;
                            await SaveAndPublishAsync(walk, ct);
                            return;
                        }
                        if (walk.Warnings.Count > 0)
                            frontier.Warnings = [.. frontier.Warnings ?? [], .. walk.Warnings];
                    }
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

        NodeResult result;
        var approvalRefused = false;
        walk.Warnings.Clear();
        walk.TemplateRender = null;
        // GitHub #157: the run's credential profile for this step's model calls (its key, base URL and headers; refused past its
        // spend cap unless it falls back to Default). The execution records the profile it ran under.
        var credentials = walk.Services.GetService<ReviewCredentialResolver>() is { } credentialResolver
            ? await credentialResolver.ForStepAsync(Store(walk).CredentialSpend, walk.Run, ct)
            : default;
        if (credentials.Warning is { } credentialWarning)
            walk.Warnings.Add(credentialWarning);
        execution.CredentialProfile = credentials.Scope?.AttributedProfile;
        // GitHub #158: Default with nothing configured still gets a scope (it changes nothing a call sends), so the step records
        // the fingerprint of every key its calls used, the providers' own included.
        var credentialScope = credentials.Scope ?? new ReviewCredentialScope(ReviewCredentialScope.DefaultProfile);
        // GitHub #118: the step's model calls see the run's cache directive; good answers are stored after the step.
        // GitHub #136: the execution is the origin stamped on the answers this step stores.
        // GitHub #294: and an eval run's repeat, so each repeat is its own entry; the eval's refresh nodes are sampled again.
        var cacheContext = Cache.ReviewModelCacheContext.ForStep(walk.Run, execution, walk.ConfigKinds,
            Cache.ReviewModelCacheContext.Refreshes(node, walk.Overrides?.ModelCacheRefresh));
        var runId = walk.Run.Id;
        try
        {
            using (ReviewModelCallArtifacts.Enter(walk.Services.GetService<IReviewArtifactStore>(),
                ReviewArtifactLocation.For(walk.Run, execution),
                walk.Services.GetService<IOptions<ReviewArtifactSettings>>()?.Value.ExcludePullRequestText == true,
                walk.Services.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true ? RecordModelCallAsync : null))
            using (Cache.ReviewModelCacheScope.Enter(cacheContext))
            using (ReviewCredentialScope.Enter(credentialScope))
            {
                result = await RunNodeAsync(walk, node, execution, ct);
                // GitHub #218: deck.generation auto writes the deck when the run publishes (a graph without the deck node).
                result = await Deck.ReviewDeckSteps.AfterPublishAsync(walk, node, execution, result, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ReleaseAsync(walk, execution);
            throw;
        }
        catch (ApprovalRefusedException ex)
        {
            approvalRefused = true;
            result = NodeResult.Fail($"Code host: {ex.Message}");
        }
        catch (Exception ex) when (ex is not (ApprovalPendingException or ClaimLostException or RunFinishedUnderWalkException or VerifyPaymentSaveException))
        {
            if (ex is not (CodeHostException or DecisionChainException or ReviewAgentRunnerException or ReviewCredentialRefusedException))
                logger.LogError(ex, "Review run {RunId} node {NodeId} threw", walk.Run.Id, node.Id);
            result = NodeResult.Fail(ex is CodeHostException ? $"Code host: {ex.Message}" : ex.Message);
        }

        async Task RecordModelCallAsync(Guid? callId, object data)
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReviewOutboxDispatcher>()
                .CaptureModelCallAsync(runId, callId, data, CancellationToken.None);
        }

        // GitHub #158: the fingerprints of the keys this step's calls and launches used (never a key), for audit.
        if (credentialScope.Fingerprints is { } usedKeys)
            execution.CredentialFingerprint = usedKeys;

        if (walk.Services.GetService<Cache.ReviewModelCache>() is { } modelCache)
            await modelCache.CommitAsync(cacheContext, ct);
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
                await artifactStore.WriteAsync(ReviewArtifactLocation.For(walk.Run, execution), 1, ReviewArtifactParts.TemplateRender, snapshot, ct);
        }

        // onFailure: continue (Review:Policy:OnFailure or the workflow) turns a failure into a fallback:
        // the run goes on along the node's fallback output, else its unlabelled edge.
        if (result.Kind == NodeResultKind.Failed && !approvalRefused && walk.ContinuesOnFailure(node))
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
        if (NodeDecisionFields.StoredOutput(execution.Kind, result.Output, result.Usage) is { } stored)
            execution.OutputJson = stored;
        // GitHub #136: the step's cache lookups (key manifests) and the reason for a miss or hit ride beside the output too.
        if (cacheContext.Lookups is { Count: > 0 } lookups)
            await Cache.ReviewModelCacheExplainer.AttachAsync(walk.Store.CacheReads, walk.Run.Subject, execution, lookups, now, logger, ct);
        if (result.Usage is { } usage)
        {
            execution.Provider = usage.Provider;
            execution.Model = usage.Model;
            execution.Transport = usage.Transport;
            execution.InputTokens = usage.InputTokens;
            execution.OutputTokens = usage.OutputTokens;
            execution.CostUsd = usage.CostUsd;
            execution.CostBasis = usage.CostBasis;
            // GitHub #152 follow-up: a claude-cli decision or completion says where its cost came from and which table priced it.
            if (usage.CostSource is { } costSource)
                (execution.CostSource, execution.CostTable) = (costSource, usage.CostTable);
            // CARD-2309 D-7: verify booked each paid attempt as it finished; only the remainder is added here.
            walk.Run.CostUsd += usage.CostUsd - usage.PrechargedUsd;
        }

        walk.Run.UpdatedAt = now;
        var proceed = false;
        var reportFailure = false;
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
                // CARD-2309 D-3: the failure (with its spend) commits first; the status is posted after, so a slow status write
                // never holds the commit past the lease.
                reportFailure = true;
                break;
        }

        if (walk.Services.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true)
        {
            CaptureNodeEffects(Store(walk), execution, result.Output);
        }

        await SaveAndPublishAsync(walk, ct);
        if (reportFailure)
            await ReportFailureAsync(walk, node, result.Summary, ct);
        return proceed;
    }

    internal static void CaptureNodeEffects(IReviewWorkflowExecutorStore store, ReviewNodeExecution execution, object? output)
    {
        switch (output)
        {
            case ApprovalVerdict approval:
                store.EnqueueOutbox(execution.RunId, "review.needs_human.decided",
                    new { execution.NodeId, execution.Iteration, needed = approval.Required, approval.Reasons, approval.PolicySource });
                break;
            case SimpleChangeOutput simple:
                store.EnqueueOutbox(execution.RunId,
                    simple.Simple ? "review.simple_change.matched" : "review.simple_change.rejected",
                    new
                    {
                        execution.NodeId, execution.Iteration, simple.PolicySource, simple.RuleIds,
                        simple.Broken, simple.Lane,
                        files = simple.Files.Select(file => new { file.Path, file.RuleId, file.Keys, file.Values }),
                        mismatches = simple.Mismatches?.Select(m => new { m.RuleId, m.Path, m.Key, m.Value, m.Kind, m.RequiresHuman }),
                    });
                break;
            case VerifyOutput verify:
                foreach (var (drop, index) in verify.Dropped.Select((drop, index) => (drop, index)))
                    store.EnqueueOutbox(execution.RunId, "review.finding.dropped_by_verifier",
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
        ReviewPendingRounds.Clear(run);
        run.BehindHeadSha = null;
        run.BehindSince = null;
        if (trigger is "push" or "another-round")
            run.Round += 1;
        if (trigger == "another-round")
            run.BotOnlyRounds = 0;
        var number = Math.Max(run.Nodes.Select(n => n.Iteration).DefaultIfEmpty(0).Max(), run.Iterations.Select(i => i.Iteration).DefaultIfEmpty(0).Max()) + 1;
        var iteration = new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = number, Round = run.Round, Trigger = trigger, StartedAt = Now() };
        Store(walk).AddIteration(iteration);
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
            var revision = await Store(walk).PendingRevisionAsync(pending, ct);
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
            : ReviewChecksWait.IsChecksWait(node.ListParam("on"))
                ? new ParkState(ReviewRunStatus.AwaitingChecks, ReviewStage.Approval, walk.Run.WaitingOn ?? ReviewWaitingOn.Bot)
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
    /// status this executor did not set. The walk ends. A newer iteration or a finished run (merged, closed, out of budget) marks
    /// the running node Skipped. GitHub #328: any other status (re-queued, parked, failed by another writer) puts it back to Pending,
    /// so the next walk of this iteration runs it again: a node's result is never thrown away while the walk goes on past it (a
    /// skipped gate input such as conventions would let the round approve without it).
    /// </summary>
    private async Task<bool> SupersededAsync(ReviewWalk walk, CancellationToken ct)
    {
        var current = await Store(walk).RunProgressAsync(walk.Key, ct);
        if (current.Latest <= walk.Iteration.Iteration && current.Status is ReviewRunStatus.Running or ReviewRunStatus.Approved)
            return false;

        var advanced = current.Latest > walk.Iteration.Iteration;
        var rerun = !advanced && !ReviewRunActivityRule.IsTerminal(current.Status);
        var summary = advanced ? $"superseded by iteration {current.Latest}"
            : rerun ? $"interrupted: the run became {current.Status} during this step; it runs again when the walk resumes"
            : $"stopped: the run is {current.Status}";
        var now = Now();
        // Use the persisted status so a stale executor cannot replace a refresh's retirement.
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>();
        var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var emitEvents = scope.ServiceProvider.GetService<IOptions<ReviewKafkaEventSettings>>()?.Value.Enabled == true;
        await using var transaction = await work.BeginAsync(ct, joinExisting: false);
        var walkStore = scope.ServiceProvider.GetRequiredService<IReviewWalkStore>();
        await walkStore.LockRunWriteAsync(walk.Run.Id, ct);
        // CARD-2309: defence in depth; a walk whose claim was taken over writes nothing here either.
        if (walk.ClaimId is { } claim && !await walkStore.HoldsClaimAsync(walk.Run.Id, claim, ct))
            throw new ClaimLostException(walk.Run.Id);
        var updated = rerun
            ? await store.ResumeRunningNodesAsync(walk.Key, summary, emitEvents, ct)
            : await store.RetireNodesAsync(walk.Key, advanced, summary, now, emitEvents, ct);
        if (emitEvents && updated > 0)
        {
            await work.SaveAsync(ct);
        }
        await transaction.CommitAsync(ct);
        if (updated > 0)
            await PublishAsync(walk, ct);

        return true;
    }

    /// <summary>On shutdown, hands the node and run back (Pending, Queued) so the next start resumes at once.</summary>
    internal async Task ReleaseAsync(ReviewWalk walk, ReviewNodeExecution execution)
    {
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            execution.Status = ReviewNodeStatus.Pending;
            walk.Run.Status = ReviewRunStatus.Queued;
            // Refresh can retain the claim while retiring and billing this iteration's reviewers.
            if (!await walk.SaveReviewerIfCurrentAsync(budget.Token))
                walk.Work.Discard();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Review run {RunId} was not released on shutdown; its lease will lapse", walk.Run.Id);
        }
    }

    private static ReviewStage StageOf(WorkflowNode node, ReviewStage current) => (node.Kind, node.Run) switch
    {
        (_, "Intake" or "Delta" or "FixVerify" or "ThreadVerdicts" or "FileConventions" or "SimpleChange") => ReviewStage.Intake,
        (_, "Categorise") => ReviewStage.Categorise,
        (_, "SelectChecks" or "ContextPlan" or "GroupChecks" or "BuildPacks") => ReviewStage.Select,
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
            var findings = await Store(walk).FindingsAsync(run, ct);
            var selected = ReviewWalk.Output<SelectOutput>(run.Nodes.Where(n => n.NodeId == "select"
                && n.Kind == ReviewNodeKind.Decision && n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null)
                .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).FirstOrDefault())?.Selected ?? [];
            var verifyIds = walk.Workflow.Nodes.Where(n => n.Run == "VerifyFindings").Select(n => n.Id).ToHashSet();
            var state = ReviewEvalArtifactReplay.Project(run, findings, selected,
                ReviewEvalArtifactReplay.Decisions(run.Nodes.Where(n => verifyIds.Contains(n.NodeId))),
                run.Nodes.Sum(n => n.CacheSavedUsd), run.Nodes.Sum(n => n.CostUsd));
            state = ReviewEvalArtifactReplay.WithPackEvidence(state, run,
                run.Nodes.Where(n => walk.Workflow.Node(n.NodeId)?.Run == ReviewWorkflowSteps.BuildPacks));
            // GitHub #207: the human gate, the bot approval, categorise's change kind and scores and select's candidates, for replays.
            state = ReviewEvalArtifactReplay.WithOutcome(state, run, run.Nodes, id => walk.Workflow.Node(id)?.Run);
            var exclude = walk.Services.GetService<IOptions<ReviewArtifactSettings>>()?.Value.ExcludePullRequestText == true;
            await ReviewEvalArtifactReplay.SaveAsync(artifacts, location, state, exclude, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            walk.Services.GetRequiredService<ILogger<ReviewWorkflowExecutor>>().LogWarning(
                "Could not retain eval state for {RunId}: {ErrorType}", run.Id, ex.GetType().Name);
        }
    }

    private static Task PublishAsync(ReviewWalk walk, CancellationToken ct) =>
        walk.Services.GetRequiredService<IEventBus>()
            .PublishToAllAsync(ReviewService.RunChangedEvent, new ReviewRunChangedEvent(walk.Run.Id), ct);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
