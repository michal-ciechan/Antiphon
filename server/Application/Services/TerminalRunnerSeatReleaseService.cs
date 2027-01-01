using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public sealed class TerminalRunnerSeatReleaseOptions
{
    public const string SectionName = "TerminalRunnerSeatRelease";
    public bool AutomaticEnabled { get; set; } = false;
}

// Shared by the existing job and dispatcher; losing traversal position on restart is safe.
public sealed class TerminalRunnerSeatDiscoveryState
{
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal SemaphoreSlim LegacyGate { get; } = new(1, 1);
    internal RunnerSeatDiscoveryCursor? Continuation { get; set; }
    internal DateTimeOffset? NextLegacySweepAt { get; set; }
    internal DateTimeOffset? LegacySweptAt { get; set; }
    internal LegacyReclaimResult? LastLegacyReclaim { get; set; }
}

public sealed record LegacyReclaimResult(
    int Visited, int Registered, int Released, int Eligible, int Cap, TimeSpan Elapsed)
{
    public static LegacyReclaimResult None { get; } = new(0, 0, 0, 0, 0, TimeSpan.Zero);
}

public sealed record TerminalRunnerSeatReservation(Guid? ReleaseId, TerminalRunnerSeatDecision Decision);

public sealed record TerminalRunnerSeatEvidence(
    TerminalRunnerSeatDecision? Hold,
    TerminalSeatObservationRequest? Request = null,
    TerminalSeatObservation? Observation = null);

