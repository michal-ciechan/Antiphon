using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Records observations, keeps one episode per condition, resolves after two clear scans, and
/// commits at most one aggregate nudge per directive per cooldown with its audit. It never sends
/// the nudge (S4) or pages anyone (S5), and never dispatches, cancels, recovers or moves a card.
/// </summary>
public sealed class ExpectationWatchdogService
{
    private readonly IExpectationWatchdogStore _store;
    private readonly IUnitOfWork _work;
    private readonly ISetBasedWriter _writer;
    private readonly Func<ExpectationDirectiveSettings, string, DateTime, ExpectationProbeInput, CancellationToken,
        Task<ExpectationSnapshot>> _readSnapshot;
    private readonly IExpectationWatchdogLedger _ledger;
    private readonly TimeProvider _time;
    private readonly IExpectationCatchUp _catchUp;
    private readonly ExpectationTimingSettings _timing;
    private readonly Func<Guid, CancellationToken, Task<int>>? _readWriteCeiling;

    public ExpectationWatchdogService(
        IExpectationWatchdogStore store, IUnitOfWork work, ISetBasedWriter writer,
        Func<ExpectationDirectiveSettings, string, DateTime, ExpectationProbeInput, CancellationToken,
            Task<ExpectationSnapshot>> readSnapshot,
        IExpectationWatchdogLedger ledger, TimeProvider time, IExpectationCatchUp? catchUp = null,
        ExpectationTimingSettings? timing = null, Func<Guid, CancellationToken, Task<int>>? readWriteCeiling = null)
    {
        _store = store;
        _work = work;
        _writer = writer;
        _readSnapshot = readSnapshot;
        _ledger = ledger;
        _time = time;
        _catchUp = catchUp ?? NoExpectationCatchUp.Instance;
        _timing = timing ?? new ExpectationTimingSettings();
        _readWriteCeiling = readWriteCeiling;
    }

