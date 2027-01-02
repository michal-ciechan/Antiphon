using System.Collections.Immutable;
using System.Data;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The prompts a turn of THIS task could have answered, in sequence order. Shared by settlement
/// (<c>AgentTaskReplyService</c>) and the delivery watchdog
/// (<c>AgentTaskDispatcher.FailNeverStartedAsync</c>) so the two cannot disagree on what counts as
/// "this task started". CARD-0077: a reused session inherits the previous task's transcript, so
/// "any entry at all" is not the same question as "a real prompt landed after this dispatch".
///
/// <para><b>Bounded at the task's dispatch.</b> A warm-pool delegate's session outlives its tasks,
/// so the newest TurnEnd on it stays the PREVIOUS task's until this one ends a turn of its own.
/// A prompt written before this task was dispatched cannot be its brief.</para>
///
/// <para><b>A drained composer-queue command is a prompt too</b> (CARD-0135). Claude Code writes a
/// body accepted while the TUI was busy as an <c>attachment</c>/<c>queued_command</c>, which
/// normalizes to <see cref="TranscriptKinds.QueuedUserPrompt"/> — there is no accompanying
/// <c>user</c> record. Counting only <see cref="TranscriptKinds.UserPrompt"/> made the watchdog
/// fail a task whose brief had arrived and been worked on, and made settlement walk past the
/// queued row onto someone else's answer. Both consumers read this type, so both kinds move
/// together; a watchdog-only widening would convert the 10-minute false kill into a silent strand
/// whose report is discarded at the role deadline.</para>
///
/// <para><b>The enqueue clock is the right clock for the bound.</b> <c>QueuedUserPrompt</c>
/// carries the attachment's timestamp, which is when the body was typed, not when it drained. A
/// body typed before this task was dispatched cannot be its brief, however late it drains, so
/// <c>Timestamp &gt; dispatchedAt</c> is the same question it is for a typed row. CARD-0132 S2.4
/// kept this kind inert for working/idle because those rules rank one record against another
/// record's timestamp and the enqueue clock is earlier than records that precede it in file order.
/// This type never does that: it orders by <c>Sequence</c> (drain order) and uses
/// <c>Timestamp</c> only as a lower bound against <c>dispatchedAt</c>, an external clock. The
/// working/idle lockstep does not consume this type and must not start.</para>
///
/// <para><b>Compaction's own records are not prompts.</b> Between the <c>/compact</c> and the brief
/// a manual compaction writes USER records that nobody typed as a prompt: the
/// <c>&lt;command-name&gt;</c> wrapper, the <c>&lt;local-command-stdout&gt;</c> result, the
/// synthetic continuation prompt, and on older versions the raw echo (CARD-0041). Skipping
/// them is what lets settlement walk back to the brief, and what lets the watchdog see a reuse
/// dispatch whose brief never arrived.</para>
///
/// <para><see cref="Domain.Entities.TranscriptEntry.Timestamp"/> is the clock, not <c>CreatedAt</c>:
/// stored sequences are ARRIVAL-ordered and a backfill re-persists old records long after the fact
/// (2026-08-08), while the record's own timestamp survives reordering. An entry with no timestamp
/// cannot be placed in time and is KEPT rather than dropped — the conservative direction is to let
/// the marker gate (settlement) or "started" (watchdog) judge it.</para>
///
/// <para><b>A background subagent's notification is not a prompt either</b> (CARD-0046 slice 4).
/// Settlement keeps those separately because the launches they answer are what it waits for; the
/// watchdog treats them as housekeeping, same as the other three, because nobody typed them as
/// this task's brief.</para>
/// </summary>
internal static class TranscriptPromptSpan
{
    /// <summary>A candidate turn-opening prompt: everything the walk-back needs to judge one.</summary>
    internal sealed record PromptRow(long Sequence, string? Text, DateTime? Timestamp, string Kind);

