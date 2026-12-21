using System.Globalization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0653: list the seats a phone-home runner remembers, and force-release one or the orphans.
/// Release kills the process tree, drops the runner's durable manifest, and stamps the desktop
/// session so reconciliation does not treat it as still live. CARD-1729 Phase 9: the persistence is
/// <see cref="IRunnerSlotStore"/>, and transactions and saves go through the caller's <see cref="IUnitOfWork"/> on the
/// same scope.
/// </summary>
public static partial class RunnerSlotService
{
    public static bool OccupiesCapacity(string? status) =>
        !string.IsNullOrEmpty(status)
        && !status.Equals("Exited", StringComparison.OrdinalIgnoreCase)
        && !status.Equals("Failed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// An orphan has no live desktop session, or a live one with no owner task (Queued,
    /// Dispatched, Working or Blocked), unless that session is a warm pool delegate the
    /// process-release invariant is keeping on purpose. The flag is display and selection,
    /// never release authority.
    /// </summary>
    public static bool IsOrphan(bool desktopLive, bool openTask, bool pooledWarm) =>
        !pooledWarm && (!desktopLive || !openTask);

    public static async Task<RunnerSlotsDto> ListAsync(
        ISessionRunnerDirectory directory, IRunnerSlotStore store, string runnerId, CancellationToken ct)
    {
        var sessions = await directory.Resolve(runnerId).ListAsync(ct);
        var ids = sessions.Select(s => s.SessionId).ToArray();
        var desktop = await LoadDesktopAsync(store, ids, ct);
        var now = DateTime.UtcNow;
        var slots = sessions.Select(session =>
        {
            desktop.TryGetValue(session.SessionId, out var row);
            var occupies = OccupiesCapacity(session.Status);
            var orphan = IsOrphan(row.Live, row.OpenTaskId is not null, row.PooledWarm);
            var age = session.StartedAt == default
                ? 0
                : Math.Max(0, (int)(now - session.StartedAt.ToUniversalTime()).TotalSeconds);
            return new RunnerSlotDto(
                session.SessionId,
                session.Status,
                session.ExitReason.ToString(),
                age,
                occupies,
                orphan,
                session.Pid,
                session.VerificationBinding?.Backend,
                session.VerificationBinding?.ExecutionId,
                row.Status,
                row.OpenTaskId,
                ToPark(row.Park));
        }).ToArray();
        var capacity = directory.DeclaredCapacity(runnerId);
        return new RunnerSlotsDto(runnerId, capacity, slots.Count(s => s.OccupiesCapacity), slots);
    }

    public static async Task<RunnerSlotReleaseDto> ReleaseAsync(
        ISessionRunnerDirectory directory, IRunnerSlotStore store, IUnitOfWork work, string runnerId, Guid sessionId,
        string? reason, CancellationToken ct, ICollection<Guid>? intents = null)
    {
        var text = RequireReason(reason);
        await ReleaseOneAsync(directory, store, work, runnerId, sessionId, text, seat: null, intents, ct);
        return new RunnerSlotReleaseDto(1, [sessionId]);
    }

    internal static Task<bool> ReleaseForGhostSweepAsync(
        ISessionRunnerDirectory directory, IRunnerSlotStore store, IUnitOfWork work, string runnerId, GhostSeatBinding seat,
        string reason, CancellationToken ct) =>
        ReleaseOneAsync(directory, store, work, runnerId, seat.SessionId, reason, seat, intents: null, ct);

    public static async Task<RunnerSlotReleaseDto> ReleaseOrphansAsync(
        string runnerId, string? reason, CancellationToken ct, TerminalRunnerSeatReleaseService? terminalSeats = null)
    {
        RequireReason(reason);
        // An orphan label is selection, never force authority. A missing/disabled coordinator
        // holds the sweep; explicit single-seat operator release keeps its separate contract.
        return terminalSeats is null ? new(0, [], Candidates: 0, Deferred: 0)
            : await terminalSeats.ReleaseOrphansAsync(runnerId, reason, ct);
    }

    /// <summary>
    /// Finish desktop audits whose runner release may have happened and whose save did not. This
    /// audits ordinary releases only once the runner no longer
    /// lists the session. A seat the runner still holds stays pending, so a refused or stale
    /// release is never retried here. An intent from an orphan sweep is re-checked first: a
    /// seat a task claimed since the sweep is marked failed and its desktop row is left alone.
    /// Each intent is isolated, so one that throws (an unreachable runner, a failed save) does
    /// not block the rest; it stays pending for the next pass. Runs at startup, on the
    /// <c>RunnerSlotReconcileJob</c> schedule, and after a failed force-release request.
    /// For a <c>pending:kill-generation:</c> intent (CARD-0679 D-7) the kill was
    /// already decided by a failed launch, so it is sent, conditional on the recorded generation,
    /// once the runner resolves. A withheld Linux custody release retries dead-host recovery for
    /// the exact sealed binding and retains its original runner-side host and namespace fences.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> ReconcilePendingReleasesAsync(
        ISessionRunnerDirectory directory, IRunnerSlotStore store, IUnitOfWork work, CancellationToken ct,
        TimeProvider? clock = null, bool localCustodyOnly = false)
    {
        clock ??= TimeProvider.System;
        var pending = await store.ListPendingAsync(localCustodyOnly, ct);
        var finished = new List<Guid>();
        foreach (var intent in pending)
        {
            try
            {
                if (intent.SessionId is not Guid sessionId)
                {
                    await store.MarkPendingAsync(intent.Id, FailedPrefix + "the intent names no session", ct);
                    continue;
                }

                if (TryParseKillGeneration(intent.FailureReason!, out var killRunnerId, out var generation))
                {
                    if (await KillGenerationAsync(directory, store, work, intent.Id, killRunnerId, sessionId, generation, clock, ct) is not null)
                        finished.Add(sessionId);
                    continue;
                }

                if (intent.FailureReason!.StartsWith(PendingCustodyReleasePrefix, StringComparison.Ordinal))
                {
                    if (CustodyReleaseRetry.Parse(intent.FailureReason) is { } retry
                        && retry.NotBefore <= clock.GetUtcNow().UtcDateTime
                        && await RetryCustodyReleaseAsync(directory, store, work, intent.Id, sessionId, clock, ct))
                        finished.Add(sessionId);
                    continue;
                }

                var (runnerId, fromOrphanSweep) = ParsePending(intent.FailureReason!);

                var runner = directory.Resolve(runnerId);
                var listed = await runner.ListAsync(ct);
                if (listed.Any(session => session.SessionId == sessionId))
                    continue;
                if (fromOrphanSweep)
                {
                    var current = await LoadDesktopAsync(store, [sessionId], ct);
                    var row = current[sessionId];
                    if (!IsOrphan(row.Live, row.OpenTaskId is not null, row.PooledWarm))
                    {
                        await store.MarkPendingAsync(intent.Id, FailedPrefix + "the seat was claimed after the orphan sweep", ct);
                        continue;
                    }
                }

                if (await FinishAsync(store, work, runnerId, sessionId, intent.Id, intent.Message,
                        directRecoveryRunner: fromOrphanSweep ? null : runner, ct))
                    finished.Add(sessionId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                work.Discard();
            }
        }

        return finished;
    }

    /// <summary>
    /// Where each of the given intents stands: <c>released</c> once audited, <c>failed</c> when
    /// refused or claimed, <c>closed</c> after an operator closes it, or <c>pending</c>.
    /// </summary>
    public static async Task<IReadOnlyList<RunnerSlotIntentOutcomeDto>> IntentOutcomesAsync(
        IRunnerSlotStore store, IReadOnlyCollection<Guid> intentIds, CancellationToken ct)
    {
        if (intentIds.Count == 0)
            return [];
        var rows = await store.ListIntentStatesAsync(intentIds, ct);
        return rows.Select(row => new RunnerSlotIntentOutcomeDto(
            row.Id,
            row.SessionId ?? Guid.Empty,
            row.FailureReason == ReconciledMarker
                || row.FailureReason?.StartsWith(ReconciledMarker + ":" + CustodyReleaseMarker, StringComparison.Ordinal) == true
                ? "released"
                : row.FailureReason?.StartsWith(FailedPrefix, StringComparison.Ordinal) == true ? "failed"
                : row.FailureReason?.StartsWith(ClosedPrefix, StringComparison.Ordinal) == true ? "closed"
                : "pending")).ToArray();
    }

    public static async Task<RunnerSlotIntentHistoryDto> GetIntentAsync(
        IRunnerSlotStore store, Guid intentId, CancellationToken ct) =>
        await store.FindIntentAsync(intentId, ct)
        ?? throw new NotFoundException("Runner slot release intent", intentId);

    internal static async Task<RunnerSlotPendingIntentsPageDto> ListPendingIntentsAsync(
        IRunnerSlotStore store, string? runnerId, Guid? sessionId, Guid? after, int limit, CancellationToken ct)
    {
        RunnerSlotPendingRunnerFilter? runner = null;
        if (runnerId is { Length: > 0 })
        {
            var custodyRunner = RunnerRequestIntent.CanonicalRunnerId(runnerId) ?? PhoneHomeProtocol.LocalRunnerId;
            runner = new RunnerSlotPendingRunnerFilter(
                PendingPrefix + runnerId,
                PendingPrefix + OrphanMarker + runnerId,
                PendingKillGenerationPrefix + runnerId + ":",
                PendingCustodyReleasePrefix + custodyRunner + ":");
        }
        var intents = await store.ListPendingPageAsync(runner, sessionId, after, limit + 1, ct);
        if (intents.Count <= limit)
            return new(intents, null);
        intents.RemoveAt(limit);
        return new(intents, intents[^1].IntentId);
    }

    public static async Task<RunnerSlotIntentHistoryDto> CloseIntentAsync(
        IRunnerSlotStore store, Guid intentId, string requester, string evidence, TimeProvider clock, CancellationToken ct)
    {
        var intent = await GetIntentAsync(store, intentId, ct);
        if (intent.FailureReason?.StartsWith(PendingPrefix, StringComparison.Ordinal) == true)
        {
            var custody = CustodyReleaseRetry.Parse(intent.FailureReason);
            var prefix = custody is null ? ClosedPrefix : ClosedPrefix + custody.Identity + " ";
            var outcome = $"{prefix}{clock.GetUtcNow():O} by {requester}: {evidence}";
            var originalState = $" (was {intent.FailureReason})";
            if (outcome.Length + originalState.Length <= AgentIncident.FailureReasonMaxLength)
                outcome += originalState;
            if (await store.MarkPendingAsync(intentId, outcome, ct) == 1)
                return intent with { FailureReason = outcome };
        }

        throw new ConflictException("The runner slot release intent has already settled.", "runner_slot_intent_settled");
    }

    /// <summary>
    /// Record remote termination authority in the same transaction as the non-resumable
    /// state. The first attempt and every retry use the same locked generation intent.
    /// </summary>
    public static async Task<Guid> RecordDeferredKillAsync(
        IRunnerSlotStore store, IUnitOfWork work, string runnerId, Guid sessionId, DateTime acceptedGeneration, string reason,
        CancellationToken ct)
    {
        var message = string.IsNullOrWhiteSpace(reason) ? "deferred kill after a failed remote launch" : reason.Trim();
        if (message.Length > AgentIncident.MessageMaxLength)
            message = message[..AgentIncident.MessageMaxLength];
        var reasonKey = KillMarker(runnerId, acceptedGeneration);
        return await RecordPendingOnceAsync(store, work, NewIntent(sessionId, message, reasonKey), ct);
    }

    private static string KillMarker(string runnerId, DateTime generation) =>
        PendingKillGenerationPrefix + runnerId + ":" + generation.Ticks;

    internal static async Task<bool> HasDeferredKillAsync(IRunnerSlotStore store, AgentSession session, CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(session.RunnerId) && await store.FindObligationAsync(session.Id,
            KillMarker(session.RunnerId, SessionGeneration.Normalize(session.StartedAt)), null, ct) is not null;

    // FailureReason is the stable lookup and deduplication key. Keep the deadline
    // in a single replaceable first line of this intent's operator-visible message.
    private const string KillRetryPrefix = "Retry after ";

    internal static string KillRetryMessage(DateTime now, string reason) =>
        ColumnText.Clip(FormattableString.Invariant($"{KillRetryPrefix}{now.AddMinutes(2):O}\n{reason}"),
            AgentIncident.MessageMaxLength);

    private static DateTime ReadKillDeadline(string message, out string reason)
    {
        reason = message;
        var end = message.IndexOf('\n');
        if (end <= KillRetryPrefix.Length || !message.StartsWith(KillRetryPrefix, StringComparison.Ordinal)
            || !DateTime.TryParseExact(message.AsSpan(KillRetryPrefix.Length, end - KillRetryPrefix.Length),
                "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var deadline))
            return default;
        reason = message[(end + 1)..];
        return deadline;
    }

    private static bool TryParseKillGeneration(string failureReason, out string runnerId, out DateTime generation)
    {
        runnerId = "";
        generation = default;
        const string prefix = PendingKillGenerationPrefix;
        if (!failureReason.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var rest = failureReason[prefix.Length..];
        var split = rest.LastIndexOf(':');
        if (split <= 0 || !long.TryParse(rest[(split + 1)..], out var ticks)
            || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            return false;
        runnerId = rest[..split];
        generation = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }

    /// <summary>
    /// CARD-0679 D-7: the kill arm. Resolve throws while the runner is unavailable, which leaves the
    /// intent pending (the caller's per-intent catch). A killed, already-exited or unknown session
    /// finishes the intent with an audit naming the outcome; a generation mismatch fails it.
    /// </summary>
    internal static async Task<RunnerKillGenerationResult?> KillGenerationAsync(
        ISessionRunnerDirectory directory, IRunnerSlotStore store, IUnitOfWork work, Guid intentId, string runnerId,
        Guid sessionId, DateTime generation, TimeProvider clock, CancellationToken ct)
    {
        var runner = directory.Resolve(runnerId);
        await using var transaction = await work.BeginAsync(ct, joinExisting: false);
        // The scan may have read this intent before an operator closed it. Lock and reread
        // before dispatch, and hold the lock through the bounded runner call and terminal write.
        var current = await store.LockIntentAsync(intentId, ct);
        if (current is null || current.Kind != AgentIncidentKind.RunnerSlotReleaseIntent
            || current.SessionId != sessionId || current.FailureReason != KillMarker(runnerId, generation)
            || ReadKillDeadline(current.Message, out var reason) > clock.GetUtcNow().UtcDateTime)
            return null;

        RunnerKillGenerationResult? result = null;
        try
        {
            result = await runner.KillGenerationAsync(sessionId, generation, ct);
            // Phone-home verifies even legacy acknowledgements before updating inventory.
            if (result.Outcome == KillGenerationOutcomes.Killed && runner is not IPhoneHomeRunnerClient
                && (await runner.ListAsync(ct)).Any(s => s.SessionId == sessionId && s.Status != "Exited"))
                result = null;
        }
        catch (Exception)
        {
            // Cancellation can cut either the command or the legacy verification List.
            // Finish recording the retry deadline before propagating cancellation.
            result = null;
        }

        if (result?.SessionId == sessionId && result.Outcome == KillGenerationOutcomes.Mismatch)
        {
            await store.MarkPendingAsync(intentId,
                FailedPrefix + $"runner holds session {sessionId:D} under another generation; nothing killed", ct);
            await transaction.CommitAsync(ct);
            return null;
        }

        if (result?.SessionId != sessionId || result is not
            ({ Outcome: KillGenerationOutcomes.Killed, Killed: true } or
             { Outcome: KillGenerationOutcomes.Missing or KillGenerationOutcomes.AlreadyExited }))
        {
            await store.SetRetryMessageAsync(intentId, KillRetryMessage(clock.GetUtcNow().UtcDateTime, reason), CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return null;
        }

        await store.MarkPendingAsync(intentId, ReconciledMarker, ct);
        var message = $"Runner '{runnerId}' session {sessionId:D} generation {generation:O} deferred kill: "
            + $"{result.Outcome} ({reason})";
        if (message.Length > AgentIncident.MessageMaxLength)
            message = message[..AgentIncident.MessageMaxLength];
        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(),
            SessionId = sessionId,
            Kind = AgentIncidentKind.RunnerSlotForceReleased,
            Severity = AlertSeverity.Warning,
            Message = message,
            CreatedAt = DateTime.UtcNow,
        });
        await work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    private const string PendingPrefix = RunnerSlotIntentMarkers.Pending;

    /// <summary>The <c>FailureReason</c> prefix of an intent the reconcile still owes.</summary>
    internal const string PendingIntentPrefix = PendingPrefix;
    internal const string PendingKillGenerationPrefix = RunnerSlotIntentMarkers.KillGeneration;
    private const string OrphanMarker = RunnerSlotIntentMarkers.Orphan;
    private const string FailedPrefix = RunnerSlotIntentMarkers.Failed;
    private const string ClosedPrefix = RunnerSlotIntentMarkers.Closed;
    private const string ReconciledMarker = RunnerSlotIntentMarkers.Reconciled;

    private static (string RunnerId, bool FromOrphanSweep) ParsePending(string failureReason)
    {
        var rest = failureReason[PendingPrefix.Length..];
        return rest.StartsWith(OrphanMarker, StringComparison.Ordinal)
            ? (rest[OrphanMarker.Length..], true)
            : (rest, false);
    }

    // Keep the existing per-seat obligation key. Like the deferred kill deadline,
    // the first line travels with the intent through a lost reply and server restart.
    private const string GhostAuditPrefix = RunnerSlotIntentMarkers.GhostAuditPrefix;
    private static string GhostStorePrefix(Guid storeId) => $"{GhostAuditPrefix}{storeId:N} ";
    private static string GhostAuditHeader(Guid storeId, DateTime generation) =>
        FormattableString.Invariant($"{GhostStorePrefix(storeId)}{generation:O}]\n");

    private static async Task<bool> ReleaseOneAsync(
        ISessionRunnerDirectory directory, IRunnerSlotStore store, IUnitOfWork work, string runnerId, Guid sessionId,
        string reason, GhostSeatBinding? seat, ICollection<Guid>? intents, CancellationToken ct)
    {
        // If the automatic sweep cannot resolve the runner, no command could have been sent.
        // Leave any earlier lost-response obligation alone and let the next sweep retry.
        var runner = seat is null ? null : directory.Resolve(runnerId) as IPhoneHomeRunnerClient
            ?? throw new ConflictException("A ghost seat needs a generation-bound runner.");
        var header = seat is null ? null : GhostAuditHeader(seat.RunnerStoreId, seat.AcceptedStartedAt);
        var message = header + reason;
        var intent = NewIntent(sessionId, message, PendingPrefix + runnerId);
        Guid intentId;
        if (seat is not null)
        {
            intentId = await RecordPendingOnceAsync(store, work, intent, ct, ghostHeader: header);
        }
        else
        {
            store.AddIncident(intent);
            await work.SaveAsync(ct);
            intentId = intent.Id;
        }
        intents?.Add(intentId);
        try
        {
            if (seat is not null)
                await runner!.ReleaseGhostSlotAsync(new(seat, reason), ct);
            else
                await directory.Resolve(runnerId).ReleaseSlotAsync(sessionId, reason, ct);
        }
        catch (Exception ex) when (ex is ConflictException or RunnerProblemException)
        {
            // A refusal settles this attempt. A reused intent can still owe an audit for
            // an earlier command whose answer was lost.
            var detail = FailedPrefix + ex.Message;
            if (detail.Length > AgentIncident.FailureReasonMaxLength)
                detail = detail[..AgentIncident.FailureReasonMaxLength];
            if (intentId == intent.Id)
                await store.MarkPendingAsync(intentId, detail, CancellationToken.None);
            throw;
        }

        return await FinishAsync(store, work, runnerId, sessionId, intentId, message, directRecoveryRunner: null, ct);
    }

    /// <summary>
    /// Claim only the bound ghost intent or the ordinary unbound group. The claim is a conditional
    /// update inside the audit's transaction, so a concurrent reconcile cannot audit twice and a
    /// failed audit save leaves the intents pending.
    /// </summary>
    private static async Task<bool> FinishAsync(
        IRunnerSlotStore store, IUnitOfWork work, string runnerId, Guid sessionId, Guid intentId, string reason,
        ISessionRunnerClient? directRecoveryRunner, CancellationToken ct)
    {
        await using var transaction = await work.BeginAsync(ct, joinExisting: false);
        var recipient = await store.FindSessionAsync(sessionId, ct);
        var direct = PendingPrefix + runnerId;
        int claimed;
        if (reason.StartsWith(GhostAuditPrefix, StringComparison.Ordinal))
        {
            var pending = await store.LockIntentAsync(intentId, ct);
            if (pending?.SessionId != sessionId || pending.FailureReason != direct)
                return false;
            // Only the connection that supplied the inventory can attest to its store.
            // A replacement under the same runner id leaves the original obligation pending.
            if (directRecoveryRunner is not null
                && (directRecoveryRunner is not IPhoneHomeRunnerClient { RegistrationStoreId: Guid inventoryStore }
                    || inventoryStore == Guid.Empty
                    || !pending.Message.StartsWith(GhostStorePrefix(inventoryStore), StringComparison.Ordinal)))
                return false;
            if (recipient is null || recipient.RunnerId != runnerId || recipient.RunnerStoreId is not Guid storeId
                || !pending.Message.StartsWith(GhostAuditHeader(storeId, recipient.StartedAt), StringComparison.Ordinal))
            {
                await store.MarkPendingAsync(intentId, FailedPrefix + "ghost seat generation changed before audit", ct);
                await transaction.CommitAsync(ct);
                return false;
            }
            reason = pending.Message[(pending.Message.IndexOf('\n') + 1)..];
            claimed = await store.MarkPendingAsync(intentId, ReconciledMarker, ct);
        }
        else
        {
            // A legacy direct intent has no generation. Absence from one runner's inventory
            // cannot authorize stopping a live agent's current recipient. Keep it for review.
            if (directRecoveryRunner is not null && recipient?.Status is (SessionStatus.Created or SessionStatus.Starting
                    or SessionStatus.Running or SessionStatus.Stopping)
                && await store.FindPointerAgentIdAsync(sessionId.ToString("D"), ct) is not null)
                return false;
            claimed = await store.ClaimPendingAsync(sessionId, direct, PendingPrefix + OrphanMarker + runnerId, ct);
        }
        if (claimed == 0)
            return false;
        await AuditAsync(store, runnerId, sessionId, recipient, reason, ct);
        await work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static async Task<Guid> RecordPendingOnceAsync(IRunnerSlotStore store, IUnitOfWork work, AgentIncident intent,
        CancellationToken ct, string? custodyIdentity = null, string? ghostHeader = null)
    {
        // Serialize producers of this obligation across sweeps and server instances. Keep the
        // original creation time for attention, and release the lock before any runner call.
        // A caller's open transaction is joined (its commit is the caller's), as before.
        await using var transaction = await work.BeginAsync(ct);
        var lockKey = $"runner-slot-release:{intent.SessionId:D}:{custodyIdentity ?? intent.FailureReason}";
        await store.LockObligationAsync(lockKey, ct);
        Guid? existing;
        if (ghostHeader is not null)
        {
            // There can be at most one reusable obligation. A second row already proves
            // ambiguity, even if the first one happens to match.
            var pending = await store.ListPendingPageAsync(null, intent.SessionId, null, 2, ct);
            if (pending.Count > 1 || pending is [var prior] && (prior.FailureReason != intent.FailureReason
                    || !prior.Message.StartsWith(ghostHeader, StringComparison.Ordinal)))
                throw new ConflictException("Another slot release obligation holds this recipient.");
            existing = pending.SingleOrDefault()?.IntentId;
        }
        else
            existing = await store.FindObligationAsync(intent.SessionId, intent.FailureReason, custodyIdentity, ct);
        if (existing is null)
            store.AddIncident(intent);
        await work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return existing ?? intent.Id;
    }

    private static AgentIncident NewIntent(Guid sessionId, string reason, string pendingReason) => new()
    {
        Id = Guid.NewGuid(),
        SessionId = sessionId,
        Kind = AgentIncidentKind.RunnerSlotReleaseIntent,
        Severity = AlertSeverity.Warning,
        Message = reason,
        FailureReason = pendingReason,
        CreatedAt = DateTime.UtcNow,
    };

    internal static string RequireReason(string? reason)
    {
        var text = reason?.Trim();
        if (string.IsNullOrEmpty(text))
            throw new ValidationException("reason", "A reason is required.");
        return text;
    }

    private static async Task AuditAsync(
        IRunnerSlotStore store, string runnerId, Guid sessionId, AgentSession? session, string reason, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (session is not null
            && session.Status is SessionStatus.Created or SessionStatus.Starting
                or SessionStatus.Running or SessionStatus.Stopping)
        {
            SessionTermination.Record(session, SessionTerminationSource.OperatorRequest);
            session.Status = SessionStatus.Stopped;
            session.EndedAt = now;
            session.LastSeenAt = now;
            session.FailureReason = reason;
        }

        var key = sessionId.ToString("D");
        var agentId = await store.FindPointerAgentIdAsync(key, ct);
        var message = $"Runner '{runnerId}' slot {sessionId:D} force-released: {reason}";
        if (message.Length > AgentIncident.MessageMaxLength)
            message = message[..AgentIncident.MessageMaxLength];
        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(),
            AgentId = agentId,
            SessionId = sessionId,
            Kind = AgentIncidentKind.RunnerSlotForceReleased,
            Severity = AlertSeverity.Warning,
            Message = message,
            CreatedAt = now,
        });
    }

    private static async Task<Dictionary<Guid, DesktopRow>> LoadDesktopAsync(
        IRunnerSlotStore store, Guid[] ids, CancellationToken ct)
    {
        var joined = await store.LoadDesktopAsync(ids, ct);
        var rows = new Dictionary<Guid, DesktopRow>(ids.Length);
        foreach (var id in ids)
        {
            joined.TryGetValue(id, out var row);
            rows[id] = new DesktopRow(row.Live, row.Status, row.OpenTaskId, row.PooledWarm, row.Park);
        }

        return rows;
    }

    private static RunnerSlotParkDto? ToPark(SeatParkRow? park) =>
        park is null
            ? null
            : new RunnerSlotParkDto(
                park.ParkId,
                park.State.ToString(),
                park.ReasonCode,
                park.ReleaseId,
                park.SyncState.ToString());

    private readonly record struct DesktopRow(
        bool Live, string? Status, Guid? OpenTaskId, bool PooledWarm, SeatParkRow? Park);
}
