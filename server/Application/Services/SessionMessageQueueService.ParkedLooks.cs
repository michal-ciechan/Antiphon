using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2837: the looks at the terminals of parked messages. All readers of the queue and of the attention list share them: a
/// session has one look at a time, which answers for all its parked messages, and its answer stands for a few seconds.
/// </summary>
public sealed partial class SessionMessageQueueService
{
    /// <summary>So many sessions at once have a look, however many readers there are. A look asks the runner one thing at a time.</summary>
    internal const int ParkedLooksAtOnce = 8;

    /// <summary>A look, and what one reader waits for, may take this long. A box is only empty after two looks half a second apart.</summary>
    internal static readonly TimeSpan ParkedLookLimit = TimeSpan.FromMilliseconds(1_500);

    /// <summary>For so long an answer stands. A change of the queue ends it earlier.</summary>
    internal static readonly TimeSpan ParkedLookShared = TimeSpan.FromSeconds(3);

    /// <summary>A terminal that did not answer is not asked again for so long, so a runner that is away costs one short wait.</summary>
    internal static readonly TimeSpan ParkedLookPause = TimeSpan.FromMinutes(1);

    private const int PromptsPerLook = 200;

    // It is also the lock of everything in it, except for Read, which only the one look of the session touches.
    private readonly Dictionary<Guid, ParkedSession> _parkedSessions = [];

    private sealed class ParkedSession
    {
        public Task<ParkedAnswers>? Look;
        public DateTime LastLook;
        public bool QueueChanged;
        /// <summary>For each message, how far the transcript was searched for it, and whether it was there.</summary>
        public Dictionary<Guid, (long To, bool Found)> Read = [];
    }

    private sealed record ParkedAnswers(IReadOnlyDictionary<Guid, SendNowState> States, DateTime At, bool Silent);