    /// <param name="TurnPrompts">
    /// Typed or queued prompt records a turn could actually be answering, in sequence order.
    /// Time-filtered and housekeeping-filtered, including the provider allowlist (CARD-0714).
    /// </param>
    /// <param name="Notifications">
    /// The background-subagent notifications among the time-filtered rows — skipped as turn
    /// prompts, kept because they are what proves a launch came back (CARD-0046 slice 4).
    /// </param>
    /// <param name="RawPrompts">
    /// Every typed or queued prompt row, including housekeeping and prompts whose native
    /// timestamp is at or before dispatch. Settlement uses these as delimiters and as the
    /// pre-dispatch candidate the time check then rejects. Existing consumers keep reading
    /// <see cref="TurnPrompts"/>.
    /// </param>
    internal sealed record Result(
        IReadOnlyList<PromptRow> TurnPrompts,
        IReadOnlyList<PromptRow> Notifications,
        IReadOnlyList<PromptRow> RawPrompts,
        Exemptions Exempt)
    {
        public bool HasMarker(string marker) =>
            TurnPrompts.Any(p => p.Text?.Contains(marker, StringComparison.Ordinal) == true);
    }

    /// <summary>
    /// What the allowlist needs to judge <see cref="Result.RawPrompts"/>. Each part is read only when one of those prompts
    /// has the shape it is asked for; without such a prompt the answer cannot change any verdict.
    /// </summary>
    internal sealed record Exemptions(AgentKind SessionKind, IReadOnlySet<Guid> RulesIds)
    {
        internal static async Task<Exemptions> LoadAsync(
            ITranscriptPromptSpanStore store, Guid sessionId, IReadOnlyList<PromptRow> prompts, CancellationToken ct) => new(
            prompts.Any(p => TaskReportHousekeeping.DependsOnProvider(p.Text))
                ? await store.FindSessionKindAsync(sessionId, ct) ?? AgentKind.Raw
                : AgentKind.Raw,
            prompts.Any(p => TaskReportHousekeeping.TryReadRulesMessageId(p.Text) is not null)
                ? (await store.ListRulesIdsAsync(sessionId, ct)).ToHashSet()
                : new HashSet<Guid>());
    }

    internal static Task<Result> LoadAsync(
        ITranscriptPromptSpanStore store, IUnitOfWork work, Guid sessionId, DateTime? dispatchedAt, CancellationToken ct) =>
        LoadAsync(store, work, sessionId, dispatchedAt, PromptCache.Shared, ct);

    internal static async Task<Result> LoadAsync(
        ITranscriptPromptSpanStore store, IUnitOfWork work, Guid sessionId, DateTime? dispatchedAt, PromptCache cache, CancellationToken ct)
    {
        var rows = await LoadPromptRowsAsync(store, work, sessionId, cache, ct);

        var inWindow = rows
            .Where(r => dispatchedAt == null || r.Timestamp == null || r.Timestamp > dispatchedAt)
            .ToList();

        // The wrappers are the PROOF that a raw "/compact …" line was a command rather than a
        // prompt that happens to start with a slash — so the names come out of the span itself.
        var invoked = inWindow
            .Select(r => TranscriptKinds.TryReadLocalCommandName(TranscriptKinds.UserPrompt, r.Text))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        var exempt = await Exemptions.LoadAsync(store, sessionId, rows, ct);

        return new Result(
            inWindow.Where(r => !IsHousekeepingPrompt(r.Text, invoked)
                && !TaskReportHousekeeping.IsAllowlistedPrompt(exempt.SessionKind, r.Text, exempt.RulesIds)).ToList(),
            inWindow.Where(r => TranscriptKinds.IsTaskNotificationPrompt(TranscriptKinds.UserPrompt, r.Text))
                .ToList(),
            rows,
            exempt);
    }