/// <summary>
/// Only committed attempts can register debt. A durable send intent precedes runner I/O;
/// interrupted sends reconcile authoritative inventory and the bound source proof before any
/// further mutation. Production hooks use fresh scopes; automatic release ships disabled.
/// </summary>
public sealed class TerminalRunnerSeatReleaseService(
    ITerminalRunnerSeatReleaseStore store, IUnitOfWork unitOfWork, IRowLocks rowLocks,
    TerminalRunnerSeatReleasePolicy policy, SessionMessageQueueService queue,
    SessionStateStore states, ISessionRunnerDirectory runners, TimeProvider clock,
    IOptions<TerminalRunnerSeatReleaseOptions> options, IEventBus events,
    ILogger<TerminalRunnerSeatReleaseService> logger, TerminalRunnerSeatDiscoveryState discovery,
    BlockedTaskParkingService? parks = null, TaskParkPublicationService? publication = null,
    IOptions<BlockedTaskParkingOptions>? parkingOptions = null)
{
    internal Func<string, CancellationToken, Task>? BoundaryAsync { get; set; }
    private HashSet<Guid>? legacyConfirmations;
    private bool ParkingEnabled => parkingOptions?.Value.Enabled == true;
    private TerminalRunnerSeatDecision? TerminalAttempt(AgentTask? task) => policy.TerminalAttempt(task, ParkingEnabled);

    internal bool AutomaticEnabled => options.Value.AutomaticEnabled;

    public bool OwnsAutomaticPath(AgentTask task) => AutomaticEnabled
        && EligibleForAutomaticPath(task.RunnerId, task.Status, task.SourceLandingOperationId, ParkingEnabled);

    internal bool OwnsAutomaticPath(WarmPoolTaskRow task) => AutomaticEnabled
        && EligibleForAutomaticPath(task.RunnerId, task.Status, task.SourceLandingOperationId, ParkingEnabled);

    internal static bool EligibleForAutomaticPath(
        string? runnerId, AgentTaskStatus status, Guid? sourceLandingOperationId, bool parkingEnabled) =>
        !string.IsNullOrWhiteSpace(runnerId)
        && (!RunnerRequestIntent.IsDesktopAlias(runnerId) || status == AgentTaskStatus.Blocked && parkingEnabled)
        && sourceLandingOperationId is null;

    /// <summary>True means this path owns disposition, including a hold or unavailable peer.
    /// Callers must never fall through to the ordinary stopper after a conditional refusal.</summary>
    public async Task<bool> TryHandleTaskAsync(Guid taskId, CancellationToken ct)
    {
        if (!options.Value.AutomaticEnabled) return false;
        var task = await store.FindTaskAsync(taskId, ct);
        if (task is null || !OwnsAutomaticPath(task)) return false;
        try
        {
            if (task.Status == AgentTaskStatus.Blocked)
            {
                if (!ParkingEnabled || parks is null || publication is null) return true;
                var blockId = await store.SettlementEventAsync(task, ct);
                if (blockId is null) return true;
                var parkId = await parks.RegisterAsync(task.Id, task.Attempt, blockId.Value, task.ConcurrencyToken, ct);
                if (parkId is null || task.AgentSessionId is null) return true;
                var park = await store.ReadParkAsync(parkId.Value, ct);
                if (park.State == AgentTaskParkState.Parked) return true;
                if (park.State == AgentTaskParkState.Held
                    && park.NextAttemptAt is DateTime due
                    && due > clock.GetUtcNow().UtcDateTime)
                    return true;
                if (park.ReportDigest is null)
                {
                    var backoff = BlockedTaskParkingService.HeldBackoff(parkingOptions!.Value, clock, "park_binding_missing");
                    if (park.State is AgentTaskParkState.Requested or AgentTaskParkState.Published)
                        await parks.PersistStateAsync(park.Id, park.Revision, park.State, AgentTaskParkState.Held,
                            "park_binding_missing", ct, backoff);
                    else if (park.State == AgentTaskParkState.Held)
                        await parks.StampHeldAttemptAsync(park.Id, park.Revision, backoff, "park_binding_missing", ct);
                    return true;
                }
                if (await store.AmbiguousOwnershipAsync(task, ct))
                {
                    var backoff = BlockedTaskParkingService.HeldBackoff(parkingOptions!.Value, clock, "park_ownership_ambiguous");
                    if (park.State is AgentTaskParkState.Requested or AgentTaskParkState.Published)
                        await parks.PersistStateAsync(park.Id, park.Revision, park.State, AgentTaskParkState.Held,
                            "park_ownership_ambiguous", ct, backoff);
                    else if (park.State == AgentTaskParkState.Held)
                        await parks.StampHeldAttemptAsync(park.Id, park.Revision, backoff, "park_ownership_ambiguous", ct);
                    return true;
                }
                if (park.PublicationReceiptId is null && (await publication.PrepareAsync(park.Id, ct)).Evidence is null) return true;
            }
            if (task.AgentSessionId is not Guid sessionId) return true;
            var session = await store.FindSessionAsync(sessionId, ct);
            if (session?.RunnerStoreId is not Guid storeId || session.RunnerId != task.RunnerId) return true;
            await RegisterAndReleaseAsync(taskId,
                new(storeId, session.StartedAt, "", -1, UseCapturedDeliveryEvidence: true), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Terminal runner seat release remains pending for task {TaskId}", taskId);
        }
        return true;
    }

    /// <summary>
    /// Pages current Blocked tasks that never took the post-commit fast path. Enabled and
    /// ReclaimExisting are both required. Each attempt commits the cursor after it finishes,
    /// including a caught failure, so one poison row cannot pin the page or skip its neighbor.
    /// One run visits each eligible row at most once. It stops at the first id already visited
    /// in this run, without committing the cursor for that id, and at the smaller of the
    /// eligible count and <paramref name="pageSize"/> times <paramref name="passBudget"/>.
    /// Released counts only confirmations produced by this run. The cursor still
    /// wraps, so the next run continues fairly.
    /// </summary>
    public async Task<LegacyReclaimResult> ReclaimLegacyAsync(int pageSize, int passBudget, CancellationToken ct)
    {
        if (!ParkingEnabled || parkingOptions?.Value.ReclaimExisting != true || parks is null)
            return LegacyReclaimResult.None;
        if (unitOfWork.InTransaction || System.Transactions.Transaction.Current is not null)
            return LegacyReclaimResult.None;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(passBudget);
        var started = Stopwatch.StartNew();
        var eligible = await store.CountBlockedAsync(ct);
        var cap = (int)Math.Min(eligible, (long)pageSize * passBudget);
        var seen = new HashSet<Guid>();
        var confirmedThisRun = new HashSet<Guid>();
        legacyConfirmations = confirmedThisRun;
        var visited = 0;
        var registered = 0;
        var released = 0;
        var stopped = false;
        try
        {
            for (var pass = 0; pass < passBudget && visited < cap && !stopped; pass++)
            {
                var page = await parks.NextLegacyPageAsync(pageSize, ct);
                if (page.Count == 0) break;
                foreach (var taskId in page)
                {
                    if (visited >= cap) break;
                    if (!seen.Add(taskId))
                    {
                        stopped = true;
                        break;
                    }
                    try
                    {
                        if (BoundaryAsync is not null) await BoundaryAsync("ReclaimList:" + taskId.ToString("D"), ct);
                        if (await parks.RegisterLegacyAsync(taskId, ct) is not null) registered++;
                        await TryHandleTaskAsync(taskId, ct);
                        var task = await store.FindTaskAsync(taskId, ct);
                        var release = task is null ? null : await store.FindAttemptReleaseAsync(task, ct);
                        if (confirmedThisRun.Contains(taskId) && IsConfirmed(release))
                            released++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Legacy park reclaim remains pending for task {TaskId}", taskId);
                    }
                    await parks.CommitLegacyCursorAsync(taskId, ct);
                    visited++;
                }
            }
        }
        finally
        {
            legacyConfirmations = null;
        }
        var result = new LegacyReclaimResult(visited, registered, released, eligible, cap, started.Elapsed);
        logger.LogInformation(
            "Legacy reclaim visited {Visited}, registered {Registered}, released {Released}, eligible {Eligible}, cap {Cap}, elapsed {ElapsedMs} ms",
            result.Visited, result.Registered, result.Released, result.Eligible, result.Cap,
            (long)result.Elapsed.TotalMilliseconds);
        return result;
    }

    /// <summary>
    /// Dispatcher hook and reconcile job. A disabled sweep returns before the gate and before
    /// any query. Overlap, or an interval that has not elapsed, returns a zero record.
    /// <see cref="BlockedTaskParkingOptions.ReclaimIntervalSeconds"/> 0 sweeps on every call;
    /// a negative value is treated as 0. <see cref="ReclaimLegacyAsync"/> stays ungated.
    /// </summary>
    public async Task<LegacyReclaimResult> ReclaimScheduledAsync(CancellationToken ct)
    {
        var parking = parkingOptions?.Value;
        if (parking is not { Enabled: true, ReclaimExisting: true } || parks is null)
            return LegacyReclaimResult.None;
        if (!await discovery.LegacyGate.WaitAsync(0, ct))
            return LegacyReclaimResult.None;
        try
        {
            var now = clock.GetUtcNow();
            if (discovery.NextLegacySweepAt is { } due && now < due)
                return LegacyReclaimResult.None;
            var interval = Math.Max(0, parking.ReclaimIntervalSeconds);
            try
            {
                var result = await ReclaimLegacyAsync(32, 3, ct);
                discovery.LastLegacyReclaim = result;
                return result;
            }
            finally
            {
                discovery.NextLegacySweepAt = now.AddSeconds(interval);
                discovery.LegacySweptAt = now;
            }
        }
        finally { discovery.LegacyGate.Release(); }
    }

    public async Task<int> DiscoverScheduledAsync(CancellationToken ct)
    {
        if (!options.Value.AutomaticEnabled || !await discovery.Gate.WaitAsync(0, ct)) return 0;
        try
        {
            var result = await DiscoverAsync(32, 4, discovery.Continuation, ct);
            discovery.Continuation = result.Continuation;
            return result.Released;
        }
        finally { discovery.Gate.Release(); }
    }

    public async Task<RunnerSlotReleaseDto> ReleaseOrphansAsync(string runnerId, string? reason, CancellationToken ct)
    {
        RunnerSlotService.RequireReason(reason);
        if (!options.Value.AutomaticEnabled) return new(0, [], Candidates: 0, Deferred: 0);
        if (await DiscoveryInventoryAsync(runnerId, ct) is not RunnerInventory.Available inventory)
            return new(0, [], Candidates: 0, Deferred: 0);
        var items = new List<RunnerSeatDiscoveryItem>();
        foreach (var seat in inventory.Sessions.OrderBy(s => s.SessionId).Take(32))
        {
            try { items.Add(await DiscoverCandidateAsync(runnerId, seat, ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            { items.Add(new(runnerId, seat.SessionId, null, "Unknown")); }
        }
        var released = items.Where(i => i.Disposition == "Confirmed").Select(i => i.SessionId).ToArray();
        return new(released.Length, released, Candidates: items.Count,
            Deferred: items.Count - released.Length, Dispositions: items);
    }

    /// <summary>Bounded candidate processing over fresh complete inventory RPCs. The caller
    /// retains the returned cursor between ticks; losing it only restarts enumeration, never
    /// the durable release identity.</summary>
    public async Task<RunnerSeatDiscoveryResult> DiscoverAsync(int candidateBudget, int pageSize,
        RunnerSeatDiscoveryCursor? continuation, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(candidateBudget);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        var positions = continuation?.AfterSession.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, Guid>(StringComparer.Ordinal);
        var next = continuation?.NextRunnerId;
        var results = new List<RunnerSeatDiscoveryItem>();
        var calls = 0;
        var released = 0;
        if (!options.Value.AutomaticEnabled || unitOfWork.InTransaction
            || System.Transactions.Transaction.Current is not null)
            return new(results, released, calls, new(next, positions));
        var runnerIds = runners.KnownRunnerIds.Select(id => RunnerRequestIntent.IsDesktopAlias(id)
                ? RunnerPlatformWire.DesktopId : id)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // Discard positions for removed peers, keeping cursor space bounded by the catalogue.
        foreach (var removed in positions.Keys.Except(runnerIds).ToArray()) positions.Remove(removed);
        if (runnerIds.Length == 0) return new(results, released, calls, new(null, positions));
        var start = Math.Max(0, Array.IndexOf(runnerIds, next));
        var pages = new List<(string Runner, Queue<SessionRunnerSessionDto> Seats)>();
        // At most budget inventory calls, including failed/empty runners. Each RPC retains its
        // existing transport deadline. Candidate pages are in memory, not partial wire Lists.
        for (var offset = 0; offset < Math.Min(candidateBudget, runnerIds.Length); offset++)
        {
            var index = (start + offset) % runnerIds.Length;
            var runnerId = runnerIds[index];
            next = runnerIds[(index + 1) % runnerIds.Length];
            calls++;
            try
            {
                if (await DiscoveryInventoryAsync(runnerId, ct) is not RunnerInventory.Available inventory) continue;
                var seats = inventory.Sessions.OrderBy(s => s.SessionId).ToArray();
                var after = positions.GetValueOrDefault(runnerId);
                // UUID ordering is only traversal order; no age or identity authority is inferred.
                pages.Add((runnerId, new Queue<SessionRunnerSessionDto>(
                    seats.Where(s => s.SessionId.CompareTo(after) > 0)
                        .Concat(seats.Where(s => s.SessionId.CompareTo(after) <= 0)))));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            { /* One unavailable runner cannot hide another runner's seats. */ }
        }
        while (pages.Any(p => p.Seats.Count > 0))
        {
            foreach (var page in pages)
            {
                for (var count = 0; count < pageSize && page.Seats.TryDequeue(out var seat); count++)
                {
                    // Count attempted candidates too, including a poison record. Advance before
                    // processing so a recurring exception cannot pin the next pass to this seat.
                    if (results.Count >= candidateBudget)
                        return new(results, released, calls, new(next, positions));
                    positions[page.Runner] = seat.SessionId;
                    next = runnerIds[(Array.IndexOf(runnerIds, page.Runner) + 1) % runnerIds.Length];
                    try
                    {
                        if (BoundaryAsync is not null) await BoundaryAsync("Discovery:" + seat.SessionId.ToString("D"), ct);
                        var item = await DiscoverCandidateAsync(page.Runner, seat, ct);
                        results.Add(item);
                        if (item.Disposition == "Confirmed") released++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        results.Add(new(page.Runner, seat.SessionId, null, "Unknown"));
                    }
                }
            }
        }
        return new(results, released, calls, new(next, positions));
    }

    private async Task<RunnerSeatDiscoveryItem> DiscoverCandidateAsync(
        string runnerId, SessionRunnerSessionDto seat, CancellationToken ct)
    {
        if (seat.SessionId == Guid.Empty || seat.AcceptedStartedAt is not DateTime generation
            || generation == default || seat.Pending is not null || seat.VerificationBinding is not null)
            return new(runnerId, seat.SessionId, null, "IdentityUnknown");
        var descriptor = await runners.DescribeAsync(runnerId, ct);
        if (descriptor?.Capabilities?.RunnerStoreId is not Guid storeId
            || await CapturedPeerHoldAsync(runnerId, storeId, ct) is not null)
            return new(runnerId, seat.SessionId, null, "Unknown");
        var session = await store.FindSessionAsync(seat.SessionId, ct);
        // Local nonpark conversations retain their existing owner. A Blocked park still
        // needs the same source, generation and input fences as a remote one.
        if (session is not null && RunnerRequestIntent.IsDesktopAlias(runnerId) && !ParkingEnabled)
            return new(runnerId, seat.SessionId, null, "Owned");
        if (session is not null && (session.RunnerId != runnerId || session.RunnerStoreId != storeId
            || session.StartedAt != generation)) return new(runnerId, seat.SessionId, null, "IdentityUnknown");
        var task = await store.FindLatestTaskAsync(seat.SessionId, ct);
        // Use the same captured-mode producer as the evidence seam. Never construct a native
        // floor from inventory, server ingestion or an already-idle transcript.
        var evidence = await ObserveCapturedCandidateAsync(runnerId, storeId, seat.SessionId, generation, ct);
        if (evidence.Request is null) return new(runnerId, seat.SessionId, null, evidence.Hold?.ToString() ?? "Unknown");
        Guid? releaseId;
        if (task is not null)
        {
            if (task.RunnerId != runnerId) return new(runnerId, seat.SessionId, null, "Owned");
            if (task.Status == AgentTaskStatus.Blocked)
            {
                await TryHandleTaskAsync(task.Id, ct);
                var parkedRelease = await store.FindAttemptReleaseAsync(task, ct);
                return new(runnerId, seat.SessionId, parkedRelease?.Id,
                    IsConfirmed(parkedRelease) ? "Confirmed" : "ParkPending");
            }
            if (RunnerRequestIntent.IsDesktopAlias(runnerId)) return new(runnerId, seat.SessionId, null, "Owned");
            releaseId = await RegisterAndReleaseAsync(task.Id, evidence.Request, ct);
        }
        else if (session is null)
        {
            releaseId = await RegisterRowlessAsync(runnerId, seat.SessionId, evidence.Request, ct);
            try { await AdvanceAsync(releaseId.Value, evidence.Request, ct); }
            finally { await PublishAttentionAsync(releaseId.Value, ct); }
        }
        else return new(runnerId, seat.SessionId, null, "Owned");
        if (releaseId is null) return new(runnerId, seat.SessionId, null, "Owned");
        var release = await store.ReadReleaseAsync(releaseId.Value, ct);
        return new(runnerId, seat.SessionId, releaseId, release.State == RunnerSeatReleaseState.Confirmed
            ? "Confirmed" : release.OutcomeCode ?? release.ReasonCode);
    }

    private async Task<Guid> RegisterRowlessAsync(string runnerId, Guid sessionId,
        TerminalSeatObservationRequest request, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var id = Guid.NewGuid();
        await store.InsertRowlessAsync(id, runnerId, sessionId, request, now, ct);
        var release = await store.ReadGenerationAsync(runnerId, request.ExpectedRunnerStoreId, sessionId, request.ExpectedAcceptedStartedAt, ct);
        if (release.State != RunnerSeatReleaseState.Observing || release.TaskId is not null) return release.Id;
        var gate = queue.GetLock(sessionId);
        if (!await gate.WaitAsync(0, ct)) return release.Id;
        try
        {
            if (await RowlessHoldAsync(release, ct) is { } ownerHold)
            {
                await HoldAsync(release, ownerHold, ct);
                return release.Id;
            }
            var evidence = await ObserveCapturedCandidateAsync(runnerId, release.RunnerStoreId,
                sessionId, release.AcceptedStartedAt, ct);
            if (evidence.Hold is { } hold)
            {
                await HoldAsync(release, hold, ct);
                return release.Id;
            }
            if (BoundaryAsync is not null) await BoundaryAsync("BeforeReservation", ct);
            await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
            await LockIdentityAsync(release, ct);
            if (await RowlessHoldAsync(release, ct) is null)
            {
                var observed = evidence.Observation!;
                await store.ReserveRowlessAsync(release, observed, now, ct);
            }
            await tx.CommitAsync(ct);
        }
        finally { gate.Release(); }
        return release.Id;
    }

    private async Task<TerminalRunnerSeatDecision?> RowlessHoldAsync(RunnerSeatRelease release, CancellationToken ct)
    {
        // Any newly materialized row or owner defeats rowless authority. Never manufacture a
        // server session just to pass through the ordinary stop API.
        if (await store.HasRowlessOwnerAsync(release.SessionId, ct))
            return TerminalRunnerSeatDecision.Owned;
        if (await store.HasPendingDeliveryAsync(release.SessionId, ct)) return TerminalRunnerSeatDecision.PendingDelivery;
        return null;
    }

    private async Task<RunnerInventory> DiscoveryInventoryAsync(string runnerId, CancellationToken ct) =>
        RunnerRequestIntent.IsDesktopAlias(runnerId)
            ? new RunnerInventory.Available(await runners.Local.ListAsync(ct))
            : await runners.GetInventoryAsync(runnerId, ct);

    private ISessionRunnerClient SeatClient(string runnerId) =>
        RunnerRequestIntent.IsDesktopAlias(runnerId) ? runners.Local : runners.Resolve(runnerId);

    /// <summary>Acquire runner-owned evidence for an inventory identity, including a seat with
    /// no server row. This does not reserve debt or grant ownership authority to release it.</summary>
    public async Task<TerminalRunnerSeatEvidence> ObserveCapturedCandidateAsync(
        string runnerId, Guid runnerStoreId, Guid sessionId, DateTime? acceptedStartedAt, CancellationToken ct)
    {
        if (!options.Value.AutomaticEnabled) return new(TerminalRunnerSeatDecision.Disabled);
        if (string.IsNullOrWhiteSpace(runnerId) || runnerStoreId == Guid.Empty || sessionId == Guid.Empty
            || acceptedStartedAt is null || acceptedStartedAt == default(DateTime))
            return new(TerminalRunnerSeatDecision.IdentityUnknown);
        TerminalSeatObservationRequest? request = null;
        try
        {
            if (await CapturedPeerHoldAsync(runnerId, runnerStoreId, ct) is { } hold) return new(hold);
            // No server ingestion sequence or retroactive native floor is release evidence.
            // Only the runner's pre-write capture can fill these deliberately unusable fields.
            request = new(runnerStoreId, acceptedStartedAt.Value, "", -1, UseCapturedDeliveryEvidence: true);
            var observed = await SeatClient(runnerId).ObserveTerminalSeatAsync(sessionId, request, ct);
            if (await CapturedPeerHoldAsync(runnerId, runnerStoreId, ct) is { } afterRead)
                return new(afterRead, request);
            if (observed?.Transcript is not { } transcript) return new(TerminalRunnerSeatDecision.Unknown, request);
            if (observed.Status != TerminalSeatQualificationStatus.Qualified)
                return new(observed.Status switch
                {
                    TerminalSeatQualificationStatus.Working => TerminalRunnerSeatDecision.Working,
                    TerminalSeatQualificationStatus.Waiting => TerminalRunnerSeatDecision.Waiting,
                    _ => TerminalRunnerSeatDecision.Unknown
                }, request, observed);
            // Treat a malformed "Qualified" response as unknown, never as a release receipt.
            if (transcript.Status != TerminalTranscriptReadStatus.Success
                || transcript.Verdict != TerminalTranscriptVerdict.Idle
                || string.IsNullOrWhiteSpace(transcript.BindingIdentity)
                || string.IsNullOrWhiteSpace(transcript.FileRevision)
                || transcript.LastPromptRevision is not long prompt || prompt <= 0
                || transcript.LastEndRevision is not long end || end <= prompt
                || transcript.TranscriptRevision < end
                || observed.StableFor < TimeSpan.FromSeconds(120) || string.IsNullOrWhiteSpace(observed.Token))
                return new(TerminalRunnerSeatDecision.Unknown, request);
            return new(null, request, observed);
        }
        catch (NotSupportedException) { return new(TerminalRunnerSeatDecision.Unsupported, request); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Bounded hold only: a lost/malformed reply proves neither absence nor idleness.
            return new(TerminalRunnerSeatDecision.Unknown, request);
        }
    }

    private async Task<TerminalRunnerSeatDecision?> CapturedPeerHoldAsync(
        string runnerId, Guid runnerStoreId, CancellationToken ct)
    {
        if (runners.RemoteInventoryPending(runnerId)) return TerminalRunnerSeatDecision.Unknown;
        var peer = await runners.DescribeAsync(runnerId, ct);
        if (peer is not { Available: true, DispatchEligible: true, Stale: false })
            return TerminalRunnerSeatDecision.Unknown;
        if (peer.Capabilities is null) return TerminalRunnerSeatDecision.Unsupported;
        // A local runner has no phone-home live-store entry; its fresh descriptor supplies it.
        if ((peer.RunnerId != runnerId && !(RunnerRequestIntent.IsDesktopAlias(peer.RunnerId)
                && RunnerRequestIntent.IsDesktopAlias(runnerId))) || peer.Capabilities.RunnerStoreId != runnerStoreId
            || (runners.GetLiveStoreId(runnerId) is Guid liveStore && liveStore != runnerStoreId))
            return TerminalRunnerSeatDecision.IdentityUnknown;
        var features = peer.Capabilities.Features;
        if (features?.Contains(RunnerCapabilityFeatures.TerminalSeatReleaseV1) != true
            || features.Contains(RunnerCapabilityFeatures.TerminalSeatDeliveryEvidenceV1) != true)
            return TerminalRunnerSeatDecision.Unsupported;
        return null;
    }

    internal static bool IsConfirmed(RunnerSeatRelease? release) =>
        release is { State: RunnerSeatReleaseState.Confirmed, ConfirmedAt: not null, ActionId: not null }
        && release.OutcomeCode is nameof(TerminalSeatReleaseOutcome.Released)
            or nameof(TerminalSeatReleaseOutcome.AlreadyExited) or nameof(TerminalSeatReleaseOutcome.AlreadyAbsent);

    public async Task<Guid?> RegisterAndReleaseAsync(
        Guid taskId, TerminalSeatObservationRequest observation, CancellationToken ct)
    {
        var reservation = await RegisterAndReserveAsync(taskId, observation, ct);
        if (reservation.ReleaseId is Guid releaseId)
        {
            try
            {
                if (reservation.Decision is TerminalRunnerSeatDecision.Reserved or TerminalRunnerSeatDecision.AlreadyReserved)
                    await AdvanceAsync(releaseId, observation, ct);
            }
            finally { await PublishAttentionAsync(releaseId, ct); }
        }
        return reservation.ReleaseId;
    }

    /// <summary>Recover committed audits and missed attention invalidations. This boundary is
    /// intentionally independent of AutomaticEnabled: it cannot discover, qualify or send a
    /// release. S4b connects it to the existing scheduled reconciliation entry point.</summary>
    public async Task ReconcileAttentionAsync(CancellationToken ct)
    {
        if (unitOfWork.InTransaction || System.Transactions.Transaction.Current is not null) return;
        var since = clock.GetUtcNow().UtcDateTime.AddHours(-24);
        // Republish the same durable identity on every reconciliation. There is no delivery
        // stamp to lose or advance before publication, and no second alert/outbox sink.
        var ids = await store.ListAttentionIdsAsync(since, ct);
        foreach (var id in ids)
        {
            try { await ReconcileAcceptedAnswerAsync(id, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Keep one bad audit from hiding other release debt; no raw error/payload text.
                logger.LogWarning("Runner seat release audit remains pending for {ReleaseId}", id);
            }
            await PublishAttentionAsync(id, ct);
        }
    }

    private async Task PublishAttentionAsync(Guid releaseId, CancellationToken ct)
    {
        if (unitOfWork.InTransaction || System.Transactions.Transaction.Current is not null) return;
        var release = await store.FindReleaseAsync(releaseId, ct);
        if (release is null) return;
        try
        {
            if (BoundaryAsync is not null) await BoundaryAsync("BeforeAttentionPublish", ct);
            logger.LogInformation("Runner seat release {ReleaseId} for {RunnerId}/{SessionId}: {State} {Reason} {Outcome}",
                release.Id, release.RunnerId, release.SessionId, release.State, release.ReasonCode, release.OutcomeCode);
            await events.PublishToAllAsync("AgentChanged", new
            {
                agentId = release.AgentId, sessionId = release.SessionId, releaseId = release.Id,
                conditionKey = $"runner-seat-release:{release.Id:D}"
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Runner seat release attention invalidation remains pending for {ReleaseId}", releaseId);
        }
    }

    public async Task AdvanceAsync(Guid releaseId, TerminalSeatObservationRequest observation, CancellationToken ct)
    {
        if (!options.Value.AutomaticEnabled || unitOfWork.InTransaction
            || System.Transactions.Transaction.Current is not null) return;
        var release = await store.FindReleaseAsync(releaseId, ct);
        if (release is null || release.State is RunnerSeatReleaseState.Observing or RunnerSeatReleaseState.Confirmed
            || release.ActionId is null || string.IsNullOrWhiteSpace(release.ObservationToken)
            || release.RunnerStoreId != observation.ExpectedRunnerStoreId
            || release.AcceptedStartedAt != observation.ExpectedAcceptedStartedAt) return;
        var gate = queue.GetLock(release.SessionId);
        if (!await gate.WaitAsync(0, ct)) return;
        try
        {
            // No tracked caller snapshot may decide recovery. Another scope/process can have
            // advanced the same durable action while this caller waited for the recipient gate.
            release = await store.ReadReleaseAsync(releaseId, ct);
            if (release.State == RunnerSeatReleaseState.Confirmed) return;
            if (release.State == RunnerSeatReleaseState.Unresolved)
            {
                await ReconcileAsync(release, observation, ct);
                return;
            }
            if (release.State != RunnerSeatReleaseState.Reserved) return;
            var source = await ReleaseSourceAsync(release, verify: true, ct);
            if (await RequiresPublicationAsync(release, recoveryOnly: false, ct) && source is null) return;
            // Production never installs BoundaryAsync, so the second read is a duplicate.
            // A fixture cut still re-reads, and a missing source still records PublicationRequired.
            if (BoundaryAsync is not null)
            {
                await BoundaryAsync("BeforeDispatch", ct);
                // The pre-boundary read cannot see a source change made at this cut.
                source = await ReleaseSourceAsync(release, verify: true, ct);
                if (await RequiresPublicationAsync(release, recoveryOnly: false, ct) && source is null)
                {
                    await PendingAsync(release, nameof(TerminalRunnerSeatDecision.PublicationRequired), ct);
                    return;
                }
            }
            if (!await RunnerReadyAsync(release, ct))
            {
                await PendingAsync(release, "Unknown", ct);
                return;
            }
            if (observation.UseCapturedDeliveryEvidence)
            {
                // A persisted token survives a server restart, but is never fresh authority.
                // In particular runner restart/adoption loses capture while retaining identity.
                var fresh = await ObserveCapturedCandidateAsync(release.RunnerId, release.RunnerStoreId,
                    release.SessionId, release.AcceptedStartedAt, ct);
                if (fresh.Hold is not null || fresh.Observation?.Token != release.ObservationToken)
                {
                    await PendingAsync(release, fresh.Hold?.ToString() ?? "StaleObservation", ct);
                    return;
                }
            }

            // Queue gate -> short task/release/session transaction. Commit before touching the
            // wire. Unresolved means "may have sent", including death immediately after commit.
            await using (var tx = await unitOfWork.BeginAsync(ct, joinExisting: false))
            {
                await LockIdentityAsync(release, ct);
                if (await RevalidateAsync(release, recoveryOnly: false, ct) is { } refusal)
                {
                    await PendingAsync(release, refusal.ToString(), ct);
                    await tx.CommitAsync(ct);
                    return;
                }
                var updatedAt = clock.GetUtcNow().UtcDateTime;
                var changed = await store.MarkSendIntentAsync(release, updatedAt, ct);
                await tx.CommitAsync(ct);
                if (changed != 1) return;
            }
            release.Revision++;
            release.State = RunnerSeatReleaseState.Unresolved;
            TerminalSeatReleaseResult result;
            try
            {
                result = await SeatClient(release.RunnerId).ReleaseTerminalSeatAsync(release.SessionId,
                    source?.ToRunnerReleaseRequest(observation, release.ObservationToken!)
                        ?? new(release.ActionId!.Value, observation, release.ObservationToken!), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The committed send intent is already the recovery record. No new action ID,
                // force-release fallback or inferred success after a dropped response.
                return;
            }
            if (BoundaryAsync is not null) await BoundaryAsync("BeforeResponse", ct);
            if (result.SessionId != release.SessionId || result.ActionId != release.ActionId
                || (result.AcceptedStartedAt != release.AcceptedStartedAt
                    && !(result.Outcome == TerminalSeatReleaseOutcome.AlreadyAbsent && result.AcceptedStartedAt is null)))
            {
                await PendingAsync(release, "MismatchedReceipt", ct);
                return;
            }
            if (!result.ConfirmsExit)
            {
                await PendingAsync(release, result.Outcome.ToString(), ct);
                return;
            }
            if (await RunnerReadyAsync(release, ct))
                await ConfirmAsync(release, result.Outcome, recoveryOnly: false, ct);
        }
        finally { gate.Release(); }
    }

    /// <summary>Read-only recovery of an already-sent release for an accepted answer. The
    /// rollout switch must not strand input; this path cannot qualify or send another kill.</summary>
    internal async Task ReconcileAcceptedAnswerAsync(Guid releaseId, CancellationToken ct)
    {
        var release = await store.FindReleaseAsync(releaseId, ct);
        if (release is not { State: RunnerSeatReleaseState.Unresolved, ActionId: not null }) return;
        var gate = queue.GetLock(release.SessionId);
        await gate.WaitAsync(ct);
        try
        {
            release = await store.ReadReleaseAsync(releaseId, ct);
            if (release.State == RunnerSeatReleaseState.Unresolved)
                await ReconcileAsync(release, null, ct);
        }
        finally { gate.Release(); }
    }

    private async Task ReconcileAsync(RunnerSeatRelease release,
        TerminalSeatObservationRequest? observation, CancellationToken ct)
    {
        // With no observation this is audit-only recovery: it cannot qualify or send.
        // CARD-0667 actions already sent before parks existed still need fresh absence
        // reconciliation. An extant park always retains its source checks, even here.
        var recoveryOnly = observation is null;
        if (await RevalidateAsync(release, recoveryOnly, ct) is not null || !await RunnerReadyAsync(release, ct)) return;
        var source = await ReleaseSourceAsync(release, verify: true, ct);
        if (await RequiresPublicationAsync(release, recoveryOnly, ct) && source is null) return;
        RunnerInventory inventory;
        try { inventory = await DiscoveryInventoryAsync(release.RunnerId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return; }
        // Available means a complete fresh List RPC, not a heartbeat or an error's empty list.
        // Recheck recovery/store after the RPC too: a disconnect or adoption can race List.
        if (inventory is not RunnerInventory.Available available || !await RunnerReadyAsync(release, ct)) return;
        var seats = available.Sessions.Where(s => s.SessionId == release.SessionId).ToArray();
        if (seats.Length == 0)
        {
            if (source is not null && !await VerifyExitedParkAsync(release, source, ct)) return;
            await ConfirmAsync(release, TerminalSeatReleaseOutcome.AlreadyAbsent, recoveryOnly, ct);
            return;
        }
        if (seats.Length != 1 || seats[0].AcceptedStartedAt != release.AcceptedStartedAt
            || seats[0].Pending is not null) return;
        if (seats[0].Status == "Exited")
        {
            if (source is not null && !await VerifyExitedParkAsync(release, source, ct)) return;
            await ConfirmAsync(release, TerminalSeatReleaseOutcome.AlreadyExited, recoveryOnly, ct);
            return;
        }

        // A remaining seat needs new runner qualification, never a replay of the ambiguous
        // action. Reusing its token would spend old authority after an unknown interval.
        if (observation is null || !options.Value.AutomaticEnabled) return;
        TerminalSeatObservation fresh;
        try
        {
            if (observation.UseCapturedDeliveryEvidence)
            {
                var evidence = await ObserveCapturedCandidateAsync(release.RunnerId, release.RunnerStoreId,
                    release.SessionId, release.AcceptedStartedAt, ct);
                if (evidence.Hold is not null || evidence.Observation is null) return;
                fresh = evidence.Observation;
            }
            else fresh = await runners.Resolve(release.RunnerId).ObserveTerminalSeatAsync(release.SessionId, observation, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return; }
        if (fresh.Status != TerminalSeatQualificationStatus.Qualified
            || fresh.StableFor < TimeSpan.FromSeconds(120) || string.IsNullOrWhiteSpace(fresh.Token)
            || fresh.Token == release.ObservationToken || fresh.Transcript.Status != TerminalTranscriptReadStatus.Success
            || fresh.Transcript.Verdict != TerminalTranscriptVerdict.Idle) return;
        if (!await RunnerReadyAsync(release, ct)) return;
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await LockIdentityAsync(release, ct);
        if (await RevalidateAsync(release, recoveryOnly: false, ct) is null)
        {
            var actionId = source == null ? Guid.NewGuid() : source.Request.Binding.ActionId;
            var updatedAt = clock.GetUtcNow().UtcDateTime;
            await store.ReserveRetryAsync(release, actionId, fresh, updatedAt, ct);
        }
        await tx.CommitAsync(ct);
        // The next advance must revalidate this new reservation again before dispatch.
    }

    private async Task<bool> RunnerReadyAsync(RunnerSeatRelease release, CancellationToken ct)
    {
        try
        {
            if (runners.RemoteInventoryPending(release.RunnerId)
                || (runners.GetLiveStoreId(release.RunnerId) is Guid liveStore && liveStore != release.RunnerStoreId)) return false;
            var descriptor = await runners.DescribeAsync(release.RunnerId, ct);
            return descriptor is { Available: true, DispatchEligible: true, Stale: false }
                && (descriptor.RunnerId == release.RunnerId || (RunnerRequestIntent.IsDesktopAlias(descriptor.RunnerId)
                    && RunnerRequestIntent.IsDesktopAlias(release.RunnerId)))
                && descriptor.Capabilities?.RunnerStoreId == release.RunnerStoreId
                && descriptor.Capabilities.Features?.Contains(RunnerCapabilityFeatures.TerminalSeatReleaseV1) == true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return false; }
    }

    private Task<bool> RequiresPublicationAsync(RunnerSeatRelease release, bool recoveryOnly, CancellationToken ct) =>
        store.RequiresPublicationAsync(release, recoveryOnly, ct);

    private async Task<TaskParkPublicationEvidence?> ReleaseSourceAsync(RunnerSeatRelease release, bool verify, CancellationToken ct)
    {
        if (publication is null || release.ActionId is not Guid parkId) return null;
        var park = await store.FindParkAsync(parkId, ct);
        if (park is null || park.RunnerSeatReleaseId != release.Id || park.TaskId != release.TaskId
            || park.Attempt != release.Attempt || park.BlockEventId != release.SettlementEventId
            || park.SessionId != release.SessionId || park.RunnerStoreId != release.RunnerStoreId
            || park.AcceptedStartedAt != release.AcceptedStartedAt) return null;
        return verify ? (await publication.VerifyAsync(parkId, ct)).Evidence : await publication.ReadEvidenceAsync(parkId, ct);
    }

    private async Task<bool> VerifyExitedParkAsync(RunnerSeatRelease release, TaskParkPublicationEvidence source, CancellationToken ct)
    {
        // Inventory absence is insufficient for a park: the version-2 runner path rechecks
        // its retained checkout under the generation gate, including after a runner restart.
        try
        {
            var result = await SeatClient(release.RunnerId).ReleaseTerminalSeatAsync(release.SessionId,
                source.ToRunnerReleaseRequest(new(release.RunnerStoreId, release.AcceptedStartedAt, "", -1,
                    UseCapturedDeliveryEvidence: true), release.ObservationToken!), ct);
            return result.SessionId == release.SessionId && result.ActionId == release.ActionId && result.ConfirmsExit
                && (result.AcceptedStartedAt == release.AcceptedStartedAt
                    || result.Outcome == TerminalSeatReleaseOutcome.AlreadyAbsent && result.AcceptedStartedAt is null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return false; }
    }

    private async Task<TerminalRunnerSeatDecision?> SettlementAgeAsync(AgentTask task, CancellationToken ct)
    {
        if (task.Status != AgentTaskStatus.Blocked) return policy.SettlementAge(task, clock.GetUtcNow().UtcDateTime);
        var at = await store.LatestBlockedAtAsync(task.Id, ct);
        return at is null || clock.GetUtcNow().UtcDateTime - at < TimeSpan.FromSeconds(120)
            ? TerminalRunnerSeatDecision.SettlementTooYoung : null;
    }

    private async Task LockIdentityAsync(RunnerSeatRelease release, CancellationToken ct)
    {
        // Match released-answer admission lock ordering.
        if (release.TaskId is Guid taskId)
            await rowLocks.LockAsync<AgentTask>(taskId, ct);
        await rowLocks.LockAsync<RunnerSeatRelease>(release.Id, ct);
        await rowLocks.LockAsync<AgentSession>(release.SessionId, ct);
    }

    private async Task<TerminalRunnerSeatDecision?> RevalidateAsync(
        RunnerSeatRelease release, bool recoveryOnly, CancellationToken ct)
    {
        if (release.TaskId is null) return await RowlessHoldAsync(release, ct);
        var task = await store.FindTaskAsync(release.TaskId, ct);
        if (policy.TerminalAttempt(task, parking: task?.Status == AgentTaskStatus.Blocked) is { } terminal) return terminal;
        if (task!.Attempt != release.Attempt || task.ConcurrencyToken != release.SettlementRevision
            || task.CompletedAt != release.SettledAt || task.AgentSessionId != release.SessionId
            || task.AgentId != release.AgentId || release.ReasonCode != $"Reserved:{task.Status}")
            return TerminalRunnerSeatDecision.StaleAttempt;
        if (await store.SettlementEventAsync(task, ct) != release.SettlementEventId)
            return TerminalRunnerSeatDecision.StaleAttempt;
        if (await RequiresPublicationAsync(release, recoveryOnly, ct)
            && await ReleaseSourceAsync(release, verify: false, ct) is null)
            return TerminalRunnerSeatDecision.PublicationRequired;
        var session = await store.FindSessionAsync(release.SessionId, ct);
        if (session is not null && (session.RunnerId != release.RunnerId || session.RunnerStoreId != release.RunnerStoreId
            || session.StartedAt != release.AcceptedStartedAt)) return TerminalRunnerSeatDecision.IdentityUnknown;
        if (session?.StandingAgentId is not null || session?.CardId is not null)
            return TerminalRunnerSeatDecision.StandingOwner;
        var sessionKey = release.SessionId.ToString("D");
        var agents = await store.ReadAgentsAsync(task.AgentId, sessionKey, ct);
        if (policy.Custody(task, null) is { } taskCustody) return taskCustody;
        foreach (var agent in agents)
            if (policy.Custody(task, agent) is { } custody) return custody;
        var agentIds = agents.Select(a => a.Id).ToArray();
        var owners = await store.ReadOtherOwnersAsync(task, release.SessionId, agentIds, ct);
        if (owners.Any(t => t.Status == AgentTaskStatus.Blocked || policy.TerminalAttempt(t) is not null)) return TerminalRunnerSeatDecision.Owned;
        if (await SettlementAgeAsync(task, ct) is { } age) return age;
        if (await store.HasPendingDeliveryAsync(release.SessionId, ct)) return TerminalRunnerSeatDecision.PendingDelivery;
        if (session is null) return null; // Fresh runner proof, not a missing server projection, supplies idle authority.
        var state = await states.ReadAsync(release.SessionId, ct);
        if (state.Readiness != SessionStateReadiness.Ready || state.AcceptedGeneration != session.StartedAt)
            return TerminalRunnerSeatDecision.Unknown;
        return state.Working ? TerminalRunnerSeatDecision.Working : null;
    }

    private async Task ConfirmAsync(
        RunnerSeatRelease release, TerminalSeatReleaseOutcome outcome, bool recoveryOnly, CancellationToken ct)
    {
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await LockIdentityAsync(release, ct);
        if (await RevalidateAsync(release, recoveryOnly, ct) is { } refusal)
        {
            await PendingAsync(release, refusal.ToString(), ct);
            await tx.CommitAsync(ct);
            return;
        }
        var now = clock.GetUtcNow().UtcDateTime;
        var changed = await store.ConfirmAsync(release, outcome, now, ct);
        if (changed == 1)
        {
            await store.StopSessionAsync(release, now, ct);
            var parked = await store.MarkParkedAsync(release, now, ct);
            if (parked == 1)
                await store.StopParkedAgentAsync(release, now, ct);
        }
        await tx.CommitAsync(ct);
        if (changed == 1 && release.TaskId is Guid confirmedTask)
            legacyConfirmations?.Add(confirmedTask);
    }

    private async Task PendingAsync(RunnerSeatRelease release, string outcome, CancellationToken ct)
    {
        var updatedAt = clock.GetUtcNow().UtcDateTime;
        await store.MarkPendingAsync(release, outcome, updatedAt, ct);
    }

    public async Task<TerminalRunnerSeatReservation> RegisterAndReserveAsync(
        Guid taskId, TerminalSeatObservationRequest observation, CancellationToken ct)
    {
        if (!options.Value.AutomaticEnabled) return new(null, TerminalRunnerSeatDecision.Disabled);
        // Never let a caller's ambient/uncommitted settlement become release authority.
        if (unitOfWork.InTransaction || System.Transactions.Transaction.Current is not null)
            return new(null, TerminalRunnerSeatDecision.IncompleteAttempt);
        var task = await store.FindTaskAsync(taskId, ct);
        if (TerminalAttempt(task) is { } refusal) return new(null, refusal);
        if (task!.Status == AgentTaskStatus.Blocked)
        {
            var park = await CurrentParkAsync(task, ct);
            if (!ParkingEnabled || park is null || publication is null
                || (await publication.VerifyAsync(park.Id, ct)).Evidence is null)
                return new(null, TerminalRunnerSeatDecision.PublicationRequired);
        }
        if (task!.AgentSessionId is not Guid sessionId) return new(null, TerminalRunnerSeatDecision.IdentityUnknown);
        var session = await store.FindSessionAsync(sessionId, ct);
        var runnerId = session?.RunnerId ?? (observation.UseCapturedDeliveryEvidence ? task.RunnerId : null);
        if (observation.ExpectedRunnerStoreId == Guid.Empty || observation.ExpectedAcceptedStartedAt == default
            || runnerId is null || (session is not null && (session.RunnerStoreId != observation.ExpectedRunnerStoreId
            || session.StartedAt != observation.ExpectedAcceptedStartedAt)))
            return new(null, TerminalRunnerSeatDecision.IdentityUnknown);
        var now = clock.GetUtcNow().UtcDateTime;
        var release = await store.FindGenerationAsync(runnerId, observation.ExpectedRunnerStoreId, sessionId, observation.ExpectedAcceptedStartedAt, ct);
        if (release is null)
        {
            // Conflict-safe insert keeps the unique generation identity even across processes.
            var id = Guid.NewGuid();
            var settlementEventId = await store.SettlementEventAsync(task, ct);
            await store.InsertAttemptAsync(id, runnerId, sessionId, observation, task, settlementEventId, now, ct);
            release = await store.ReadGenerationAsync(runnerId, observation.ExpectedRunnerStoreId, sessionId, observation.ExpectedAcceptedStartedAt, ct);
        }
        if (release.TaskId != task.Id || release.Attempt != task.Attempt
            || release.SettlementRevision != task.ConcurrencyToken || release.SettledAt != task.CompletedAt)
            return new(release.Id, TerminalRunnerSeatDecision.StaleAttempt);
        if (release.State != RunnerSeatReleaseState.Observing)
            return new(release.Id, TerminalRunnerSeatDecision.AlreadyReserved);

        // The same recipient gate serializes normal queue mutation. Never enter it from a SQL
        // transaction or transcript-state lease, and never call a lock-taking queue operation here.
        var gate = queue.GetLock(sessionId);
        if (!await gate.WaitAsync(0, ct))
            return await HoldAsync(release, TerminalRunnerSeatDecision.PendingDelivery, ct);
        try
        {
            if (session?.StandingAgentId is not null || session?.CardId is not null)
                return await HoldAsync(release, TerminalRunnerSeatDecision.StandingOwner, ct);
            var sessionKey = sessionId.ToString("D");
            var agents = await store.ReadAgentsAsync(task.AgentId, session?.StandingAgentId, sessionKey, ct);
            if (policy.Custody(task, null) is { } taskCustody)
                return await HoldAsync(release, taskCustody, ct);
            foreach (var agent in agents)
                if (policy.Custody(task, agent) is { } custody)
                    return await HoldAsync(release, custody, ct);
            var agentIds = agents.Select(a => a.Id).ToArray();
            var owners = await store.ReadOtherOwnersAsync(task, sessionId, agentIds, ct);
            if (owners.Any(t => t.Status == AgentTaskStatus.Blocked || policy.TerminalAttempt(t) is not null))
                return await HoldAsync(release, TerminalRunnerSeatDecision.Owned, ct);
            if (await SettlementAgeAsync(task, ct) is { } age)
                return await HoldAsync(release, age, ct);
            if (await store.HasPendingDeliveryAsync(sessionId, ct))
                return await HoldAsync(release, TerminalRunnerSeatDecision.PendingDelivery, ct);

            if (session is not null)
            {
                var state = await states.ReadAsync(sessionId, ct);
                if (state.Readiness != SessionStateReadiness.Ready || state.AcceptedGeneration != session.StartedAt)
                    return await HoldAsync(release, TerminalRunnerSeatDecision.Unknown, ct);
                if (state.Working)
                    return await HoldAsync(release, TerminalRunnerSeatDecision.Working, ct);
            }

            // Server clock before the observation RPC. Latency can only make the legacy window stricter.
            var observedAt = clock.GetUtcNow();
            TerminalSeatObservation observed;
            try
            {
                if (observation.UseCapturedDeliveryEvidence)
                {
                    var evidence = await ObserveCapturedCandidateAsync(runnerId, release.RunnerStoreId,
                        sessionId, release.AcceptedStartedAt, ct);
                    if (evidence.Hold is { } hold) return await HoldAsync(release, hold, ct);
                    observed = evidence.Observation!;
                }
                else
                {
                    if (runners.GetLiveStoreId(runnerId) != release.RunnerStoreId)
                        return await HoldAsync(release, TerminalRunnerSeatDecision.IdentityUnknown, ct);
                    var descriptor = await runners.DescribeAsync(runnerId, ct);
                    if (descriptor is not { Available: true, DispatchEligible: true, Stale: false }
                        || runners.RemoteInventoryPending(runnerId))
                        return await HoldAsync(release, TerminalRunnerSeatDecision.Unknown, ct);
                    if (descriptor.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.TerminalSeatReleaseV1) != true)
                        return await HoldAsync(release, TerminalRunnerSeatDecision.Unsupported, ct);
                    observed = await SeatClient(runnerId).ObserveTerminalSeatAsync(sessionId, observation, ct);
                }
            }
            catch (NotSupportedException)
            {
                return await HoldAsync(release, TerminalRunnerSeatDecision.Unsupported, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Unavailable is never an absence/exit certificate. Persist only a bounded code.
                return await HoldAsync(release, TerminalRunnerSeatDecision.Unknown, ct);
            }
            if (observed.Status != TerminalSeatQualificationStatus.Qualified)
                return await HoldAsync(release, observed.Status switch
                {
                    TerminalSeatQualificationStatus.Working => TerminalRunnerSeatDecision.Working,
                    TerminalSeatQualificationStatus.Waiting => TerminalRunnerSeatDecision.Waiting,
                    _ => TerminalRunnerSeatDecision.Unknown
                }, ct);
            // StableFor is measured by the runner; never subtract its timestamps from our clock.
            if (observed.StableFor < TimeSpan.FromSeconds(120)
                || observed.Transcript.Status != TerminalTranscriptReadStatus.Success
                || observed.Transcript.Verdict != TerminalTranscriptVerdict.Idle
                || string.IsNullOrWhiteSpace(observed.Token))
                return await HoldAsync(release, TerminalRunnerSeatDecision.Unknown, ct);
            if (task.Status == AgentTaskStatus.Blocked)
            {
                var window = await CurrentParkAsync(task, ct);
                if (window is not null && !FreshLegacyWindow(window, observed, observedAt))
                    return await HoldAsync(release, TerminalRunnerSeatDecision.Waiting, ct);
            }
            if (BoundaryAsync is not null) await BoundaryAsync("BeforeReservation", ct);
            if (task.Status == AgentTaskStatus.Blocked && publication is not null)
            {
                var latest = await store.ReadTaskAsync(task.Id, ct);
                var current = await CurrentParkAsync(latest, ct);
                if (current is null || (await publication.VerifyAsync(current.Id, ct)).Evidence is null)
                    return await HoldAsync(release, TerminalRunnerSeatDecision.PublicationRequired, ct);
            }
            var changed = await TryReserveAsync(release, task, observed, ct, observedAt);
            return new(release.Id, changed == 1 ? TerminalRunnerSeatDecision.Reserved : TerminalRunnerSeatDecision.StaleAttempt);
        }
        finally { gate.Release(); }
    }

    private async Task<TerminalRunnerSeatReservation> HoldAsync(
        RunnerSeatRelease expected, TerminalRunnerSeatDecision reason, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await store.RecordHoldAsync(expected, reason.ToString(), now, ct);
        return new(expected.Id, reason);
    }

    internal async Task<int> TryReserveAsync(RunnerSeatRelease expected, AgentTask task,
        TerminalSeatObservation observed, CancellationToken ct, DateTimeOffset? observedAt = null)
    {
        if (!options.Value.AutomaticEnabled || expected.State != RunnerSeatReleaseState.Observing
            || expected.ActionId is not null || observed.Status != TerminalSeatQualificationStatus.Qualified
            || string.IsNullOrWhiteSpace(observed.Token) || unitOfWork.InTransaction
            || System.Transactions.Transaction.Current is not null)
            return 0;
        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await LockIdentityAsync(expected, ct);
        var current = await store.FindTaskAsync(task.Id, ct);
        if (current is null || await store.SettlementEventAsync(current, ct) != expected.SettlementEventId) return 0;
        AgentTaskPark? park = null;
        if (task.Status == AgentTaskStatus.Blocked)
        {
            park = await CurrentParkAsync(current, ct);
            if (!ParkingEnabled || park is null || publication is null || park.State != AgentTaskParkState.Published
                || await publication.ReadEvidenceAsync(park.Id, ct) is null
                || !FreshLegacyWindow(park, observed, observedAt ?? clock.GetUtcNow())) return 0;
        }
        var actionId = park?.Id ?? Guid.NewGuid();
        // Revision is the sole ledger compare-and-swap fence. Two readers of the same existing
        // row must report the actual affected count, not success from a tracked SaveChanges.
        var changed = await store.ReserveAttemptAsync(expected, task, actionId, observed, now, ct);
        if (changed == 1 && park is not null)
        {
            var linked = await store.LinkParkAsync(park, expected, now, ct);
            if (linked != 1) return 0;
        }
        await tx.CommitAsync(ct);
        return changed;
    }



    /// <summary>
    /// Legacy discovery must not treat an old CompletedAt or a long silence as the idle window.
    /// StableFor is only a runner-measured duration. The server clock read before the observation
    /// must be at least 120 seconds after this episode was created. FirstObservedAt is ignored,
    /// so a skewed runner clock cannot shorten or open the window.
    /// </summary>
    private static bool FreshLegacyWindow(AgentTaskPark park, TerminalSeatObservation observed, DateTimeOffset observedAt)
    {
        if (!park.LegacyDiscovery) return true;
        if (observed.StableFor < TimeSpan.FromSeconds(120)) return false;
        var opened = park.CreatedAt.Kind == DateTimeKind.Local
            ? park.CreatedAt.ToUniversalTime()
            : DateTime.SpecifyKind(park.CreatedAt, DateTimeKind.Utc);
        return observedAt.UtcDateTime - opened >= TimeSpan.FromSeconds(120);
    }

    private async Task<AgentTaskPark?> CurrentParkAsync(AgentTask task, CancellationToken ct)
    {
        var blockId = await store.SettlementEventAsync(task, ct);
        return await store.FindCurrentParkAsync(task, blockId, ct);
    }
}
