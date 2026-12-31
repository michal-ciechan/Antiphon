using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// One retention pass with per-table windows (CARD-0044). Transcript deletion is per-session
/// all-or-nothing: a partial trim would be re-inserted by <c>PersistTranscriptAsync</c>'s
/// uuid-presence dedup, rebased past max — the stuck-"working" shape CARD-0041 exists to prevent.
/// </summary>
public sealed partial class DataRetentionService
{
    private readonly IDataRetentionStore _store;
    private readonly IUnitOfWork _work;
    private readonly RetentionSettings _settings;
    private readonly IOptions<RetentionSettings> _liveSettings;
    private readonly AuditSettings _auditSettings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DataRetentionService> _logger;
    private readonly AuditService _auditService;
    private readonly SessionStateStore? _states;
    private readonly DeliveryVerificationSettings _verification;
    private readonly DataRetentionTaskCursor _taskCursor;

    public DataRetentionService(
        IDataRetentionStore store,
        IUnitOfWork work,
        IOptions<RetentionSettings> settings,
        IOptions<AuditSettings> auditSettings,
        TimeProvider timeProvider,
        ILogger<DataRetentionService> logger,
        AuditService auditService,
        SessionStateStore? states = null,
        IOptions<DeliveryVerificationSettings>? verification = null,
        DataRetentionTaskCursor? taskCursor = null)
    {
        _taskCursor = taskCursor ?? new DataRetentionTaskCursor();
        _states = states;
        _store = store;
        _work = work;
        _settings = settings.Value;
        _liveSettings = settings;
        _auditSettings = auditSettings.Value;
        _timeProvider = timeProvider;
        _logger = logger;
        _auditService = auditService;
        _verification = verification?.Value ?? new DeliveryVerificationSettings();
    }

    /// <summary>
    /// Runs the implemented table passes: sessions → transcripts → queued messages → tasks → audit.
    /// Slice 2 owns sessions; slice 1 owns transcripts and queued messages; slice 3 owns tasks;
    /// slice 4 archives audit FullContent past <see cref="AuditSettings.RetentionDays"/>.
    /// Tasks run last among the deletes so the session pass still sees surviving task-session
    /// references (the windows self-sequence: a session outlives its tasks, then becomes eligible
    /// next sweep). There is no FK either way between AgentTask and AgentSession, so this is not a
    /// constraint hazard — only an eligibility delay of one sweep.
    /// CARD-1654: each pass is independent. A failing pass is logged by name and exception type
    /// and recorded in <see cref="DataRetentionSweepResult.Passes"/>; the later passes still run.
    /// </summary>
    public async Task<DataRetentionSweepResult> RunOnceAsync(CancellationToken ct)
    {
        var passes = new List<DataRetentionPassOutcome>();
        await RunPassAsync(passes, "CheckCompactionRecoveries", true,
            () => PruneCheckCompactionRecoveriesAsync(ct), ct);
        await RunPassAsync(passes, "ConfirmedPublicationIdentities", true, async () =>
        {
            await RetainConfirmedPublicationIdentitiesAsync(ct);
            return 0;
        }, ct);
        await RunPassAsync(passes, "ChannelInboundPayloads", _settings.ChannelInboundPayloadGraceHours > 0,
            () => PruneChannelInboundPayloadsAsync(ct), ct);
        var sessions = await RunPassAsync(passes, "Sessions", _settings.SessionRetentionDays > 0,
            () => PruneSessionsAsync(ct), ct);
        var transcripts = await RunPassAsync(passes, "Transcripts", _settings.TranscriptRetentionDays > 0,
            () => PruneTranscriptsAsync(ct), ct);
        // GitHub #394: after the whole-transcript pass, so a transcript about to go whole is not cleaned first.
        var duplicateTally = new RowBatchTally();
        await RunPassAsync(passes, "DuplicateQueueRows", _settings.DuplicateQueueRowSessionsPerSweep > 0,
            () => RemoveDuplicateQueueRowsAsync(duplicateTally, ct), ct, duplicateTally);
        var queued = await RunPassAsync(passes, "QueuedMessages", _settings.QueuedMessageRetentionDays > 0,
            () => PruneQueuedMessagesAsync(ct), ct);
        await RunPassAsync(passes, "ResolvedModalEpisodes", _settings.QueuedMessageRetentionDays > 0,
            () => PruneResolvedModalEpisodesAsync(ct), ct);
        // CARD-2896 S2: the mark pass counts (DryRun) or marks (Mark) trees past the window; it never deletes.
        TaskRetentionMarkReport? taskMarks = null;
        await RunPassAsync(passes, "TaskMarks", TaskMarkPassEnabled, async () =>
        {
            taskMarks = await RunTaskMarkPassAsync(ct);
            return taskMarks.NewMarks;
        }, ct);
        var taskTally = new TaskPruneTally();
        await RunPassAsync(passes, "Tasks", LegacyTaskDeleteEnabled,
            () => PruneTaskBatchesAsync(taskTally, _taskCursor, preview: false, ct), ct);
        // CARD-1658: the passes after Tasks run as bounded batches and report their progress.
        var usageTally = new RowBatchTally();
        await RunPassAsync(passes, "SubscriptionUsageSamples", _settings.SubscriptionUsageRetentionDays > 0,
            () => PruneSubscriptionUsageSamplesAsync(usageTally, ct), ct, usageTally);
        var quotaTally = new RowBatchTally();
        await RunPassAsync(passes, "SubscriptionQuotaObservations", _settings.SubscriptionUsageRetentionDays > 0,
            () => PruneSubscriptionQuotaObservationsAsync(quotaTally, ct), ct, quotaTally);
        var residueTally = new RowBatchTally();
        await RunPassAsync(passes, "WorktreeResidueHeldRows",
            _settings.WorktreeResidueHeldRowRetentionDays > 0, () => PruneWorktreeResidueHeldRowsAsync(residueTally, ct), ct,
            residueTally);
        var auditTally = new RowBatchTally();
        await RunPassAsync(passes, "AuditArchive", _auditSettings.RetentionDays > 0,
            () => ArchiveAuditFullContentAsync(auditTally, ct), ct, auditTally);

        // A failed Tasks or row pass still reports the batches it committed before the failure.
        var taskPrune = LegacyTaskDeleteEnabled ? taskTally.Snapshot(_taskCursor.After) : null;
        return new DataRetentionSweepResult(transcripts, queued, sessions, taskTally.Rows, auditTally.Rows, usageTally.Rows,
            residueTally.Rows, passes, taskPrune, duplicateTally.Rows, taskMarks);
    }