    // CARD-1969 S2 (docs/superpowers/plans/2026-11-17-card-1969-prompt-span-plan.md §3). The
    // unfiltered prompt rows are cached per (database, session) with their ids. The stored stamp
    // is DERIVED from the stored rows, never read by a second statement, so a cached list and its
    // stamp always describe one snapshot. A hit is one statement (the live stamp) and reads no
    // prompt text. A miss proves the cached prefix and reads only the tail, both inside one
    // REPEATABLE READ snapshot; when the proof fails it is today's full read in that snapshot.
    // LoadAsync still filters the complete list in C#, so nothing downstream sees a partial span.
    // Accepted hole (plan D-4): an in-place update of a stored prompt row's Text, Timestamp, or a
    // UserPrompt/QueuedUserPrompt Kind swap does not move the stamp. No production writer does
    // that (docs/session-runtime-invariants.md, Prompt-span cache).
    private static async Task<IReadOnlyList<PromptRow>> LoadPromptRowsAsync(
        ITranscriptPromptSpanStore store, IUnitOfWork work, Guid sessionId, PromptCache cache, CancellationToken ct)
    {
        // An ambient transaction: no nested transaction, and no entry published from its snapshot.
        if (work.InTransaction || store.CacheIdentity is not { } identity)
        {
            cache.NoteBypass();
            return (await ReadRowsAsync(store, sessionId, after: null, ct)).Rows;
        }

        var key = new PromptCache.Key(identity, sessionId);
        var cached = cache.Lookup(key);
        if (cached is null)
        {
            // Cold: one statement is one snapshot, and the stamp is derived from its rows.
            cache.NoteCold();
            var cold = await ReadRowsAsync(store, sessionId, after: null, ct);
            cache.Store(key, cold);
            return cold.Rows;
        }

        if ((await store.ReadStampAsync(sessionId, anchor: null, ct)).Stamp == cached.Stamp)
        {
            cache.NoteHit();
            return cached.Rows;
        }

        TailRead fresh;
        await using (var tx = await work.BeginAsync(ct, IsolationLevel.RepeatableRead, joinExisting: false))
        {
            fresh = await ReadTailOrAllAsync(store, sessionId, cached, ct);
            await tx.CommitAsync(ct);
        }

        if (fresh.Tail) cache.NoteTail();
        else cache.NoteFullAfterProof();
        cache.Store(key, fresh.Entry);
        return fresh.Entry.Rows;
    }

    private readonly record struct TailRead(PromptCache.Entry Entry, bool Tail);

    /// <summary>
    /// Inside the miss transaction. The tail is taken only when the proof, read in THIS snapshot
    /// (not the stamp that missed before the transaction), shows the cached rows are still the
    /// prompt rows at or below the cached anchor; otherwise the full projection, same snapshot.
    /// </summary>
    private static async Task<TailRead> ReadTailOrAllAsync(
        ITranscriptPromptSpanStore store, Guid sessionId, PromptCache.Entry cached, CancellationToken ct)
    {
        if (cached.Stamp.MaxSequence is long anchor)
        {
            var proof = await store.ReadStampAsync(sessionId, anchor, ct);
            if (proof.Stamp.FirstId == cached.Stamp.FirstId
                && proof.PrefixCount == cached.Stamp.Count
                && proof.AnchorId == cached.Stamp.TopId
                && proof.Stamp.MaxSequence > anchor)
            {
                var tail = await ReadRowsAsync(store, sessionId, anchor, ct);
                if (tail.Rows.Length > 0
                    && tail.Rows.Length == proof.Stamp.Count - cached.Stamp.Count
                    && tail.Ids[^1] == proof.Stamp.TopId)
                    return new TailRead(cached.Append(tail), true);
            }
        }

        return new TailRead(await ReadRowsAsync(store, sessionId, after: null, ct), false);
    }

    private static async Task<PromptCache.Entry> ReadRowsAsync(
        ITranscriptPromptSpanStore store, Guid sessionId, long? after, CancellationToken ct)
    {
        var read = await store.ReadRowsAsync(sessionId, after, ct);
        var rows = ImmutableArray.CreateBuilder<PromptRow>(read.Count);
        var ids = ImmutableArray.CreateBuilder<Guid>(read.Count);
        foreach (var row in read)
        {
            rows.Add(new PromptRow(row.Sequence, row.Text, row.Timestamp, row.Kind));
            ids.Add(row.Id);
        }

        return PromptCache.Entry.Derive(rows.MoveToImmutable(), ids.MoveToImmutable());
    }

    /// <summary>
    /// True when this session has at least one typed or queued prompt after
    /// <paramref name="dispatchedAt"/> that a turn could actually be answering. Degenerates to
    /// "any real prompt at all" on a fresh session (no inherited history, so the span is the
    /// whole transcript).
    /// </summary>
    internal static async Task<bool> HasTurnPromptSinceAsync(
        ITranscriptPromptSpanStore store, IUnitOfWork work, Guid sessionId, DateTime? dispatchedAt, CancellationToken ct) =>
        (await LoadAsync(store, work, sessionId, dispatchedAt, ct)).TurnPrompts.Count > 0;