    /// <summary>
    /// Scan every directive, least recently scanned successfully first. One directive's failure is
    /// recorded on its own state and does not skip the others.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, ExpectationScanResult?>> ScanAllAsync(
        IReadOnlyList<ExpectationDirectiveSettings> directives,
        Func<ExpectationDirectiveSettings, ExpectationProbeInput> probes,
        CancellationToken ct)
    {
        var ids = directives.Select(directive => directive.Id.Trim()).ToList();
        var cursors = await _store.ReadScanCursorsAsync(ids, ct);
        var ordered = directives
            .OrderBy(directive => cursors.TryGetValue(directive.Id.Trim(), out var at) ? at ?? DateTime.MinValue : DateTime.MinValue)
            .ThenBy(directive => directive.Id, StringComparer.Ordinal)
            .ToList();
        var results = new Dictionary<string, ExpectationScanResult?>(StringComparer.Ordinal);
        foreach (var directive in ordered)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                results[directive.Id] = await ScanAsync(directive, probes(directive), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _work.Discard();
                results[directive.Id] = null;
                var asOf = DateTime.SpecifyKind(_time.GetUtcNow().UtcDateTime, DateTimeKind.Utc);
                await _ledger.RecordObservationAsync(
                    directive.Id,
                    await _store.ResolveConfigDigestAsync(directive, _timing, ct),
                    asOf,
                    successful: false,
                    "scan failed: " + ex.GetType().Name,
                    ct);
                _work.Discard();
            }
        }

        return results;
    }

    public async Task<ExpectationScanResult> ScanAsync(
        ExpectationDirectiveSettings directive,
        ExpectationProbeInput probes,
        CancellationToken ct)
    {
        var asOf = DateTime.SpecifyKind(_time.GetUtcNow().UtcDateTime, DateTimeKind.Utc);
        var digest = await _store.ResolveConfigDigestAsync(directive, _timing, ct);
        var snapshot = await _readSnapshot(directive, digest, asOf, probes, ct);
        var evaluation = ExpectationWatchdogPolicy.Evaluate(snapshot, directive, _timing);
        if (snapshot.ProbeUnknown || evaluation.ObservationUnknown || !snapshot.DirectiveActive)
        {
            await _ledger.RecordObservationAsync(
                directive.Id,
                digest,
                asOf,
                successful: false,
                snapshot.ProbeError ?? evaluation.ProbeError ?? "observation preserved",
                ct);
            _work.Discard();
            return new ExpectationScanResult(evaluation, 0);
        }

        var previousScan = await _store.ReadLastScanAsync(directive.Id, ct);

        if (snapshot.ConfigChanged)
        {
            await _ledger.ResolveDigestMismatchesAsync(directive.Id, digest, asOf, ct);
            _work.Discard();
        }

        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var condition in DueConditions(evaluation))
        {
            await OpenAsync(directive.Id, digest, condition, asOf, ct);
            observed.Add(condition.SubjectKey);
        }

        foreach (var lane in evaluation.Capacity.Where(lane => lane.InDeficit && !lane.IsDue))
        {
            await OpenAsync(directive.Id, digest, CapacityCondition(lane), asOf, ct);
            observed.Add(lane.SubjectKey);
        }

        await _ledger.ResolveClearedAsync(
            directive.Id,
            digest,
            observed,
            evaluation.UnknownSubjectKeys,
            evaluation.PreservesOpenEpisodes,
            previousScan,
            asOf,
            snapshot.UnobservedNoteSubjects,
            ct);

        await _ledger.RecordObservationAsync(directive.Id, digest, asOf,
            successful: true, error: null, ct);
        _work.Discard();

        var nudge = await NudgeAsync(directive, digest, asOf, probes, DueConditions(evaluation).ToList(), ct);
        await _writer.UpdateAsync<ExpectationWatchState>(state => state.DirectiveId == directive.Id,
        [
            ColumnValue<ExpectationWatchState>.Of(state => state.ConfigDigest, digest),
            ColumnValue<ExpectationWatchState>.Of(state => state.NoteOutboxCursorAt, snapshot.NextNoteOutboxCursorAt),
            ColumnValue<ExpectationWatchState>.Of(state => state.NoteOutboxCursorId, snapshot.NextNoteOutboxCursorId),
            ColumnValue<ExpectationWatchState>.Of(state => state.NoteQueueCursorAt, snapshot.NextNoteQueueCursorAt),
            ColumnValue<ExpectationWatchState>.Of(state => state.NoteQueueCursorId, snapshot.NextNoteQueueCursorId),
        ], ct);
        return nudge is null
            ? new ExpectationScanResult(evaluation, 0)
            : new ExpectationScanResult(evaluation, 1, nudge.Value.Id, nudge.Value.Subjects);
    }

    /// <summary>
    /// Cooldown is ten minutes per directive. A never-nudged immediate fence may bypass it once;
    /// a bypass cannot follow a bypass. An episode already nudged repeats no sooner than thirty
    /// minutes later. Before commit: catch up transcripts, re-read, keep only what is still due.
    /// </summary>
    private async Task<(Guid Id, IReadOnlyList<string> Subjects)?> NudgeAsync(
        ExpectationDirectiveSettings directive,
        string digest,
        DateTime asOf,
        ExpectationProbeInput probes,
        IReadOnlyList<ExpectationCondition> due,
        CancellationToken ct)
    {
        if (due.Count == 0)
            return null;

        var subjects = due.Select(condition => condition.SubjectKey).Distinct().ToList();
        var episodes = await _store.ReadOpenEpisodesAsync(directive.Id, digest, subjects, ct);
        if (episodes.Count == 0)
            return null;

        var since = episodes.Min(row => row.FirstObservedAt);
        var history = await _store.ReadHistoryAsync(directive.Id, since, ct);
        var lastNudged = new Dictionary<Guid, (DateTime Created, DateTime? Answered)>();
        foreach (var row in history)
        {
            foreach (var id in JsonSerializer.Deserialize<List<Guid>>(row.EpisodeIdsJson) ?? [])
            {
                if (!lastNudged.TryGetValue(id, out var at) || row.CreatedAt > at.Created)
                    lastNudged[id] = (row.CreatedAt, row.AnsweredAt);
            }
        }

        var episodeBySubject = episodes.ToDictionary(row => row.SubjectKey, StringComparer.Ordinal);
        bool Eligible(ExpectationCondition condition) =>
            episodeBySubject.TryGetValue(condition.SubjectKey, out var episode)
            && (!lastNudged.TryGetValue(episode.Id, out var at)
                || (at.Answered is { } answered
                    && asOf - answered >= TimeSpan.FromMinutes(_timing.RepeatMinutes)));
        bool NeverNudged(ExpectationCondition condition) =>
            episodeBySubject.TryGetValue(condition.SubjectKey, out var episode) && !lastNudged.ContainsKey(episode.Id);

        var eligible = due.Where(Eligible).ToList();
        if (eligible.Count == 0)
            return null;

        var recent = await _store.ReadRecentNudgesAsync(directive.Id, ct);
        var latest = recent.Count > 0 ? recent[0] : null;
        if (latest is not null && asOf - latest.CreatedAt < TimeSpan.FromMinutes(_timing.NudgeCooldownMinutes))
        {
            var latestWasBypass = recent.Count > 1
                && latest.CreatedAt - recent[1].CreatedAt < TimeSpan.FromMinutes(_timing.NudgeCooldownMinutes);
            var urgent = eligible.Any(condition =>
                condition.Kind == ExpectationEpisodeKind.DispatchFence && condition.Immediate && NeverNudged(condition));
            if (!urgent || latestWasBypass)
                return null;
        }

        // Fresh evidence immediately before minting: a receipt or a settlement may have landed.
        var sessions = await CatchUpSessionsAsync(directive, eligible, ct);
        await _catchUp.CatchUpAsync(sessions, ct);
        _work.Discard();
        var fresh = await _readSnapshot(directive, digest, asOf, probes, ct);
        var freshEvaluation = ExpectationWatchdogPolicy.Evaluate(fresh, directive, _timing);
        if (fresh.ProbeUnknown || freshEvaluation.ObservationUnknown || !fresh.DirectiveActive)
            return null;
        var stillDue = DueConditions(freshEvaluation).ToDictionary(row => row.SubjectKey, StringComparer.Ordinal);
        var batch = eligible
            .Where(condition => stillDue.ContainsKey(condition.SubjectKey))
            .Select(condition => stillDue[condition.SubjectKey])
            .ToList();
        if (batch.Count == 0)
            return null;

        var nudgeId = Guid.NewGuid();
        var maxBytes = ExpectationPromptFormatter.DefaultCeilingChars;
        if (_readWriteCeiling is not null)
        {
            var pointer = await _store.ReadSessionPointerAsync(directive.AgentId, ct);
            if (Guid.TryParse(pointer, out var destination))
                maxBytes = await _readWriteCeiling(destination, ct);
        }
        var fittedBody = ExpectationPromptFormatter.FormatForWrite(
            nudgeId, directive.Id, directive.BoardId, batch, asOf, maxBytes);
        // A committed nudge still provides a stable audit/operator identity when the destination
        // cannot accept even the minimum marked prompt. It must never be typed with another body.
        var body = fittedBody
            ?? ExpectationPromptFormatter.Format(nudgeId, directive.Id, directive.BoardId, batch, asOf);
        var batchSubjects = batch.Select(condition => condition.SubjectKey).ToList();
        var evidence = string.Join("; ", batch.Select(condition => condition.Kind + " " + condition.ReasonCode));
        if (evidence.Length > ExpectationLedger.MaxEvidenceChars)
            evidence = evidence[..ExpectationLedger.MaxEvidenceChars];
        var commit = await _ledger.CommitAggregateNudgeAsync(
            new ExpectationAggregateNudgeRequest(
                nudgeId,
                directive.Id,
                digest,
                directive.BoardId,
                directive.AuditCardId,
                batchSubjects.Select(subject => episodeBySubject[subject].Id).ToList(),
                batchSubjects,
                batch.SelectMany(condition => condition.AffectedTaskIds).Distinct().ToList(),
                evidence,
                body,
                latest?.Id,
                asOf,
                asOf + TimeSpan.FromMinutes(_timing.NudgeCooldownMinutes)),
            ct);
        if (commit is not null && fittedBody is null)
        {
            await using var refusal = await _work.BeginAsync(ct, joinExisting: false);
            await _writer.UpdateAsync<ExpectationNudge>(n => n.Id == nudgeId && n.AttemptState == ExpectationAttemptState.None,
            [
                ColumnValue<ExpectationNudge>.Of(n => n.AttemptState, ExpectationAttemptState.Refused),
                ColumnValue<ExpectationNudge>.Of(n => n.OperatorOutboxState, ExpectationOperatorOutboxState.Due),
                ColumnValue<ExpectationNudge>.Of(n => n.OperatorFirstDueAt, (DateTime?)asOf),
                ColumnValue<ExpectationNudge>.Of(n => n.OperatorNextAttemptAt, (DateTime?)asOf),
            ], ct);
            await _store.AddNudgeAuditAsync(nudgeId,
                $"[expectation-nudge:{nudgeId:D}] Minimum marked prompt exceeds the destination's "
                + $"{maxBytes} byte write ceiling; operator page due without terminal input.",
                ExpectationLedger.AuditAuthor, asOf, ct);
            await _work.SaveAsync(ct);
            await refusal.CommitAsync(ct);
        }
        _work.Discard();
        return commit is null ? null : (commit.NudgeId, batchSubjects);
    }

    private async Task<IReadOnlyCollection<Guid>> CatchUpSessionsAsync(
        ExpectationDirectiveSettings directive,
        IReadOnlyList<ExpectationCondition> conditions,
        CancellationToken ct)
    {
        var taskIds = conditions.SelectMany(condition => condition.AffectedTaskIds).Distinct().ToList();
        var sessions = taskIds.Count == 0
            ? []
            : await _store.ReadTaskSessionIdsAsync(taskIds, ct);
        var owned = await _store.ReadLiveOwnerSessionIdsAsync(directive.AgentId, ct);
        return sessions.Concat(owned).Distinct().ToList();
    }

    private static IEnumerable<ExpectationCondition> DueConditions(ExpectationEvaluation evaluation)
    {
        if (evaluation.DispatchFence is { IsDue: true } fence)
            yield return fence;
        foreach (var condition in evaluation.ScopedFences.Where(condition => condition.IsDue))
            yield return condition;
        foreach (var condition in evaluation.SilentInFlight.Where(condition => condition.IsDue))
            yield return condition;
        foreach (var condition in evaluation.UndeliveredNotes.Where(condition => condition.IsDue))
            yield return condition;
        foreach (var condition in evaluation.StalledPipelines.Where(condition => condition.IsDue))
            yield return condition;
        foreach (var lane in evaluation.Capacity.Where(lane => lane.InDeficit && lane.IsDue))
            yield return CapacityCondition(lane);
    }

    private static ExpectationCondition CapacityCondition(ExpectationCapacityVerdict lane) => new()
    {
        Kind = ExpectationEpisodeKind.CapacityDeficit,
        SubjectKey = lane.SubjectKey,
        Scope = "runner:" + ExpectationSubjects.RunnerKey(lane.RunnerId),
        ReasonCode = "capacity-deficit",
        Evidence = string.IsNullOrWhiteSpace(lane.Evidence) ? "capacity deficit" : lane.Evidence,
        IsDue = lane.IsDue,
        ExplainsHeldQueue = lane.ExplainsHeldQueue,
    };

    private async Task OpenAsync(
        string directiveId,
        string digest,
        ExpectationCondition condition,
        DateTime asOf,
        CancellationToken ct)
    {
        await _ledger.OpenEpisodeAsync(
            new ExpectationEpisodeOpen(
                directiveId,
                digest,
                condition.Kind,
                condition.SubjectKey,
                condition.Evidence,
                asOf,
                null,
                null),
            ct);
        _work.Discard();
    }
}
