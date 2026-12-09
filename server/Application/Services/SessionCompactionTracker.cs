using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Folds transcript rows into <see cref="SessionCompactionFacts"/> and rebuilds the few
/// <see cref="TranscriptContextRow"/>s <see cref="SessionContextUsage.Compute"/> needs.
/// Queue kinds touch the newest-activity fact and nothing else — their text is never read.
/// </summary>
internal static class SessionCompactionTracker
{
    private const string ClearText = "<command-name>/clear</command-name>";
    private const string AutoText = "Context compacted (auto)";

    internal readonly struct Ingest
    {
        public Ingest(
            long sequence,
            string kind,
            DateTime? timestamp,
            DateTime createdAt,
            int? inputTokens = null,
            int? outputTokens = null,
            int? cacheReadTokens = null,
            int? cacheCreationTokens = null,
            string? model = null,
            bool? isApiError = null,
            int? modelCalls = null,
            Func<string?>? readText = null)
        {
            Sequence = sequence;
            Kind = kind;
            Timestamp = timestamp;
            CreatedAt = createdAt;
            InputTokens = inputTokens;
            OutputTokens = outputTokens;
            CacheReadTokens = cacheReadTokens;
            CacheCreationTokens = cacheCreationTokens;
            Model = model;
            IsApiError = isApiError;
            ModelCalls = modelCalls;
            _readText = readText;
        }

        public long Sequence { get; }
        public string Kind { get; }
        public DateTime? Timestamp { get; }
        public DateTime CreatedAt { get; }
        public int? InputTokens { get; }
        public int? OutputTokens { get; }
        public int? CacheReadTokens { get; }
        public int? CacheCreationTokens { get; }
        public string? Model { get; }
        public bool? IsApiError { get; }
        public int? ModelCalls { get; }
        private readonly Func<string?>? _readText;
        public string? Text => _readText?.Invoke();
    }

    internal static void Apply(SessionCompactionFacts facts, TranscriptEntry row) =>
        Apply(facts, new Ingest(
            row.Sequence, row.Kind, row.Timestamp, row.CreatedAt,
            row.InputTokens, row.OutputTokens, row.CacheReadTokens, row.CacheCreationTokens,
            row.Model, row.IsApiError, row.ModelCalls,
            IsQueueKind(row.Kind) ? null : () => row.Text));

    internal static void Apply(SessionCompactionFacts facts, Ingest row)
    {
        NoteActivity(facts, row.Sequence, row.Timestamp, row.CreatedAt);
        if (IsQueueKind(row.Kind))
            return;

        var text = row.Text;
        var context = new TranscriptContextRow(
            row.Sequence, row.Kind, text,
            row.InputTokens, row.OutputTokens, row.CacheReadTokens, row.CacheCreationTokens,
            row.Model, row.IsApiError, row.ModelCalls, row.Timestamp);
        var at = ActivityAt(row.Timestamp, row.CreatedAt);
        if (ContextCompactionService.IsCooldownSignal(row.Kind, text)
            && (facts.CooldownSignalAt is not DateTime cool || at > cool))
            facts.CooldownSignalAt = at;

        if (SessionContextUsage.IsOccupancyBearing(context, ProviderUsageAccounting.AdditiveCache, automaticCompactionOnly: false)
            && (facts.AdditiveSequence is not long additive || row.Sequence > additive))
            AssignAdditive(facts, context);

        if (SessionContextUsage.IsOccupancyBearing(context, ProviderUsageAccounting.TurnSumInclusiveCache, automaticCompactionOnly: false)
            && NewerByTime(context, facts.TurnSumSequence, facts.TurnSumTimestamp))
            AssignTurnSum(facts, context);

        if (SessionContextUsage.IsInvalidator(context))
        {
            var clear = SessionContextUsage.IsClearCommand(context);
            if (facts.SequenceInvalidatorSequence is not long seq || row.Sequence > seq)
                AssignSequenceInvalidator(facts, context, clear);
            if (NewerByTime(context, facts.TimeInvalidatorSequence, facts.TimeInvalidatorTimestamp))
                AssignTimeInvalidator(facts, context, clear);
        }

        if (!SessionContextUsage.IsAutoCompactBoundary(context))
            return;
        if (facts.AutoBySequence is not long autoSeq || row.Sequence > autoSeq)
        {
            facts.AutoBySequence = row.Sequence;
            facts.AutoBySequenceAt = row.Timestamp;
        }
        if (NewerByTime(context, facts.AutoByTimeSequence, facts.AutoByTimeAt))
        {
            facts.AutoByTimeSequence = row.Sequence;
            facts.AutoByTimeAt = row.Timestamp;
        }
    }

