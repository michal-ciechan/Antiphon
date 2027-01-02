using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>Durable rules receipt, delivery barrier and provider acknowledgement. Never kills a working session.</summary>
public sealed class GrokRulesRefreshService(
    IServiceScopeFactory scopes, TimeProvider clock, IOptions<GrokRulesSettings> settings)
{
    private static readonly TimeSpan ReportWaitAfter = TimeSpan.FromMinutes(10);

    public async Task RecoverActiveAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGrokRulesStore>();
        var ids = await store.ReadRecoverableSessionIdsAsync(ct);
        foreach (var id in ids)
        {
            try { await RecoverSessionAsync(id, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                scope.ServiceProvider.GetService<ILogger<GrokRulesRefreshService>>()?
                    .LogWarning("Rules recovery for {SessionId} failed ({ErrorType}); remaining sessions will still be reconciled", id, ex.GetType().Name);
            }
        }
    }

    internal async Task RecoverSessionAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<ILaunchOwnership>()?.Owns(id) == true) return;
        var store = scope.ServiceProvider.GetRequiredService<IGrokRulesStore>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var session = await store.GetSessionAsync(id, ct);
        // Starting has not passed provider readiness; the launch recovery owner handles it.
        if (session.Status == SessionStatus.Starting) return;
        try
        {
            if (session.GrokRulesState == GrokRulesState.Failed) return;
            var receipt = Receipt(session);
            if (receipt?.Generation != session.GrokRulesGeneration)
            {
                var runner = scope.ServiceProvider.GetRequiredService<ISessionRunnerClient>();
                var recovered = (await runner.GetAsync(id, ct)).GrokRulesReceipt;
                ValidateExpectedReceipt(session, recovered);
                session.GrokRulesReceiptJson = JsonSerializer.Serialize(recovered);
                await unitOfWork.SaveAsync(ct);
            }
            await scope.ServiceProvider.GetRequiredService<AgentSessionRuntime>().CatchUpTranscriptAsync(id, ct);
            await store.ReloadSessionAsync(session, ct);
            if (!await IsSettledAsync(store, session, ct))
            {
                await ReconcileAsync(id, ct);
                await store.ReloadSessionAsync(session, ct);
            }
            var queue = scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>();
            if (session.GrokRulesState == GrokRulesState.Ready)
                await QueueLaunchBriefAsync(store, unitOfWork, session, queue, ct);
            await queue.FlushIfIdleAsync(id, ct);
        }
        catch (Exception ex) when (ex is ConflictException or GrokRulesHttpException)
        {
            await store.ReloadSessionAsync(session, ct);
            session.GrokRulesState = GrokRulesState.Failed;
            session.GrokRulesFailure = session.GrokRulesReadyAt is null
                ? "grok_rules_initialization_failed: revision_mismatch" : "grok_rules_refresh_failed: revision_mismatch";
            await unitOfWork.SaveAsync(ct);
        }
        finally
        {
            await store.ReloadSessionAsync(session, ct);
            if (session.GrokRulesState == GrokRulesState.Failed && session.GrokRulesReadyAt is null)
                await scope.ServiceProvider.GetRequiredService<AgentSessionService>().FailRecoveredRulesStartupAsync(id, ct);
        }
    }
    public static string Header(Guid id) => $"[antiphon-grok-rules:{id:N}]";
    public static GrokRulesReceipt? Receipt(AgentSession session) => ParseReceipt(session.GrokRulesReceiptJson);

    public static GrokRulesReceipt? ParseReceipt(string? json)
    {
        try { return json is null ? null : JsonSerializer.Deserialize<GrokRulesReceipt>(json); }
        catch (JsonException) { return null; }
    }

    public static bool IsClosed(AgentSession session) => session.GrokRulesState is GrokRulesState.Pending or GrokRulesState.Failed;

    public static async Task<bool> IsRefreshPromptAsync(IGrokRulesStore store, Guid sessionId, string? prompt, CancellationToken ct)
    {
        if (prompt is null || !prompt.StartsWith("[antiphon-grok-rules:", StringComparison.Ordinal)) return false;
        var close = prompt.IndexOf(']');
        if (close < 21 || !Guid.TryParseExact(prompt[21..close], "N", out var id)) return false;
        return await store.IsRefreshMessageAsync(sessionId, id, ct);
    }

    public static void PreflightResume(AgentSession session, GrokRulesPayload? desired)
    {
        if (session.AgentKind != AgentKind.Grok) return;
        var receipt = Receipt(session);
        if (desired is not null && receipt?.TransportVersion != 1)
            throw new ConflictException($"Grok retains old inline rules on resume. History for session {session.Id:D} is retained. "
                + "Checkpoint or hand off as desired, then use POST /api/agents/{id}/start with {\"fresh\":true}.",
                "grok_rules_legacy_resume_requires_fresh_start");
        if (desired is null && receipt is not null)
            throw new ConflictException("Grok retains the rules bootstrap on resume. History and rules remain retained; "
                + "use POST /api/agents/{id}/start with {\"fresh\":true} to remove all rules.",
                "grok_rules_removal_requires_fresh_start");
    }

    public async Task PrepareLaunchAsync(IGrokRulesStore store, IUnitOfWork unitOfWork, AgentSession session, AgentLaunchSpec spec, CancellationToken ct)
    {
        GrokRulesLaunchValidation.Validate(spec, settings.Value);
        if (spec.GrokRulesPayload is not { } payload) return;
        using var scope = scopes.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<ISessionRunnerClient>();
        if ((await runner.ReadLaunchCapabilitiesAsync(ct))?.Features?.Contains(GrokRulesTransport.Capability, StringComparer.Ordinal) != true)
            throw new ConflictException("Selected runner does not advertise grokRulesFileV1.", "grok_rules_transport_unsupported");
        var bytes = GrokRulesTransport.Encode(payload, true, settings.Value.MaxFileBytes);
        session.GrokRulesGeneration = payload.Generation;
        session.GrokRulesExpectedSha256 = GrokRulesTransport.Hash(bytes);
        session.GrokRulesExpectedByteCount = bytes.Length;
        session.GrokRulesState = GrokRulesState.Pending;
        session.GrokRulesFailure = null;
        session.GrokRulesReadyAt = null;
        session.GrokRulesLaunchTranscriptFloor = await store.ReadTranscriptFloorAsync(session.Id, ct);
        await unitOfWork.SaveAsync(ct);
    }

    public async Task CaptureReceiptAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGrokRulesStore>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var session = await store.GetSessionAsync(sessionId, ct);
        if (session.GrokRulesGeneration is null) return;
        var runner = scope.ServiceProvider.GetRequiredService<ISessionRunnerClient>();
        var receipt = (await runner.GetAsync(sessionId, ct)).GrokRulesReceipt;
        ValidateExpectedReceipt(session, receipt);
        session.GrokRulesReceiptJson = JsonSerializer.Serialize(receipt);
        await unitOfWork.SaveAsync(ct);
        await ReconcileAsync(sessionId, ct);
    }

    public async Task InitializeAsync(Guid sessionId, CancellationToken ct)
    {
        await CaptureReceiptAsync(sessionId, ct);
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGrokRulesStore>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var writer = scope.ServiceProvider.GetRequiredService<ISetBasedWriter>();
        var session = await store.GetSessionAsync(sessionId, ct);
        if (session.GrokRulesGeneration is null) return;
        var launchKey = $"launch:{session.GrokRulesGeneration:N}";
        var deadline = clock.GetUtcNow().UtcDateTime.AddSeconds(settings.Value.InitializationTimeoutSeconds);
        await writer.UpdateAsync<SessionQueuedMessage>(
            m => m.AgentSessionId == sessionId && m.RulesRefreshKey == launchKey && m.RulesDeadlineAt == null,
            [ColumnValue<SessionQueuedMessage>.Of(m => m.RulesDeadlineAt, deadline)], ct);
        var queue = scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>();
        var runtime = scope.ServiceProvider.GetRequiredService<AgentSessionRuntime>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Pull before judging absence; catch-up deliberately has no queue side effects.
            await runtime.CatchUpTranscriptAsync(sessionId, ct);
            await ReconcileAsync(sessionId, ct);
            await store.ReloadSessionAsync(session, ct);
            if (session.GrokRulesState == GrokRulesState.Ready)
            {
                await QueueLaunchBriefAsync(store, unitOfWork, session, queue, ct);
                return;
            }
            if (session.GrokRulesState == GrokRulesState.Failed)
                throw new ConflictException(session.GrokRulesFailure ?? "Rules initialization failed.", "grok_rules_initialization_failed");
            await queue.FlushSessionAsync(sessionId, ct);
            if (await store.HasUncertainDeliveryAsync(sessionId, launchKey, ct))
                throw new InputDeliveryUncertainException(sessionId);
            await Task.Delay(TimeSpan.FromMilliseconds(250), clock, ct);
        }
    }

    private static async Task<AgentTask?> FindTaskMissingBriefAsync(IGrokRulesStore store, AgentSession session, CancellationToken ct)
    {
        var task = await store.FindActiveTaskAsync(session.Id, ct);
        if (task is null) return null;
        // Warm dispatch and rules recovery stamp different task columns. Use dispatch's attempt window
        // and marker for both, keeping the whole task history when a legacy dispatch has no timestamp.
        var request = new DispatchBriefEnsureRequest(task.Id, task.Attempt, session.Id,
            task.DispatchedAt ?? task.CreatedAt, session.StartedAt);
        var candidates = await store.ReadBriefCandidatesAsync(session.Id, task.Id, ct);
        return candidates.Any(m => DispatchBriefEvidence.IsCurrentBrief(SessionMessageQueueService.ToBriefEvidence(m), request))
            ? null : task;
    }

    internal async Task QueueLaunchBriefAsync(IGrokRulesStore store, IUnitOfWork unitOfWork, AgentSession session, SessionMessageQueueService queue, CancellationToken ct)
    {
        var candidate = await FindTaskMissingBriefAsync(store, session, ct);
        if (candidate is null) return;
        // The brief lock comes before the queue gate, as in the dispatcher's released-answer sweep: Postgres cannot see
        // the gate, so the other order would hang both until a command times out. Warm dispatch and retry take the gate
        // before the task row. Only the attempt read under the task lock can authorize the insert.
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await store.LockLaunchBriefAsync($"grok-rules-brief:{session.Id:N}", ct);
        var gate = queue.GetLock(session.Id);
        await gate.WaitAsync(ct);
        try
        {
            var messages = store.Queue;
            await messages.LockAgentTaskAsync(candidate.Id, ct);
            var task = await FindTaskMissingBriefAsync(store, session, ct);
            if (task is null || task.Id != candidate.Id) return;
            var brief = await FitLaunchBriefAsync(session, task, queue, ct);
            await queue.EnqueueLaunchBriefLockedAsync(messages, transaction, session.Id, task.Id, brief, ct);
        }
        finally { gate.Release(); }
    }

    private async Task<string> FitLaunchBriefAsync(
        AgentSession session, AgentTask task, SessionMessageQueueService queue, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<DelegationSettings>>().Value;
        var profile = scope.ServiceProvider.GetService<PtyDeliveryProfile>();
        var reported = await RunnerBoundDelivery.ReportedBackendAsync(
            scope.ServiceProvider.GetService<ISessionRunnerDirectory>(), session.RunnerId, ct);
        return AgentTaskDispatcher.FitBriefForTyping(
            task, options, AgentTaskDispatcher.CeilingsForBrief(profile?.Ceilings, session.RunnerCwd, options, reported),
            null, session.AgentKind,
            runnerCwd: session.RunnerCwd,
            stageRemoteSpill: string.IsNullOrWhiteSpace(session.RunnerCwd)
                ? null
                : spill => queue.StageRemoteSpill(session.Id, session.RunnerCwd, spill));
    }

    internal static bool CanReuse(AgentSession session, string desiredContent)
    {
        if (session.GrokRulesState != GrokRulesState.Ready) return false;
        var receipt = Receipt(session);
        try { ValidateExpectedReceipt(session, receipt); }
        catch (Exception ex) when (ex is ConflictException or GrokRulesHttpException) { return false; }
        return receipt!.Sha256 == GrokRulesTransport.Hash(System.Text.Encoding.UTF8.GetBytes(desiredContent));
    }

    private static void ValidateExpectedReceipt(AgentSession session, GrokRulesReceipt? receipt)
    {
        if (receipt is null || receipt.TransportVersion != 1 || receipt.Generation != session.GrokRulesGeneration
            || receipt.Sha256 != session.GrokRulesExpectedSha256 || receipt.ByteCount != session.GrokRulesExpectedByteCount)
            throw new ConflictException("Missing or mismatched runner rules receipt; work remains held.", "grok_rules_receipt_invalid");
        try
        {
            GrokRulesTransport.ValidateReceiptPath(receipt.Path, session.Id);
            if (GrokRulesArgvPolicy.ValidatePayload(GrokRulesTransport.Bootstrap(receipt.Path), true, true) is not null)
                throw new GrokRulesTransportException("grok_rules_receipt_invalid", "bootstrap");
        }
        catch (GrokRulesTransportException ex) { throw new GrokRulesHttpException(ex); }
    }

    /// <summary>
    /// For the recovery loop only, which comes to every running session every few seconds and nearly always after all its
    /// reads are done. Asked without the session's lock, so it cannot see a compaction that is being stored: a delivery
    /// must use <see cref="ReconcileAsync"/>, which waits for that row, before it types anything.
    /// </summary>
    private static async Task<bool> IsSettledAsync(IGrokRulesStore store, AgentSession session, CancellationToken ct)
    {
        if (session is not { GrokRulesState: GrokRulesState.Ready, GrokRulesReadyAt: not null } || Receipt(session) is not { } receipt)
            return false;
        ValidateExpectedReceipt(session, receipt);
        return await store.IsSettledAsync(
            session.Id, $"launch:{receipt.Generation:N}", session.GrokRulesLaunchTranscriptFloor ?? 0, ct);
    }

    public async Task ReconcileAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGrokRulesStore>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var rowLocks = scope.ServiceProvider.GetRequiredService<IRowLocks>();
        var session = await store.FindSessionAsync(sessionId, ct);
        if (session?.AgentKind != AgentKind.Grok || session.GrokRulesGeneration is null) return;
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        // Serialize live/sync/startup writers across server processes, not just this singleton.
        await rowLocks.LockAsync<AgentSession>(sessionId, ct);
        await store.ReloadSessionAsync(session, ct);
        var receipt = Receipt(session);
        if (receipt is null || session.GrokRulesState == GrokRulesState.Failed) return;
        ValidateExpectedReceipt(session, receipt);
        var rows = await store.ReadRefreshRowsAsync(sessionId, ct);
        var transcript = await store.ReadTranscriptAsync(sessionId, session.GrokRulesLaunchTranscriptFloor ?? 0, ct);
        var next = await store.ReadQueueSequenceAsync(sessionId, ct);
        var launchKey = $"launch:{receipt.Generation:N}";
        if (!rows.Any(m => m.RulesRefreshKey == launchKey))
            AddRow(launchKey, null, null, 0);

        foreach (var boundary in transcript.Where(e => e.Kind == TranscriptKinds.CompactBoundary))
        {
            var key = $"compact:{boundary.Id:N}";
            if (rows.Any(m => m.RulesRefreshKey == key)) continue;
            var owningPrompt = transcript.LastOrDefault(e => e.Kind == TranscriptKinds.UserPrompt && e.Sequence < boundary.Sequence);
            var causedBy = owningPrompt?.Text is { } text
                ? rows.LastOrDefault(m => text.StartsWith(Header(m.Id), StringComparison.Ordinal)) : null;
            var followOn = causedBy is null ? 0 : causedBy.RulesFollowOnCount + 1;
            var row = AddRow(key, boundary.Sequence, causedBy?.RulesChainId ?? causedBy?.Id, followOn);
            if (followOn > 1) Fail(session, row, "refresh_loop");
        }

        foreach (var row in rows.Where(m => m.RulesAcknowledgedAt is null && m.RulesFailure is null && m.RulesCoveredByMessageId is null))
            Judge(row, transcript, session);

        // Only a pending read of this launch can cover another trigger before delivery.
        var current = rows.Where(m => ParseReceipt(m.RulesReceiptJson)?.Generation == receipt.Generation).ToList();
        var pending = current.Where(m => m.Status == QueuedMessageStatus.Pending
            && m.RulesAcknowledgedAt is null && m.RulesFailure is null
            && m.DeliveryAttempts == 0 && m.RulesCoveredByMessageId is null).ToList();
        if (pending.Count > 1)
            foreach (var sibling in pending.Skip(1)) sibling.RulesCoveredByMessageId = pending[0].Id;
        foreach (var covered in rows.Where(m => m.RulesCoveredByMessageId != null))
        {
            var leader = rows.Single(m => m.Id == covered.RulesCoveredByMessageId);
            if (leader.RulesAcknowledgedAt is null) continue;
            covered.RulesAcknowledgedAt = leader.RulesAcknowledgedAt;
            covered.Status = QueuedMessageStatus.Canceled;
            covered.CanceledAt = clock.GetUtcNow().UtcDateTime;
        }
        if (session.GrokRulesState != GrokRulesState.Failed)
        {
            session.GrokRulesState = current.All(m => m.RulesAcknowledgedAt is not null) ? GrokRulesState.Ready : GrokRulesState.Pending;
            if (session.GrokRulesState == GrokRulesState.Ready) session.GrokRulesReadyAt ??= clock.GetUtcNow().UtcDateTime;
            // Nobody can reach the session while a turn holds the read back. The incident takes the id of the read, so it
            // is written once. Without a running turn the read is typed at once.
            if (session.GrokRulesState == GrokRulesState.Pending && session.Status == SessionStatus.Running
                && pending.FirstOrDefault() is { RulesBoundarySequence: not null, Status: QueuedMessageStatus.Pending } waiting
                && clock.GetUtcNow().UtcDateTime - waiting.CreatedAt >= ReportWaitAfter
                && !await store.HasIncidentAsync(waiting.Id, ct)
                && await store.ReadWaitAsync(sessionId, ct) is { Working: true } wait)
                await ReportAsync(waiting.Id, GrokRulesWait.IncidentReason,
                    "Grok compacted its context and has to read its rules again. That read has waited more than "
                    + $"{ReportWaitAfter.TotalMinutes:0} minutes, and queued messages wait behind it.{WayOut(wait)}");
        }
        else
        {
            await ReportAsync(Guid.NewGuid(), session.GrokRulesFailure,
                $"{session.GrokRulesFailure}. Queued work is held; inspect the rules read and explicitly retry or cancel.");
        }
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);

        async Task ReportAsync(Guid id, string? reason, string message) => store.AddIncident(new AgentIncident
        {
            Id = id, AgentId = await store.FindAgentIdAsync(sessionId.ToString("D"), ct), SessionId = sessionId,
            Kind = AgentIncidentKind.DeliveryVerificationFailed, Severity = AlertSeverity.Error,
            Message = message, FailureReason = reason, CreatedAt = clock.GetUtcNow().UtcDateTime,
        });

        SessionQueuedMessage AddRow(string key, long? boundary, Guid? chain, int followOn)
        {
            var id = Guid.NewGuid();
            var row = new SessionQueuedMessage
            {
                Id = id, AgentSessionId = sessionId, Sequence = ++next, Origin = QueuedMessageOrigin.System,
                CreatedAt = clock.GetUtcNow().UtcDateTime, RulesRefreshKey = key,
                RulesReceiptJson = session.GrokRulesReceiptJson, RulesChainId = chain ?? id,
                RulesFollowOnCount = followOn, RulesBoundarySequence = boundary,
                RulesDeadlineAt = boundary is null && session.Status == SessionStatus.Running
                    ? clock.GetUtcNow().UtcDateTime.AddSeconds(settings.Value.InitializationTimeoutSeconds) : null,
                Body = Prompt(id, receipt),
            };
            rows.Add(row);
            store.AddRefreshRow(row);
            session.GrokRulesState = GrokRulesState.Pending;
            return row;
        }
    }

    /// <summary>Why a session with a pending rules read refuses a message, and what helps.</summary>
    internal static async Task<string> PendingRefusalAsync(IGrokRulesStore store, AgentSession session, DateTime now, CancellationToken ct)
    {
        var reads = OpenReads(session, await store.ReadRefreshRowsAsync(session.Id, ct));
        // A canceled read is not asked again in this launch.
        if (reads.Any(m => m.Status == QueuedMessageStatus.Canceled))
            return "Nothing was typed: the rules read of this Grok session was canceled, so queued messages do not go out "
                + "either. Only a new launch of the session helps.";
        const string text = "Nothing was typed: Grok has to read its rules first. A message that is sent to the queue, or "
            + "that is already in it, goes out after that read.";
        if (reads.FirstOrDefault(m => IsRunning(m, now)) is { } read)
            return text + " The read runs now" + (read.RulesDeadlineAt is { } deadline
                ? $" and takes at most {Math.Ceiling((deadline - now).TotalMinutes):0} more minutes." : ".");
        return text + WayOut(await store.ReadWaitAsync(session.Id, ct));
    }

    /// <summary>The turn that runs is the rules read. An interrupt would cancel the read and close the session.</summary>
    internal static async Task<bool> IsReadRunningAsync(IGrokRulesStore store, AgentSession session, DateTime now, CancellationToken ct) =>
        session.GrokRulesState == GrokRulesState.Pending
        && OpenReads(session, await store.ReadRefreshRowsAsync(session.Id, ct)).Any(m => IsRunning(m, now));

    private static bool IsRunning(SessionQueuedMessage read, DateTime now) =>
        read.DeliveryAttempts > 0 && !(read.RulesDeadlineAt <= now);

    private static List<SessionQueuedMessage> OpenReads(AgentSession session, List<SessionQueuedMessage> rows) =>
        rows.Where(m => m.RulesAcknowledgedAt is null && m.RulesFailure is null && m.RulesCoveredByMessageId is null
            && ParseReceipt(m.RulesReceiptJson)?.Generation == session.GrokRulesGeneration).ToList();

    private static string WayOut(GrokRulesWait wait)
    {
        if (!wait.Working) return "";
        var task = wait.TaskId is { } id ? DelegationReportFormatter.Short(id) : null;
        if (wait.QuestionOpen)
            return " The read waits for the end of the running turn, and that turn waits for an answer to its question."
                + (task is null ? "" : $" Answer it with: scripts/antiphon delegate reply {task} \"<answer>\"");
        var target = task ?? (wait.StandingSessionId is { } session ? $"--session {session:D}" : null);
        return " The read waits for the end of the running turn."
            + (target is null ? "" : $" To end that turn now: scripts/antiphon delegate refine {target} \"<message>\" --interrupt");
    }

    public static string Prompt(Guid id, GrokRulesReceipt receipt) =>
        $"{Header(id)}\nRead the ENTIRE standing rules file \"{receipt.Path}\"; use continuation reads beyond the 1,000-line tool default. "
        + $"Do no task work yet. Version={receipt.TransportVersion} generation={receipt.Generation:N} sha256={receipt.Sha256} byteCount={receipt.ByteCount}. "
        + $"On a complete matching read, reply with this standalone line: ANTIPHON_RULES_ACK id={id:N} generation={receipt.Generation:N} sha256={receipt.Sha256}\n"
        + $"Otherwise reply: ANTIPHON_RULES_FAILED id={id:N} generation={receipt.Generation:N} reason=unreadable (or incomplete or revision_mismatch).";

    private void Judge(SessionQueuedMessage row, List<GrokRulesTurnRow> transcript, AgentSession session)
    {
        // An explicit cancellation is terminal even if this attempt later appears in
        // the transcript. Keep its key in rows so no replacement request is created.
        if (row.Status == QueuedMessageStatus.Canceled) return;
        var receipt = ParseReceipt(row.RulesReceiptJson);
        if (receipt is null || receipt.Generation != session.GrokRulesGeneration) return;
        var now = clock.GetUtcNow().UtcDateTime;
        if (row.DeliveryAttempts > 0)
        {
            var prompt = transcript.FirstOrDefault(e => e.Kind == TranscriptKinds.UserPrompt && e.Text is not null
                && e.Sequence > (row.LastDeliveryBaselineSequence ?? session.GrokRulesLaunchTranscriptFloor ?? 0)
                && e.Text.StartsWith(Header(row.Id), StringComparison.Ordinal)
                && PromptSubmissionMatch.IsCompleteIn(row.Body, e.Text));
            if (prompt is not null)
            {
                row.Status = QueuedMessageStatus.Sent;
                row.DeliveryVerdict = DeliveryVerdict.LateConfirmed;
                row.RulesPromptSequence = prompt.Sequence;
                var next = transcript.FirstOrDefault(e => e.Kind == TranscriptKinds.UserPrompt && e.Sequence > prompt.Sequence)?.Sequence ?? long.MaxValue;
                var turn = transcript.Where(e => e.Sequence > prompt.Sequence && e.Sequence < next).ToList();
                var end = turn.FirstOrDefault(e => e.Kind == TranscriptKinds.TurnEnd);
                if (turn.Any(e => e.IsApiError == true)) { Fail(session, row, "provider_error"); return; }
                var answer = string.Join("\n", turn.Where(e => e.Kind == TranscriptKinds.AssistantText).Select(e => e.Text));
                // The id, generation and sha256 tokens are hex, hex is case-insensitive by definition, and the provider renders them (CARD-0562: 037A46c7 for 037a46c7).
                var failure = $"ANTIPHON_RULES_FAILED id={row.Id:N} generation={receipt.Generation:N} reason=";
                var lines = StandaloneLines(answer).ToList();
                var reason = lines.FirstOrDefault(l => l.StartsWith(failure, StringComparison.OrdinalIgnoreCase))?[failure.Length..];
                if (reason is "unreadable" or "incomplete" or "revision_mismatch") { Fail(session, row, reason); return; }
                var ack = $"ANTIPHON_RULES_ACK id={row.Id:N} generation={receipt.Generation:N} sha256={receipt.Sha256}";
                if (end is not null && TranscriptKinds.IsReportBoundary(end.Kind, end.StopReason) && lines.Contains(ack, StringComparer.OrdinalIgnoreCase))
                {
                    row.RulesAcknowledgedAt = now;
                    row.RulesTurnEndSequence = end.Sequence;
                    return;
                }
                using var graceScope = scopes.CreateScope();
                var grace = graceScope.ServiceProvider.GetService<IOptions<Antiphon.Server.Application.Settings.DelegationSettings>>()
                    ?.Value.FinalMessageGraceSeconds ?? 120;
                if (end is not null && now >= end.CreatedAt.AddSeconds(grace)) { Fail(session, row, "missing_ack"); return; }
            }
            else
            {
                // A written request without a reply is still pending evidence. Neither
                // its reply deadline nor the rules deadline proves a failed startup.
                if ((row.Status is QueuedMessageStatus.Sent or QueuedMessageStatus.Pending) && row.DeliveryVerdict is null)
                    return;
                using var attemptScope = scopes.CreateScope();
                var ceiling = attemptScope.ServiceProvider.GetService<IOptions<Antiphon.Server.Application.Settings.SupervisionSettings>>()
                    ?.Value.DeliveryVerification.MaxDeliveryAttempts ?? 3;
                if (row.Status == QueuedMessageStatus.Pending && row.DeliveryVerdict is not null
                    && row.DeliveryAttempts >= Math.Max(1, ceiling)) { Fail(session, row, "delivery_failed"); return; }
            }
        }
        if (row.RulesDeadlineAt is { } deadline && now >= deadline) Fail(session, row, "timeout");
    }

    internal static IEnumerable<string> StandaloneLines(string text)
    {
        var fenced = false;
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal) || line.TrimStart().StartsWith("~~~", StringComparison.Ordinal))
            { fenced = !fenced; continue; }
            if (!fenced && !line.StartsWith('>') && !line.StartsWith(' ') && !line.StartsWith('\t')) yield return line;
        }
    }

    private static void Fail(AgentSession session, SessionQueuedMessage row, string reason)
    {
        row.RulesFailure = reason;
        session.GrokRulesState = GrokRulesState.Failed;
        var code = row.RulesRefreshKey!.StartsWith("launch:", StringComparison.Ordinal)
            ? "grok_rules_initialization_failed" : "grok_rules_refresh_failed";
        session.GrokRulesFailure = $"{code}: {reason}";
    }
}