    /// <summary>
    /// CARD-1654. Runs one pass and contains its failure. Shutdown cancellation still propagates.
    /// The log names the pass and the exception type chain only: an exception message can carry
    /// row data (a constraint detail, a parameter value), so it is never logged here.
    /// CARD-1658: a batched row pass also records its progress, including a failed pass's
    /// committed batches.
    /// </summary>
    private async Task<int> RunPassAsync(
        List<DataRetentionPassOutcome> passes, string name, bool enabled, Func<Task<int>> pass, CancellationToken ct,
        RowBatchTally? tally = null)
    {
        if (!enabled)
        {
            passes.Add(new DataRetentionPassOutcome(name, DataRetentionPassStatus.Skipped));
            return 0;
        }

        try
        {
            var count = await pass();
            passes.Add(new DataRetentionPassOutcome(name, DataRetentionPassStatus.Completed, null, tally?.Snapshot()));
            return count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A failed SaveChanges must not leave tracked edits for a later pass to resubmit.
            _work.Discard();
            var types = ExceptionTypeChain(ex);
            _logger.LogWarning("Data retention sweep pass {Pass} failed: {ExceptionType}", name, types);
            passes.Add(new DataRetentionPassOutcome(name, DataRetentionPassStatus.Failed, types, tally?.Snapshot()));
            return 0;
        }
    }

    private static string ExceptionTypeChain(Exception ex)
    {
        var names = new List<string>();
        for (Exception? e = ex; e is not null && names.Count < 4; e = e.InnerException)
            names.Add(e.GetType().FullName ?? e.GetType().Name);
        return string.Join(" > ", names);
    }

    /// <summary>
    /// Clear only the serialized journal copy after a complete submitted recipient prompt has
    /// survived its own grace window. Discovery reads identity metadata, never attachment bytes.
    /// The identity row remains the broker replay tombstone.
    /// </summary>
    public async Task<int> PruneChannelInboundPayloadsAsync(CancellationToken ct)
    {
        if (_settings.ChannelInboundPayloadGraceHours <= 0)
            return 0;

        const int pageSize = 64;
        var cutoff = UtcNow().AddHours(-_settings.ChannelInboundPayloadGraceHours);
        var tolerance = TimeSpan.FromSeconds(
            Math.Max(0, _verification.UnobservableBaselineConfirmClockToleranceSeconds));
        long cursor = 0;
        var purged = 0;
        var missingOwner = 0;
        var missingPrompt = 0;
        while (true)
        {
            var page = await _store.ReadInboundPageAsync(cursor, pageSize, ct);
            if (page.Count == 0) break;
            cursor = page[^1].AcceptanceSequence;
            foreach (var candidate in page)
            {
                if (candidate.QueueMessageId is not Guid ownerId) continue;
                var owner = await _store.FindQueueOwnerAsync(ownerId, ct);
                if (owner is null) { missingOwner++; continue; }
                if (owner.Origin != QueuedMessageOrigin.Channel
                    || owner.Status != QueuedMessageStatus.Sent
                    || owner.DeliveryAttempts <= 0)
                    continue;

                // Sequence is the original attempt floor when present. Otherwise require the
                // native timestamp relative to the original write (or legacy SentAt fallback).
                long sequence = owner.LastDeliveryBaselineSequence ?? 0;
                var confirmed = false;
                var hasCompleteReceipt = false;
                while (true)
                {
                    var prompts = await _store.ReadPromptPageAsync(owner.AgentSessionId, sequence, pageSize, ct);
                    if (prompts.Count == 0) break;
                    foreach (var prompt in prompts)
                    {
                        if (ChannelPromptCorrelation.Matches(owner, prompt, tolerance, out _))
                        {
                            hasCompleteReceipt = true;
                            if (prompt.CreatedAt <= cutoff)
                            {
                                confirmed = true;
                                break;
                            }
                        }
                    }
                    if (confirmed) break;
                    sequence = prompts[^1].Sequence;
                }
                if (!confirmed)
                {
                    if (!hasCompleteReceipt)
                        missingPrompt++;
                    continue;
                }
                purged += await _store.ClearInboundEnvelopeAsync(candidate.Id, ownerId, ct);
            }
        }
        if (purged > 0 || missingOwner > 0 || missingPrompt > 0)
            _logger.LogInformation(
                "Channel inbound payload retention cleared {Purged} envelope(s); {MissingOwner} mapped envelope(s) lacked an owner and {MissingPrompt} lacked a complete recipient UserPrompt",
                purged, missingOwner, missingPrompt);
        return purged;
    }