    /// <summary>A real typed or queued prompt supersedes an older API-error boundary.</summary>
    internal static async Task<bool> HasTurnPromptAfterAsync(
        ITranscriptPromptSpanStore store, IUnitOfWork work, Guid sessionId, long afterSequence, CancellationToken ct) =>
        (await LoadAsync(store, work, sessionId, dispatchedAt: null, ct)).TurnPrompts
            .Any(p => p.Sequence > afterSequence);

    /// <summary>
    /// CARD-2582: true when the span holds a typed <see cref="TranscriptKinds.UserPrompt"/> whose
    /// text contains the whole of <paramref name="typedBody"/>. That is the transcript-confirmed
    /// delivery verdict for a queue row, and it outranks the row's own status.
    /// </summary>
    internal static bool HasCompleteReceipt(Result span, string? typedBody) =>
        PromptSubmissionMatch.RequiresTextMatch(typedBody)
        && span.TurnPrompts.Any(row => row.Kind == TranscriptKinds.UserPrompt
            && PromptSubmissionMatch.IsCompleteIn(typedBody, row.Text));

    /// <summary>
    /// A prompt record that no one typed as a prompt. SETTLEMENT AND the delivery watchdog
    /// (CARD-0077) — both ask whether a real prompt exists, not whether the session is working.
    /// Working/idle rules must not consume <see cref="TranscriptKinds.IsRawLocalCommandEcho"/>;
    /// this helper is not a working/idle rule.
    ///
    /// <para>The span has already decided the row is a prompt by kind
    /// (<see cref="TranscriptKinds.UserPrompt"/> or <see cref="TranscriptKinds.QueuedUserPrompt"/>).
    /// The helpers below all hard-gate <c>kind == UserPrompt</c>, so the literal passed here is a
    /// question about <b>text shape</b>, not a second kind filter. Passing the row's own kind
    /// would push <c>QueuedUserPrompt</c> into those helpers' public contract, which the
    /// working/idle implementations also read — the leak CARD-0132 S2.4 forbids.</para>
    /// </summary>
    internal static bool IsHousekeepingPrompt(string? text, IReadOnlyCollection<string> invokedCommands) =>
        TranscriptKinds.IsLocalCommandRecord(TranscriptKinds.UserPrompt, text)
        || TranscriptKinds.IsCompactionContinuationPrompt(TranscriptKinds.UserPrompt, text)
        || TranscriptKinds.IsRawLocalCommandEcho(TranscriptKinds.UserPrompt, text, invokedCommands)
        || TranscriptKinds.IsTaskNotificationPrompt(TranscriptKinds.UserPrompt, text);

    /// <summary>
    /// CARD-1969 S2: process-local prompt rows per (connection string, session). One lock guards
    /// the map, the LRU list, the last-used times and the character total. Entries are immutable
    /// and replaced whole (last writer wins: every entry's stamp is derived from its own rows). No
    /// I/O, no await and no row-proportional allocation runs under the lock. The connection string
    /// is held in memory only; it is never logged or returned.
    ///
    /// <para>Bounds are chosen, not measured (UNOBSERVED; plan D-7, M-7): 256 entries, 4,000,000
    /// characters per entry, 32,000,000 in total, and 120 s idle. A list over the per-entry
    /// ceiling is returned and not stored. Eviction, idle expiry and the ceiling all leave the next
    /// call on today's full read. The idle expiry is what clears a session whose last open task
    /// ended (nothing reloads it); a reload, rebase or delete is a stamp change that replaces the
    /// entry whole. Not a setting.</para>
    /// </summary>
    internal sealed class PromptCache
    {
        /// <summary>Characters charged per row for the row object, its Kind and its id (a stand-in, UNOBSERVED).</summary>
        private const long RowOverheadChars = 48;

        internal static PromptCache Shared { get; } = new(
            256, 4_000_000, 32_000_000, TimeSpan.FromSeconds(120), () => Environment.TickCount64);

        private readonly object _gate = new();
        private readonly Dictionary<Key, LinkedListNode<Slot>> _slots = new();
        private readonly LinkedList<Slot> _lru = new(); // most recently used first
        private readonly int _maxEntries;
        private readonly long _maxEntryChars;
        private readonly long _maxTotalChars;
        private readonly long _idleMs;
        private readonly Func<long> _nowMs;
        private long _chars;
        private long _bypass;
        private long _cold;
        private long _hit;
        private long _tail;
        private long _fullAfterProof;
        private long _tooLarge;