    /// <summary>Builds a snapshot from the three narrow reads. Pending rows are applied afterwards.</summary>
    internal static SessionCompactionFacts FromReads(
        Guid sessionId, DateTime? newestActivity, IReadOnlyList<CompactionSignalRow> signals, CompactionUsageRead usage)
    {
        var facts = new SessionCompactionFacts
        {
            AgentSessionId = sessionId,
            NewestActivityAt = newestActivity,
        };
        foreach (var signal in signals.OrderBy(s => s.Sequence))
        {
            Apply(facts, new Ingest(
                signal.Sequence, signal.Kind, signal.Timestamp, signal.CreatedAt, readText: () => signal.Text));
        }
        if (usage.Additive is { } additive)
            AssignAdditive(facts, ToContext(additive));
        if (usage.TurnSum is { } turnSum)
            AssignTurnSum(facts, ToContext(turnSum));
        return facts;
    }

    internal static List<TranscriptContextRow> ToContextRows(SessionCompactionFacts facts)
    {
        var rows = new List<TranscriptContextRow>(4);
        if (facts.AdditiveSequence is long additive)
            rows.Add(UsageRow(additive, facts.AdditiveTimestamp, facts.AdditiveKind, facts.AdditiveInputTokens,
                facts.AdditiveOutputTokens, facts.AdditiveCacheReadTokens, facts.AdditiveCacheCreationTokens,
                facts.AdditiveModel, facts.AdditiveIsApiError, facts.AdditiveModelCalls));
        if (facts.TurnSumSequence is long turn && turn != facts.AdditiveSequence)
            rows.Add(UsageRow(turn, facts.TurnSumTimestamp, facts.TurnSumKind, facts.TurnSumInputTokens,
                facts.TurnSumOutputTokens, facts.TurnSumCacheReadTokens, facts.TurnSumCacheCreationTokens,
                facts.TurnSumModel, facts.TurnSumIsApiError, facts.TurnSumModelCalls));
        AddInvalidator(rows, facts.SequenceInvalidatorSequence, facts.SequenceInvalidatorTimestamp,
            facts.SequenceInvalidatorKind, facts.SequenceInvalidatorIsClear, facts);
        if (facts.TimeInvalidatorSequence is long time && time != facts.SequenceInvalidatorSequence)
            AddInvalidator(rows, time, facts.TimeInvalidatorTimestamp, facts.TimeInvalidatorKind,
                facts.TimeInvalidatorIsClear, facts);
        AddAuto(rows, facts.AutoBySequence, facts.AutoBySequenceAt);
        if (facts.AutoByTimeSequence is long autoTime
            && autoTime != facts.AutoBySequence
            && autoTime != facts.SequenceInvalidatorSequence
            && autoTime != facts.TimeInvalidatorSequence)
            AddAuto(rows, autoTime, facts.AutoByTimeAt);
        return rows;
    }

    /// <summary>
    /// Stages the facts row for the transcript inserts already tracked on <paramref name="db"/>, in the same
    /// save. A missing snapshot is backfilled from the three narrow reads of committed rows, then the pending
    /// rows are folded on top. The sweep never writes this row.
    /// </summary>
    internal static async Task StageAsync(AppDbContext db, Guid sessionId, CancellationToken ct)
    {
        var added = db.ChangeTracker.Entries<TranscriptEntry>()
            .Where(e => e.State == EntityState.Added && e.Entity.AgentSessionId == sessionId)
            .Select(e => e.Entity)
            .OrderBy(e => e.Sequence)
            .ToList();
        if (added.Count == 0)
            return;

        var facts = await db.SessionCompactionFacts
            .FirstOrDefaultAsync(f => f.AgentSessionId == sessionId, ct);
        if (facts is null)
        {
            var store = new ContextCompactionStore(db);
            facts = FromReads(
                sessionId,
                await store.ReadNewestActivityAsync(sessionId, ct),
                await store.ReadCompactSignalsAsync(sessionId, ct),
                await store.ReadUsageInputsAsync(sessionId, ct));
            db.SessionCompactionFacts.Add(facts);
        }

        foreach (var row in added)
            Apply(facts, row);
    }

    internal static bool IsQueueKind(string kind) =>
        kind is TranscriptKinds.QueueEnqueue or TranscriptKinds.QueueDequeue or TranscriptKinds.QueueRemove;

    private static void NoteActivity(SessionCompactionFacts facts, long sequence, DateTime? timestamp, DateTime createdAt)
    {
        var at = ActivityAt(timestamp, createdAt);
        if (facts.NewestActivityAt is not DateTime current || at > current)
            facts.NewestActivityAt = at;
        if (sequence > facts.CoveredThroughSequence)
            facts.CoveredThroughSequence = sequence;
    }