    /// <summary>
    /// Deletes a terminal AgentSession row past
    /// <see cref="RetentionSettings.SessionRetentionDays"/> when nothing still names it: not any
    /// agent's <c>PersistentSessionId</c>, and no surviving AgentTask via
    /// <c>AgentSessionId</c> or <c>ParentSessionId</c>. Those two loose Guids have no FK, so the
    /// exclusion is what keeps the 90d/180d windows self-sequencing — a session outlives its
    /// tasks automatically. <c>ExecuteDeleteAsync</c> on the session row is enough: Postgres
    /// cascades <c>TranscriptEntries</c> and <c>SessionQueuedMessages</c>, and nulls
    /// <c>RunAttempts.AgentSessionId</c> / <c>Cards.OwnerSessionId</c>.
    /// </summary>
    public async Task<int> PruneSessionsAsync(CancellationToken ct)
    {
        if (_settings.SessionRetentionDays <= 0)
            return 0;

        var cutoff = UtcNow().AddDays(-_settings.SessionRetentionDays);
        var protectedIds = await LoadPersistentSessionIdsAsync(ct);

        var removed = 0;
        foreach (var sessionId in await _store.ReadSessionCandidatesAsync(cutoff, protectedIds, ct))
            removed += await MutateTranscriptAsync(sessionId,
                () => _store.DeleteEligibleSessionAsync(sessionId, cutoff, protectedIds, ct), ct);
        if (removed > 0)
        {
            _logger.LogInformation(
                "Pruned {Count} session row(s) past retention",
                removed);
        }

        return removed;
    }

    /// <summary>
    /// Deletes a session's entire transcript row set, never a subset. Eligible only when the
    /// session is <see cref="SessionStatus.Stopped"/> or <see cref="SessionStatus.Failed"/>, is
    /// not any agent's <c>PersistentSessionId</c>, and both its newest row and <c>LastSeenAt</c>
    /// are older than <see cref="RetentionSettings.TranscriptRetentionDays"/>.
    /// </summary>
    public async Task<int> PruneTranscriptsAsync(CancellationToken ct)
    {
        if (_settings.TranscriptRetentionDays <= 0)
            return 0;

        var cutoff = UtcNow().AddDays(-_settings.TranscriptRetentionDays);
        var unresolvedRecovery = CheckCompactionRecoveryStates.Unresolved;

        var protectedIds = await LoadPersistentSessionIdsAsync(ct);
        var eligible = await _store.ReadTranscriptCandidatesAsync(cutoff, protectedIds, ct);

        var removed = 0;
        foreach (var sessionId in eligible)
        {
            // Whole session or nothing — the WHERE is AgentSessionId only, never CreatedAt.
            var deleted = await MutateTranscriptAsync(sessionId,
                () => _store.DeleteEligibleTranscriptAsync(sessionId, cutoff, ct), ct);
            if (deleted > 0)
            {
                _logger.LogInformation(
                    "Pruned {Count} transcript row(s) for session {SessionId} (whole session, past retention)",
                    deleted, sessionId);
                removed += deleted;
            }
        }

        return removed;
    }