        internal void NoteBypass() => Interlocked.Increment(ref _bypass);
        internal void NoteCold() => Interlocked.Increment(ref _cold);
        internal void NoteHit() => Interlocked.Increment(ref _hit);
        internal void NoteTail() => Interlocked.Increment(ref _tail);
        internal void NoteFullAfterProof() => Interlocked.Increment(ref _fullAfterProof);

        internal readonly record struct Outcomes(
            long Bypass, long Cold, long Hit, long Tail, long FullAfterProof, long TooLargeToStore);

        internal Outcomes ReadOutcomes() => new(
            Interlocked.Read(ref _bypass), Interlocked.Read(ref _cold), Interlocked.Read(ref _hit),
            Interlocked.Read(ref _tail), Interlocked.Read(ref _fullAfterProof), Interlocked.Read(ref _tooLarge));

        internal PromptCache(
            int maxEntries, long maxEntryChars, long maxTotalChars, TimeSpan idle, Func<long> nowMs)
        {
            _maxEntries = maxEntries;
            _maxEntryChars = maxEntryChars;
            _maxTotalChars = maxTotalChars;
            _idleMs = (long)idle.TotalMilliseconds;
            _nowMs = nowMs;
        }

        internal readonly record struct Key(object Identity, Guid SessionId);

        /// <summary>One session's prompt rows in sequence order, their ids, and the stamp derived from them.</summary>
        internal sealed record Entry(PromptSpanStamp Stamp, ImmutableArray<PromptRow> Rows, ImmutableArray<Guid> Ids, long Chars)
        {
            internal static Entry Derive(ImmutableArray<PromptRow> rows, ImmutableArray<Guid> ids)
            {
                var chars = 0L;
                foreach (var row in rows)
                    chars += (row.Text?.Length ?? 0) + RowOverheadChars;
                var stamp = rows.IsEmpty ? default : new PromptSpanStamp(rows.Length, ids[0], rows[^1].Sequence, ids[^1]);
                return new Entry(stamp, rows, ids, chars);
            }

            internal Entry Append(Entry tail) => Derive(Rows.AddRange(tail.Rows), Ids.AddRange(tail.Ids));
        }

        private sealed class Slot(Key key, Entry entry, long lastUsedMs)
        {
            public Key Key { get; } = key;
            public Entry Entry { get; } = entry;
            public long LastUsedMs { get; set; } = lastUsedMs;
        }

        internal Entry? Lookup(Key key)
        {
            lock (_gate)
            {
                var now = _nowMs();
                ExpireIdle(now);
                if (!_slots.TryGetValue(key, out var node))
                    return null;
                node.Value.LastUsedMs = now;
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Entry;
            }
        }

        internal void Store(Key key, Entry entry)
        {
            lock (_gate)
            {
                var now = _nowMs();
                ExpireIdle(now);
                if (_slots.TryGetValue(key, out var previous))
                    Remove(previous);
                if (entry.Chars > _maxEntryChars)
                {
                    Interlocked.Increment(ref _tooLarge);
                    return;
                }
                _slots[key] = _lru.AddFirst(new Slot(key, entry, now));
                _chars += entry.Chars;
                while (_lru.Last is { } oldest && (_slots.Count > _maxEntries || _chars > _maxTotalChars))
                    Remove(oldest);
            }
        }

        internal void Forget(ITranscriptPromptSpanStore store, Guid sessionId)
        {
            if (store.CacheIdentity is not { } identity)
                return;
            lock (_gate)
            {
                if (_slots.TryGetValue(new Key(identity, sessionId), out var node))
                    Remove(node);
            }
        }

        internal (int Entries, long Chars) Snapshot()
        {
            lock (_gate)
                return (_slots.Count, _chars);
        }

        private void ExpireIdle(long now)
        {
            while (_lru.Last is { } oldest && now - oldest.Value.LastUsedMs > _idleMs)
                Remove(oldest);
        }

        private void Remove(LinkedListNode<Slot> node)
        {
            _lru.Remove(node);
            _slots.Remove(node.Value.Key);
            _chars -= node.Value.Entry.Chars;
        }
    }
}