    private static DateTime ActivityAt(DateTime? timestamp, DateTime createdAt) => timestamp ?? createdAt;

    private static bool NewerByTime(TranscriptContextRow row, long? sequence, DateTime? timestamp)
    {
        if (sequence is not long stored)
            return true;
        return SessionContextUsage.IsLaterThan(
            row,
            new TranscriptContextRow(stored, string.Empty, null, null, null, null, null, null, Timestamp: timestamp),
            ProviderUsageAccounting.TurnSumInclusiveCache);
    }

    private static void AssignAdditive(SessionCompactionFacts facts, TranscriptContextRow row)
    {
        facts.AdditiveSequence = row.Sequence;
        facts.AdditiveTimestamp = row.Timestamp;
        facts.AdditiveKind = row.Kind;
        facts.AdditiveInputTokens = row.InputTokens;
        facts.AdditiveOutputTokens = row.OutputTokens;
        facts.AdditiveCacheReadTokens = row.CacheReadTokens;
        facts.AdditiveCacheCreationTokens = row.CacheCreationTokens;
        facts.AdditiveModel = row.Model;
        facts.AdditiveIsApiError = row.IsApiError;
        facts.AdditiveModelCalls = row.ModelCalls;
    }

    private static void AssignTurnSum(SessionCompactionFacts facts, TranscriptContextRow row)
    {
        facts.TurnSumSequence = row.Sequence;
        facts.TurnSumTimestamp = row.Timestamp;
        facts.TurnSumKind = row.Kind;
        facts.TurnSumInputTokens = row.InputTokens;
        facts.TurnSumOutputTokens = row.OutputTokens;
        facts.TurnSumCacheReadTokens = row.CacheReadTokens;
        facts.TurnSumCacheCreationTokens = row.CacheCreationTokens;
        facts.TurnSumModel = row.Model;
        facts.TurnSumIsApiError = row.IsApiError;
        facts.TurnSumModelCalls = row.ModelCalls;
    }

    private static void AssignSequenceInvalidator(SessionCompactionFacts facts, TranscriptContextRow row, bool clear)
    {
        facts.SequenceInvalidatorSequence = row.Sequence;
        facts.SequenceInvalidatorTimestamp = row.Timestamp;
        facts.SequenceInvalidatorKind = row.Kind;
        facts.SequenceInvalidatorIsClear = clear;
    }

    private static void AssignTimeInvalidator(SessionCompactionFacts facts, TranscriptContextRow row, bool clear)
    {
        facts.TimeInvalidatorSequence = row.Sequence;
        facts.TimeInvalidatorTimestamp = row.Timestamp;
        facts.TimeInvalidatorKind = row.Kind;
        facts.TimeInvalidatorIsClear = clear;
    }

    private static TranscriptContextRow ToContext(CompactionUsageInput row) =>
        new(row.Sequence, row.Kind, null, row.InputTokens, row.OutputTokens, row.CacheReadTokens,
            row.CacheCreationTokens, row.Model, row.IsApiError, row.ModelCalls, row.Timestamp);

    private static TranscriptContextRow UsageRow(
        long sequence, DateTime? timestamp, string? kind, int? input, int? output, int? cacheRead, int? cacheCreation,
        string? model, bool? isApiError, int? modelCalls) =>
        new(sequence, kind ?? string.Empty, null, input, output, cacheRead, cacheCreation, model, isApiError, modelCalls, timestamp);

    private static void AddInvalidator(
        List<TranscriptContextRow> rows, long? sequence, DateTime? timestamp, string? kind, bool clear, SessionCompactionFacts facts)
    {
        if (sequence is not long seq || rows.Any(r => r.Sequence == seq))
            return;
        var text = clear
            ? ClearText
            : kind == TranscriptKinds.CompactBoundary && IsAuto(facts, seq) ? AutoText : null;
        rows.Add(new TranscriptContextRow(seq, kind ?? string.Empty, text, null, null, null, null, null, Timestamp: timestamp));
    }

    private static void AddAuto(List<TranscriptContextRow> rows, long? sequence, DateTime? timestamp)
    {
        if (sequence is not long seq || rows.Any(r => r.Sequence == seq))
            return;
        rows.Add(new TranscriptContextRow(seq, TranscriptKinds.CompactBoundary, AutoText, null, null, null, null, null, Timestamp: timestamp));
    }

    private static bool IsAuto(SessionCompactionFacts facts, long sequence) =>
        facts.AutoBySequence == sequence || facts.AutoByTimeSequence == sequence;
}