    private async Task<int> MutateTranscriptAsync(Guid sessionId, Func<Task<int>> mutation, CancellationToken ct)
    {
        if (_states is null) return await mutation();
        if (_work.InTransaction || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("Transcript retention must own its commit boundary.");
        // Same gate and reseed as cascade deletion. ExecuteDelete is its own commit.
        await using var fence = await _states.BeginMutationAsync([sessionId], ct);
        int removed;
        try { removed = await mutation(); }
        catch
        {
            // Includes an ambiguous ExecuteDelete outcome. A failed reload leaves unavailable state.
            await fence.ReconcileAsync();
            throw;
        }

        if (removed > 0) await fence.PublishCommittedAsync(CancellationToken.None);
        return removed;
    }

    /// <summary>
    /// GitHub #394. Before CARD-2395 (<c>bdf56a110d</c>) every full snapshot replay stored the queue records without a uuid
    /// (<c>QueueEnqueue</c>, <c>QueueDequeue</c>, <c>QueueRemove</c>) again under new sequence numbers. The fix stops new copies;
    /// this pass removes the old ones from ended sessions, so an installation that ran an older version cleans itself up. Not a
    /// migration: a migration runs once, at startup, and a large table would keep the server down until the delete is done.
    /// <para>
    /// A copy is such a row that is identical in every stored content column to an earlier row of its session; the earliest stays.
    /// A session's last row (a later row could reuse its sequence number), every row with a uuid and every row a runtime action
    /// refers to also stay; <c>TranscriptNullUuidIdentities</c> is not touched. A session that is an agent's persistent session is
    /// skipped: resuming it replays its history, and a record without an identity whose sequence became a gap would be stored once
    /// more. The delete is off unless <see cref="RetentionSettings.DuplicateQueueRowDeleteEnabled"/> is set; until then the pass
    /// only counts, logs and stores what it would delete. The first search that finds copies in a session only reports their
    /// number; the delete starts at the next sweep at
    /// least nine tenths of <see cref="RetentionSettings.SweepHours"/> later, in batches of
    /// <see cref="RetentionSettings.DuplicateQueueRowBatchSize"/>, each under the session's state gate with the cached state
    /// reloaded afterwards, so no restart is needed. <see cref="RetentionSettings.RowPruneMaxBatchesPerSweep"/> bounds the
    /// batches of one sweep and <see cref="RetentionSettings.DuplicateQueueRowSessionsPerSweep"/> the sessions it looks at; the
    /// next sweep continues. The report and each session found clean are stored (<see cref="TranscriptQueueDuplicateCheck"/>),
    /// so a restart neither repeats the report nor searches a clean database again; a session that gets rows after it was found
    /// clean is searched again, and so is one whose copy a runtime action still names. A session that fails is logged and the others go on; the pass then reports a failure.
    /// </para>
    /// </summary>
    public Task<int> RemoveDuplicateQueueRowsAsync(CancellationToken ct) => RemoveDuplicateQueueRowsAsync(new RowBatchTally(), ct);

    private async Task<int> RemoveDuplicateQueueRowsAsync(RowBatchTally tally, CancellationToken ct)
    {
        var sessionsPerSweep = _settings.DuplicateQueueRowSessionsPerSweep;
        if (sessionsPerSweep <= 0)
            return 0;

        var batchSize = _settings.DuplicateQueueRowBatchSize > 0 ? _settings.DuplicateQueueRowBatchSize : 5000;
        var maxBatches = _settings.RowPruneMaxBatchesPerSweep > 0 ? _settings.RowPruneMaxBatchesPerSweep : 50;
        var timeout = TimeSpan.FromSeconds(
            _settings.DuplicateQueueRowCommandTimeoutSeconds > 0 ? _settings.DuplicateQueueRowCommandTimeoutSeconds : 300);
        // About one sweep interval between the report and the delete, wherever the sweeps run: after a restart or on a second
        // server. A tenth less, so the next timer tick deletes even when this sweep's earlier passes ran longer than that one's.
        var wait = TimeSpan.FromHours(_settings.SweepHours > 0 ? _settings.SweepHours : 6) * 0.9;
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var deleting = _settings.DuplicateQueueRowDeleteEnabled;
        int searched = 0, cleanedSessions = 0, reported = 0, waiting = 0, failed = 0;
        string? firstFailure = null;
        tally.Complete = true;
        using (_store.UseCommandTimeout(timeout))
        {
            var persistent = await LoadPersistentSessionIdsAsync(ct);
            var candidates = await _store.ReadDuplicateQueueCandidatesAsync(persistent, sessionsPerSweep + 1, ct);
            if (candidates.Count > sessionsPerSweep)
            {
                tally.Complete = false;
                candidates = candidates.Take(sessionsPerSweep).ToList();
            }

            foreach (var candidate in candidates)
            {
                var sessionId = candidate.SessionId;
                if (candidate.ReportedAt is { } reportedAt && (!deleting || reportedAt > now - wait || tally.Batches == maxBatches))
                {
                    // Reported and waiting for its delete; no search until the delete is on, due, and the sweep has batches left.
                    tally.Complete = false;
                    waiting++;
                    continue;
                }

                try
                {
                    searched++;
                    var last = await _store.ReadLastSequenceAsync(sessionId, ct);
                    var copies = await _store.ReadDuplicateQueueRowsAsync(sessionId,
                        Math.Max(1, (maxBatches - tally.Batches) * batchSize), ct);
                    if (copies.Total == 0)
                    {
                        // The last sequence was read before the search, so a row stored since is searched next time.
                        await _store.MarkDuplicateQueueRowsCleanAsync(sessionId, last ?? -1, now, ct);
                        continue;
                    }

                    // Clean only once a later search says so.
                    tally.Complete = false;
                    if (candidate.ReportedAt is null)
                    {
                        await _store.ReportDuplicateQueueRowsAsync(sessionId, copies.Total, now, ct);
                        reported += copies.Total;
                        if (deleting)
                            _logger.LogInformation(
                                "Found {Count} duplicate queue row(s) in ended session {SessionId}; they are deleted from {DueAt:o} on",
                                copies.Total, sessionId, now + wait);
                        else
                            _logger.LogInformation(
                                "Found {Count} duplicate queue row(s) in ended session {SessionId}; nothing is deleted while Retention:DuplicateQueueRowDeleteEnabled is false",
                                copies.Total, sessionId);
                        continue;
                    }

                    var removedHere = 0;
                    foreach (var batch in copies.Copies.Chunk(batchSize))
                    {
                        if (tally.Batches == maxBatches)
                            break;
                        var started = Stopwatch.GetTimestamp();
                        var rows = await MutateTranscriptAsync(sessionId,
                            () => _store.DeleteDuplicateQueueRowsAsync(sessionId, batch, ct), ct);
                        tally.Batches++;
                        tally.Rows += rows;
                        removedHere += rows;
                        tally.BatchMilliseconds.Add((long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    }

                    if (removedHere > 0)
                        cleanedSessions++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // One session must not stop the others. Only the exception types are logged, as for a failed pass.
                    _work.Discard();
                    tally.Complete = false;
                    failed++;
                    firstFailure ??= ExceptionTypeChain(ex);
                    _logger.LogWarning("Duplicate queue row pass failed for ended session {SessionId}: {ExceptionType}",
                        sessionId, ExceptionTypeChain(ex));
                }
            }
        }

        if (tally.Rows > 0 || reported > 0 || !tally.Complete)
        {
            _logger.LogInformation(
                "Removed {Count} duplicate queue row(s) from {Sessions} ended session(s) over {Batches} batch(es); {Reported} more found and reported; {Searched} session(s) searched, {Waiting} waiting for their delete, {Failed} failed; delete enabled {DeleteEnabled}; complete {Complete}; batch ms {BatchMilliseconds}",
                tally.Rows, cleanedSessions, tally.Batches, reported, searched, waiting, failed, deleting, tally.Complete,
                string.Join(",", tally.BatchMilliseconds));
        }

        if (failed > 0)
            throw new InvalidOperationException(
                $"The duplicate queue row pass failed for {failed} session(s); the first failure was {firstFailure}.");

        return tally.Rows;
    }

    /// <summary>
    /// Deletes settled queue rows past the window. Never a <c>Pending</c> row (parked messages
    /// stay Pending by design) and never an unsettled Channel-origin correlation (CARD-0067).
    /// Independent of session liveness — this is what bounds a long-lived always-on session's queue.
    /// Stamps an unstamped caller completion note before deleting its row so retention cannot
    /// reopen the CARD-0478 replay hole.
    /// </summary>
    public async Task<int> PruneQueuedMessagesAsync(CancellationToken ct)
    {
        if (_settings.QueuedMessageRetentionDays <= 0)
            return 0;

        var cutoff = UtcNow().AddDays(-_settings.QueuedMessageRetentionDays);
        var removed = 0;
        foreach (var sessionId in await _store.ReadQueueSessionCandidatesAsync(cutoff, ct))
            removed += await MutateTranscriptAsync(sessionId,
                () => _store.DeleteEligibleQueueRowsAsync(sessionId, cutoff, ct), ct);
        if (removed > 0)
        {
            _logger.LogInformation(
                "Pruned {Count} settled queued message(s) past retention",
                removed);
        }

        return removed;
    }

    /// <summary>
    /// CARD-0514: resolved modal episodes follow ordinary queue retention. Open episodes are never
    /// pruned — Attention reads them independently of incident history.
    /// </summary>
    public async Task<int> PruneResolvedModalEpisodesAsync(CancellationToken ct)
    {
        if (_settings.QueuedMessageRetentionDays <= 0)
            return 0;
        var cutoff = UtcNow().AddDays(-_settings.QueuedMessageRetentionDays);
        return await _store.DeleteResolvedModalEpisodesAsync(cutoff, ct);
    }

    /// <summary>
    /// Deletes a whole AgentTask tree past <see cref="RetentionSettings.TaskRetentionDays"/>
    /// when every row sharing that <c>RootTaskId</c> is terminal
    /// (<see cref="AgentTaskStatus.Succeeded"/> / <see cref="AgentTaskStatus.Failed"/> /
    /// <see cref="AgentTaskStatus.Canceled"/>) and the tree's newest
    /// <c>COALESCE(CompletedAt, CreatedAt)</c> is older than the cutoff. Never a partial tree:
    /// <c>ParentTaskId</c> is Restrict on purpose, so deletes go children-first (Depth
    /// descending) inside one transaction. <c>AgentTaskEvents</c> cascade.
    /// CARD-1654: the scan is batched. See <see cref="PruneTaskBatchesAsync"/>.
    /// CARD-2896 S2: only in mode <see cref="TaskRetentionMode.Delete"/>, which <see cref="RetentionSettingsValidator"/> refuses
    /// until S4, so no configured host runs it. S3 replaces it with the marked, archived delete.
    /// </summary>
    public async Task<int> PruneTasksAsync(CancellationToken ct) =>
        await PruneTaskBatchesAsync(new TaskPruneTally(), _taskCursor, preview: false, ct);

    /// <summary>Count the next task sweep without advancing its shared cursor or reserving any trees.</summary>
    public async Task<DataRetentionTaskPruneProgress> PreviewTasksAsync(CancellationToken ct)
    {
        var cursor = new DataRetentionTaskCursor { After = _taskCursor.After };
        var tally = new TaskPruneTally();
        await PruneTaskBatchesAsync(tally, cursor, preview: true, ct);
        return tally.Snapshot(cursor.After);
    }

    /// <summary>
    /// CARD-1654. The whole-table eligibility query outgrew the 30 s Npgsql default command
    /// timeout on the desktop, and its failure aborted the sweep. Candidate roots are now taken
    /// <see cref="RetentionSettings.TaskPruneBatchSize"/> at a time in RootTaskId order, and each
    /// batch runs the unchanged eligibility rules restricted to its roots, then deletes the eligible
    /// trees in its own transaction with the batch command timeout. A candidate needs one row older
    /// than the cutoff, which every row of an eligible tree is, so no eligible tree is skipped and
    /// no kept tree becomes eligible. At most <see cref="RetentionSettings.TaskPruneMaxBatchesPerSweep"/>
    /// batches run per sweep; the shared cursor resumes there next sweep.
    /// CARD-1658: the outbound-task-id protection is loaded for every batch attempt, so a task that
    /// became referenced after an earlier batch is never deleted by a later one. A batch that fails
    /// <see cref="TaskBatchAttempts"/> times in a row is skipped (logged by exception type only) and
    /// the scan continues; the skipped trees are revisited when the scan wraps, and the pass still
    /// reports the last failure after it has moved on.
    /// CARD-1662: the failed attempts are budgeted per sweep. When a range ends with
    /// <see cref="RetentionSettings.TaskPruneMaxFailedAttemptsPerSweep"/> or more failed attempts
    /// spent, the pass stops for this sweep and reports Failed (the last failure), the later passes
    /// run, and the cursor resumes after that range (CARD-1670: a short final range completes the scan and
    /// still reports the spent budget). The budget is read when a range ends and a range gets all
    /// <see cref="TaskBatchAttempts"/> attempts, so one sweep spends at most the budget plus two.
    /// Without it a sweep in which every batch times out ran every batch up to the cap three times
    /// (about 2.5 hours at the defaults).
    /// </summary>
    private async Task<int> PruneTaskBatchesAsync(TaskPruneTally tally, DataRetentionTaskCursor cursor,
        bool preview, CancellationToken ct)
    {
        if (!LegacyTaskDeleteEnabled)
            return 0;

        var cutoff = UtcNow().AddDays(-_settings.TaskRetentionDays);
        var batchSize = _settings.TaskPruneBatchSize > 0 ? _settings.TaskPruneBatchSize : 100;
        var maxBatches = _settings.TaskPruneMaxBatchesPerSweep > 0 ? _settings.TaskPruneMaxBatchesPerSweep : 50;
        var failureBudget = _settings.TaskPruneMaxFailedAttemptsPerSweep > 0 ? _settings.TaskPruneMaxFailedAttemptsPerSweep : 6;
        var batchTimeout = TimeSpan.FromSeconds(
            _settings.TaskPruneBatchCommandTimeoutSeconds > 0 ? _settings.TaskPruneBatchCommandTimeoutSeconds : 60);

        Exception? skipped = null;
        Exception? lastFailure = null;
        using (_store.UseCommandTimeout(batchTimeout))
        {
            while (tally.Batches < maxBatches)
            {
                var batch = await _store.ReadTaskRootsAsync(cutoff, cursor.After, batchSize, ct);
                if (batch.Count == 0)
                {
                    cursor.After = null;
                    tally.ScanComplete = true;
                    break;
                }

                tally.Batches++;
                tally.CandidateRoots += batch.Count;
                var started = Stopwatch.GetTimestamp();
                for (var attempt = 1; ; attempt++)
                {
                    // Not a range fault: a protection load failure (a malformed descriptor) ends the pass.
                    var outboundTaskIds = await LoadOutboundTaskIdsAsync(ct);
                    try
                    {
                        var (trees, rows) = preview
                            ? await _store.PreviewTaskTreesAsync(batch, cutoff, outboundTaskIds, ct)
                            : await _store.DeleteTaskTreesAsync(batch, cutoff, outboundTaskIds, ct);
                        tally.Trees += trees;
                        tally.Rows += rows;
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        _work.Discard();
                        tally.FailedAttempts++;
                        lastFailure = ex;
                        if (attempt < TaskBatchAttempts)
                            continue;
                        tally.SkippedRanges++;
                        skipped = ex;
                        _logger.LogWarning(
                            "Data retention task prune skipped a failing root range after {Attempts} attempt(s): {ExceptionType}",
                            attempt, ExceptionTypeChain(ex));
                        break;
                    }
                }
                tally.BatchMilliseconds.Add((long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                // CARD-1670 (f). The budget is read at every range end, the short final range included, so a budget
                // spent there reports FailureBudgetSpent (and Failed) the same as one spent on a full range.
                var budgetSpent = tally.FailedAttempts >= failureBudget;
                if (budgetSpent)
                {
                    tally.FailureBudgetSpent = true;
                    skipped ??= lastFailure;
                    _logger.LogWarning(
                        "Data retention task prune stopped for this sweep after {FailedAttempts} failed attempt(s) (budget {Budget}); the scan resumes next sweep",
                        tally.FailedAttempts, failureBudget);
                }

                if (batch.Count < batchSize)
                {
                    cursor.After = null;
                    tally.ScanComplete = true;
                    break;
                }

                cursor.After = batch[^1];
                if (budgetSpent)
                    break;
            }
        }

        if (!preview && (tally.Rows > 0 || !tally.ScanComplete))
        {
            _logger.LogInformation(
                "Pruned {Count} task row(s) in {Trees} tree(s) past retention over {Batches} batch(es); scan complete {ScanComplete}; skipped range(s) {SkippedRanges}; batch ms {BatchMilliseconds}",
                tally.Rows, tally.Trees, tally.Batches, tally.ScanComplete, tally.SkippedRanges,
                string.Join(",", tally.BatchMilliseconds));
        }

        if (skipped is not null)
            ExceptionDispatchInfo.Capture(skipped).Throw();
        return tally.Rows;
    }

    private const int TaskBatchAttempts = 3;

    /// <summary>
    /// CARD-0079. A confirmed legacy Check publication keeps its logical identity.
    /// Captured facts and render context age out. The produced body, digest, and
    /// ProducedAt stay, because a Produced row without them violates the completeness check.
    /// Deleting the row would let a later capture mint a second note.
    /// </summary>
    public async Task RetainConfirmedPublicationIdentitiesAsync(CancellationToken ct)
    {
        var updated = await _store.RetainConfirmedPublicationIdentitiesAsync(ct);
        if (updated > 0)
        {
            _logger.LogInformation(
                "Retained {Count} confirmed legacy Check publication identities as tombstones",
                updated);
        }
    }

    /// <summary>
    /// CARD-0079. Unresolved episodes stay. Terminal action rows stay for
    /// <see cref="CheckCompactionRecoveryStates.TerminalAuditDays"/>, which is longer
    /// than ordinary incident retention. The supervision-state receipt gate is a
    /// different row and is not cleared here.
    /// </summary>
    public async Task<int> PruneCheckCompactionRecoveriesAsync(CancellationToken ct)
    {
        var cutoff = UtcNow().AddDays(-CheckCompactionRecoveryStates.TerminalAuditDays);
        var unresolved = CheckCompactionRecoveryStates.Unresolved;
        var removed = await _store.DeleteTerminalCompactionRecoveriesAsync(cutoff, unresolved, ct);
        if (removed > 0)
        {
            _logger.LogInformation(
                "Pruned {Count} terminal compaction-recovery row(s) past the 90-day audit window",
                removed);
        }

        return removed;
    }

    /// <summary>
    /// Deletes subscription-usage samples older than
    /// <see cref="RetentionSettings.SubscriptionUsageRetentionDays"/>. Independent of session
    /// liveness — the quota belongs to a subscription. <c>&lt;= 0</c> disables the pass.
    /// CARD-1658: deleted in bounded batches; see <see cref="PruneRowBatchesAsync"/>.
    /// </summary>
    public Task<int> PruneSubscriptionUsageSamplesAsync(CancellationToken ct) =>
        PruneSubscriptionUsageSamplesAsync(new RowBatchTally(), ct);

    private async Task<int> PruneSubscriptionUsageSamplesAsync(RowBatchTally tally, CancellationToken ct)
    {
        if (_settings.SubscriptionUsageRetentionDays <= 0)
            return 0;

        var cutoff = SubscriptionUsageCutoff();
        var removed = await PruneRowBatchesAsync(tally, size => _store.DeleteUsageSamplesAsync(cutoff, size, ct));
        if (removed > 0 || !tally.Complete)
        {
            _logger.LogInformation(
                "Pruned {Count} subscription-usage sample(s) past retention over {Batches} batch(es); complete {Complete}; batch ms {BatchMilliseconds}",
                removed, tally.Batches, tally.Complete, string.Join(",", tally.BatchMilliseconds));
        }

        return removed;
    }

    public Task<int> PruneSubscriptionQuotaObservationsAsync(CancellationToken ct) =>
        PruneSubscriptionQuotaObservationsAsync(new RowBatchTally(), ct);

    private Task<int> PruneSubscriptionQuotaObservationsAsync(RowBatchTally tally, CancellationToken ct)
    {
        if (_settings.SubscriptionUsageRetentionDays <= 0)
            return Task.FromResult(0);

        var cutoff = SubscriptionUsageCutoff();
        return PruneRowBatchesAsync(tally, size => _store.DeleteQuotaObservationsAsync(cutoff, size, ct));
    }

    private DateTime SubscriptionUsageCutoff() => UtcNow().AddDays(-_settings.SubscriptionUsageRetentionDays);

    /// <summary>
    /// CARD-1658. The audit pass: nulls <c>FullContent</c> on records older than
    /// <see cref="AuditSettings.RetentionDays"/>, keeping no copy (the same cutoff and effect as
    /// <see cref="AuditService.ArchiveFullContentAsync"/>, by design), in bounded batches.
    /// </summary>
    private async Task<int> ArchiveAuditFullContentAsync(RowBatchTally tally, CancellationToken ct)
    {
        var cutoff = AuditService.ArchiveCutoff(_auditSettings.RetentionDays);
        var archived = await PruneRowBatchesAsync(tally,
            size => _auditService.ArchiveFullContentBatchAsync(cutoff, size, ct));
        if (archived > 0 || !tally.Complete)
        {
            _logger.LogInformation(
                "Archived FullContent of {Count} audit record(s) past retention over {Batches} batch(es); complete {Complete}; batch ms {BatchMilliseconds}",
                archived, tally.Batches, tally.Complete, string.Join(",", tally.BatchMilliseconds));
        }

        return archived;
    }

    /// <summary>
    /// CARD-1658. The passes after Tasks were single unbounded statements under the 30 s default
    /// command timeout. Each now runs <paramref name="batch"/> (one statement touching at most
    /// <see cref="RetentionSettings.RowPruneBatchSize"/> rows, its own implicit transaction) under
    /// <see cref="RetentionSettings.RowPruneBatchCommandTimeoutSeconds"/>, until a batch comes back
    /// short or <see cref="RetentionSettings.RowPruneMaxBatchesPerSweep"/> is reached. The predicate
    /// is the pass's own, so what a pass deletes is unchanged; a capped pass continues next sweep.
    /// </summary>
    private async Task<int> PruneRowBatchesAsync(RowBatchTally tally, Func<int, Task<int>> batch)
    {
        var batchSize = _settings.RowPruneBatchSize > 0 ? _settings.RowPruneBatchSize : 1000;
        var maxBatches = _settings.RowPruneMaxBatchesPerSweep > 0 ? _settings.RowPruneMaxBatchesPerSweep : 50;
        var batchTimeout = TimeSpan.FromSeconds(
            _settings.RowPruneBatchCommandTimeoutSeconds > 0 ? _settings.RowPruneBatchCommandTimeoutSeconds : 60);
        using (_store.UseCommandTimeout(batchTimeout))
        {
            while (tally.Batches < maxBatches)
            {
                var started = Stopwatch.GetTimestamp();
                var rows = await batch(batchSize);
                tally.Batches++;
                tally.Rows += rows;
                tally.BatchMilliseconds.Add((long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                if (rows < batchSize)
                {
                    tally.Complete = true;
                    break;
                }
            }
        }

        return tally.Rows;
    }

    /// <summary>
    /// PersistentSessionId is a loose string (no FK). Parse with the same Guid.TryParse
    /// semantics AgentSupervisorService.FindPersistentSessionAsync uses so a Failed row that
    /// CARD-0056 may re-adopt is never emptied or deleted.
    /// </summary>
    private async Task<HashSet<Guid>> LoadPersistentSessionIdsAsync(CancellationToken ct)
    {
        var protectedIds = new HashSet<Guid>();
        var rawIds = await _store.ReadPersistentSessionIdsAsync(ct);
        foreach (var raw in rawIds)
        {
            if (Guid.TryParse(raw, out var id))
                protectedIds.Add(id);
        }

        return protectedIds;
    }

    /// <summary>
    /// CARD-1446 D-5 (S5). Deletes <c>WorktreeResidueRunCandidates</c> rows with Outcome <c>Held</c> or
    /// <c>Preview</c> whose <c>EvaluatedAt</c> is past <see cref="RetentionSettings.WorktreeResidueHeldRowRetentionDays"/>.
    /// Run headers and action rows (<c>Queued</c>, <c>Refused</c>, <c>Partial</c>, <c>Removed</c>) are never
    /// touched, so every queued cleanup request keeps its provenance. Nonpositive days disables the pass.
    /// CARD-1658: deleted in bounded batches; see <see cref="PruneRowBatchesAsync"/>.
    /// </summary>
    public Task<int> PruneWorktreeResidueHeldRowsAsync(CancellationToken ct) =>
        PruneWorktreeResidueHeldRowsAsync(new RowBatchTally(), ct);

    private async Task<int> PruneWorktreeResidueHeldRowsAsync(RowBatchTally tally, CancellationToken ct)
    {
        if (_settings.WorktreeResidueHeldRowRetentionDays <= 0)
            return 0;

        var cutoff = UtcNow().AddDays(-_settings.WorktreeResidueHeldRowRetentionDays);
        var removed = await PruneRowBatchesAsync(tally, size => _store.DeleteResidueCandidatesAsync(cutoff, size, ct));
        if (removed > 0 || !tally.Complete)
        {
            _logger.LogInformation(
                "Pruned {Count} worktree-residue Held/Preview candidate row(s) past retention over {Batches} batch(es); complete {Complete}; batch ms {BatchMilliseconds}; run headers and action rows kept",
                removed, tally.Batches, tally.Complete, string.Join(",", tally.BatchMilliseconds));
        }

        return removed;
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;

    private sealed class TaskPruneTally
    {
        public int Batches;
        public int CandidateRoots;
        public int Trees;
        public int Rows;
        public bool ScanComplete;
        public int FailedAttempts;
        public int SkippedRanges;
        public bool FailureBudgetSpent;
        public List<long> BatchMilliseconds { get; } = [];

        public DataRetentionTaskPruneProgress Snapshot(Guid? cursor) =>
            new(Batches, CandidateRoots, Trees, Rows, ScanComplete, cursor, FailedAttempts, SkippedRanges,
                BatchMilliseconds.ToList(), FailureBudgetSpent);
    }

    /// <summary>CARD-1658. Progress of one batched row pass.</summary>
    private sealed class RowBatchTally
    {
        public int Batches;
        public int Rows;
        public bool Complete;
        public List<long> BatchMilliseconds { get; } = [];

        public DataRetentionBatchProgress Snapshot() => new(Batches, Rows, Complete, BatchMilliseconds.ToList());
    }

    private async Task<HashSet<Guid>> LoadOutboundTaskIdsAsync(CancellationToken ct)
    {
        var ids = (await _store.ReadOutboundSourceTaskIdsAsync(ct)).ToHashSet();
        // Captures contain every batch/implied member, not only the legacy SourceTaskId.
        await foreach (var delivery in _store.StreamProtectedDeliveries().WithCancellation(ct))
        {
            if (delivery.SourceTaskId is Guid source) ids.Add(source);
            if (delivery.ConversionTaskId is Guid converter) ids.Add(converter);
            if (delivery.CaptureJson is null) continue;
            // A malformed descriptor refuses this prune pass: deleting its unknown inputs
            // would make a visible, repairable failed intent irrecoverable.
            foreach (var task in ChannelReplyPreparation.Deserialize(delivery.CaptureJson).Tasks)
                ids.Add(task.TaskId);
        }
        return ids;
    }
}

public sealed record DataRetentionSweepResult(
    int Transcripts, int QueuedMessages, int Sessions, int Tasks, int AuditRecords,
    int SubscriptionUsageSamples = 0, int WorktreeResidueHeldRows = 0,
    IReadOnlyList<DataRetentionPassOutcome>? Passes = null,
    DataRetentionTaskPruneProgress? TaskPrune = null,
    int DuplicateQueueRows = 0,
    TaskRetentionMarkReport? TaskMarks = null);

/// <summary>
/// CARD-1654. Where the task-prune scan stopped. A singleton, so a sweep that hits
/// <see cref="RetentionSettings.TaskPruneMaxBatchesPerSweep"/> resumes there next sweep.
/// </summary>
public sealed class DataRetentionTaskCursor
{
    private readonly object _gate = new();
    private Guid? _after;

    public Guid? After
    {
        get { lock (_gate) return _after; }
        set { lock (_gate) _after = value; }
    }
}

public enum DataRetentionPassStatus { Completed, Failed, Skipped }

/// <summary>
/// CARD-1654. One sweep pass. <c>ExceptionType</c> names types only, never row data.
/// CARD-1658: <c>Progress</c> is set for the batched row passes after Tasks.
/// </summary>
public sealed record DataRetentionPassOutcome(string Pass, DataRetentionPassStatus Status, string? ExceptionType = null,
    DataRetentionBatchProgress? Progress = null);

/// <summary>
/// CARD-1658. Batched row-pass progress for one sweep. <c>Complete</c> is false when the per-sweep
/// batch cap stopped the pass; <c>BatchMilliseconds</c> is each batch statement's wall time.
/// </summary>
public sealed record DataRetentionBatchProgress(int Batches, int Rows, bool Complete, IReadOnlyList<long> BatchMilliseconds);

/// <summary>
/// CARD-1654. Task-prune progress for one sweep. <c>ScanComplete</c> is false when the per-sweep
/// batch cap stopped the scan; the next sweep resumes after <c>Cursor</c>.
/// CARD-1658: <c>FailedAttempts</c> counts failed batch attempts, <c>SkippedRanges</c> the root ranges
/// skipped after three consecutive failures, <c>BatchMilliseconds</c> each batch's wall time.
/// CARD-1662: <c>FailureBudgetSpent</c> is true when <see cref="RetentionSettings.TaskPruneMaxFailedAttemptsPerSweep"/>
/// stopped the scan for this sweep.
/// </summary>
public sealed record DataRetentionTaskPruneProgress(
    int Batches, int CandidateRoots, int Trees, int Rows, bool ScanComplete, Guid? Cursor,
    int FailedAttempts = 0, int SkippedRanges = 0, IReadOnlyList<long>? BatchMilliseconds = null,
    bool FailureBudgetSpent = false);