    /// <summary>
    /// The text of parked rows, and whether "Send now" works. Without a look, or without an answer in time, the text says only
    /// what the database shows.
    /// </summary>
    internal async Task<IReadOnlyDictionary<Guid, ParkedMessageView>> DescribeParkedAsync(
        IReadOnlyList<ParkedRow> rows, bool look, CancellationToken ct)
    {
        var views = rows.ToDictionary(row => row.Id, ParkedMessageText.Write);
        if (!look)
            return views;
        var open = rows.Where(row => row.Session == SessionStatus.Running && row.Verdict != DeliveryVerdict.ForbiddenBody)
            .GroupBy(row => row.SessionId).ToDictionary(g => g.Key, g => g.ToList());
        // Real time: this bounds what a reader waits for. It does not end the look, which other readers may wait for too.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ParkedLookLimit);
        while (open.Count > 0)
        {
            var looks = JoinLooks(open);
            if (looks.Count == 0)
                break;
            var inTime = true;
            try
            {
                await Task.WhenAll(looks.Select(l => l.Look)).WaitAsync(limit.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                inTime = false;
            }
            foreach (var (sessionId, answers, started) in looks.Where(l => l.Look.IsCompleted))
            {
                foreach (var row in open[sessionId])
                    if (answers.Result.States.TryGetValue(row.Id, out var state))
                        views[row.Id] = ParkedMessageText.Write(row.Verdict, state);
                // A look that began before this read can be older than the row or than the last change of the queue.
                if (started || Stands(sessionId, open[sessionId]))
                    open.Remove(sessionId);
            }
            if (!inTime)
                break;
        }
        return views;
    }

    /// <summary>For each session its running look or an answer that still stands. For the others new looks, the longest ago first.</summary>
    private List<(Guid SessionId, Task<ParkedAnswers> Look, bool Started)> JoinLooks(Dictionary<Guid, List<ParkedRow>> wanted)
    {
        lock (_parkedSessions)
        {
            var now = UtcNow();
            foreach (var (id, old) in _parkedSessions)
                if (old.Look is { IsCompleted: true } && now - old.LastLook > TimeSpan.FromHours(1))
                    _parkedSessions.Remove(id);
            var looks = new List<(Guid, Task<ParkedAnswers>, bool)>();
            var due = new List<(Guid Id, ParkedSession Session)>();
            foreach (var (id, rows) in wanted)
            {
                if (!_parkedSessions.TryGetValue(id, out var session))
                    _parkedSessions[id] = session = new();
                if (session.Look is { } last && (!last.IsCompleted || Stands(id, rows)))
                    looks.Add((id, last, false));
                else
                    due.Add((id, session));
            }
            var free = ParkedLooksAtOnce - _parkedSessions.Values.Count(s => s.Look is { IsCompleted: false });
            foreach (var (id, session) in due.OrderBy(d => d.Session.LastLook).Take(Math.Max(0, free)))
            {
                (session.LastLook, session.QueueChanged) = (now, false);
                session.Look = Task.Run(() => LookAtParkedAsync(id, session.Read));
                looks.Add((id, session.Look, true));
            }
            return looks;
        }
    }

    private bool Stands(Guid sessionId, List<ParkedRow> rows)
    {
        lock (_parkedSessions)
            return _parkedSessions.TryGetValue(sessionId, out var session) && session.Look is { IsCompleted: true, Result: var last }
                && (last.Silent ? UtcNow() - last.At < ParkedLookPause
                    : !session.QueueChanged && UtcNow() - last.At < ParkedLookShared && rows.All(row => last.States.ContainsKey(row.Id)));
    }

    // Who reads after this change of the queue gets a look that began after it.
    private void EndParkedAnswer(Guid sessionId)
    {
        lock (_parkedSessions)
            if (_parkedSessions.TryGetValue(sessionId, out var session))
                session.QueueChanged = true;
    }

    // It belongs to no reader, so it has a limit of its own and never fails.
    private async Task<ParkedAnswers> LookAtParkedAsync(Guid sessionId, Dictionary<Guid, (long To, bool Found)> read)
    {
        var states = new Dictionary<Guid, SendNowState>();
        var silent = false;
        try
        {
            using var limit = new CancellationTokenSource(ParkedLookLimit);
            var ct = limit.Token;
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            if (await store.FindSessionUntrackedAsync(sessionId, ct) is not { } session)
                return new(states, UtcNow(), false);
            var max = MaxAttempts;
            var rows = await store.ListTrackedForSessionAsync(sessionId,
                m => m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts >= max, orderBySequence: true, ct);
            foreach (var row in rows)
                states[row.Id] = SendNowState.Unknown;
            foreach (var id in await FindArrivedAsync(store, session, rows, read, ct))
                states[id] = SendNowState.Arrived;
            var look = LookOnce(sessionId);
            foreach (var row in rows.Where(row => states[row.Id] != SendNowState.Arrived
                         && row.DeliveryVerdict is not (DeliveryVerdict.Truncated or DeliveryVerdict.ForbiddenBody)))
            {
                states[row.Id] = (await AskSendNowAsync(store, session, row, ct, look)).State;
                silent |= states[row.Id] == SendNowState.Unknown;
            }
        }
        catch (Exception ex)
        {
            silent = true;
            _logger.LogDebug(ex, "No look at the terminal of session {SessionId} for its parked messages", sessionId);
        }
        return new(states, UtcNow(), silent);
    }

    /// <summary>
    /// The parked messages whose whole text is in the stored transcript as a prompt that came after the attempt. Nothing else
    /// asks for a parked row before "Send now". One question per look, and only for prompts that no earlier look has read.
    /// </summary>
    private static async Task<List<Guid>> FindArrivedAsync(ISessionMessageQueueStore store, AgentSession session,
        List<SessionQueuedMessage> rows, Dictionary<Guid, (long To, bool Found)> read, CancellationToken ct)
    {
        foreach (var id in read.Keys.Except(rows.Select(row => row.Id)).ToList())
            read.Remove(id);
        var search = new List<SessionQueuedMessage>();
        foreach (var row in rows)
        {
            if (row.LastDeliveryBaselineSequence is not { } floor || !PromptSubmissionMatch.RequiresTextMatch(row.Body)
                || IsCompactCommand(session.AgentKind, row.Body))
                continue;
            var (to, found) = read.GetValueOrDefault(row.Id);
            read[row.Id] = (Math.Max(to, floor), found);
            if (!found)
                search.Add(row);
        }
        if (search.Count > 0)
        {
            var prompts = await store.ListPromptsAfterAsync(session.Id, search.Min(row => read[row.Id].To), PromptsPerLook, ct);
            foreach (var row in search)
            {
                var to = read[row.Id].To;
                read[row.Id] = (Math.Max(to, prompts.Count > 0 ? prompts[^1].Sequence : to), prompts.Any(p => p.Sequence > to
                    && TranscriptConfirm.Classify(row.Body, p.Text, TranscriptKinds.UserPrompt, fullInline: true).Complete));
            }
        }
        return [.. read.Where(r => r.Value.Found).Select(r => r.Key)];
    }

    /// <summary>
    /// The screens of one look. All parked messages of the session are judged by the same two, so their number costs the runner
    /// nothing. A delivery never gets one: it reads the terminal itself each time.
    /// </summary>
    private sealed class TerminalLook(
        Func<CancellationToken, Task<AgentSessionLiveSnapshot?>> read, Func<CancellationToken, Task> settle)
    {
        private (AgentSessionLiveSnapshot? Screen, bool Read) _first, _second;

        public bool SessionAsked;
        public SendNowAnswer? SessionRefuses;

        public async Task<AgentSessionLiveSnapshot?> FirstAsync(CancellationToken ct)
        {
            if (!_first.Read)
                _first = (await read(ct), true);
            return _first.Screen;
        }

        public async Task<AgentSessionLiveSnapshot?> SecondAsync(CancellationToken ct)
        {
            if (!_second.Read)
            {
                await FirstAsync(ct);
                await settle(ct);
                _second = (await read(ct), true);
            }
            return _second.Screen;
        }
    }

    private TerminalLook LookOnce(Guid sessionId) => new(
        ct => _runtime.TryGetLiveSnapshotAsync(sessionId, ct),
        ct => Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(_verification.PostEvidenceSettleMs, 0, 3_000)), _timeProvider, ct));

    private async Task<List<QueuedMessageDto>> WithParkedTextAsync(ISessionMessageQueueStore store,
        List<QueuedMessageDto> messages, bool look, CancellationToken ct)
    {
        var parked = messages.Where(m => m.Parked).Select(m => m.Id).ToHashSet();
        if (parked.Count == 0)
            return messages;
        var views = await DescribeParkedAsync(await store.ListParkedRowsAsync(parked, ct), look, ct);
        return [.. messages.Select(m => m.Parked && views.TryGetValue(m.Id, out var view) ? m with { ParkedText = view.Text } : m)];
    }
}
