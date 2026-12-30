using System.Collections.Concurrent;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Singleton first-seen clock for the dispatcher's dead-session sweep (CARD-0021): when did each
/// open task FIRST look like its session had died?
///
/// <para>It lives outside <see cref="AgentTaskDispatcher"/> for the same reason
/// <see cref="SessionReAdoptionState"/> lives outside the reconciler — the dispatcher is scoped and
/// a fresh instance is built for every 5 s tick, so a map held there would restart the grace on
/// every pass and the sweep would never fire at all (a silent disarm, which is worse than none).
/// </para>
///
/// <para>In memory on purpose. The grace exists so a WRONG "Failed" row has time to be re-adopted
/// by reconciliation before a task is failed under it; a server restart just means the task is
/// observed afresh and waits the window again, which only ever delays a failure and never skips
/// one.</para>
/// </summary>
public sealed class DeadSessionFirstSeenState
{
    private readonly ConcurrentDictionary<Guid, (DateTime? Generation, long At)> _firstSeen = new();
    private readonly ConcurrentDictionary<string, long> _slowRunners = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, DeadSessionHold> _holds = new();
    private readonly ConcurrentDictionary<(Guid SessionId, bool Living, bool Records), DateTime?> _callerTold = new();

    /// <summary>
    /// Records the <see cref="TimeProvider"/> timestamp from the first sweep that saw this task
    /// dead and returns that stamp. A later call returns the same stamp and does not replace it, unless the session was
    /// started again meanwhile (CARD-2807): <paramref name="generation"/> is its StartedAt, or null without a row.
    /// </summary>
    public long Observe(Guid taskId, DateTime? generation, long timestamp) => _firstSeen.AddOrUpdate(
        taskId, (generation, timestamp), (_, seen) => seen.Generation == generation ? seen : (generation, timestamp)).At;

    /// <summary>
    /// CARD-2807: a task that was canceled or settled elsewhere is not in the sweep any more, so nothing would forget it.
    /// </summary>
    public void KeepOnly(IReadOnlySet<Guid> openTaskIds)
    {
        foreach (var taskId in _firstSeen.Keys.Concat(_holds.Keys).Where(id => !openTaskIds.Contains(id)))
            Forget(taskId);
    }

    /// <summary>
    /// Forget a task: it stopped looking dead (re-adopted, settled, canceled) or it has now been
    /// failed. Without this a session that recovered would keep the grace it had already burned and
    /// a later, unrelated death would be acted on instantly.
    /// </summary>
    public void Forget(Guid taskId)
    {
        _firstSeen.TryRemove(taskId, out _);
        _holds.TryRemove(taskId, out _);
    }

    /// <summary>
    /// CARD-2792. The task stays open for this reason, and its grace starts again. <see cref="DeadSessionHold.Since"/>
    /// stays with the first hold for the same reason, so it measures the whole wait. True when the hold is a new one.
    /// A new start of the session is a new wait. A caller that does not know the generation goes on with the hold.
    /// </summary>
    public bool Hold(Guid taskId, Guid sessionId, string runnerId, bool living, long timestamp, out DeadSessionHold hold,
        bool records = false, DateTime? generation = null)
    {
        _firstSeen.TryRemove(taskId, out _);
        if (_holds.TryGetValue(taskId, out var before)
            && before.SessionId == sessionId && before.RunnerId == runnerId && before.Living == living && before.Records == records
            && (generation is null || before.Generation is null || before.Generation == generation))
        {
            _holds[taskId] = hold = before with { Generation = generation ?? before.Generation };
            return false;
        }

        _holds[taskId] = hold = new(sessionId, runnerId, living, timestamp, records, generation);
        return true;
    }

    /// <summary>The task is looked at again one grace later. A hold and its start stay.</summary>
    public void RestartGrace(Guid taskId) => _firstSeen.TryRemove(taskId, out _);

    public DeadSessionHold? HoldOf(Guid taskId) => _holds.GetValueOrDefault(taskId);

    public void EndHold(Guid taskId) => _holds.TryRemove(taskId, out _);

    /// <summary>Is this task currently being timed? (Diagnostics and tests.)</summary>
    public bool IsTracking(Guid taskId) => _firstSeen.ContainsKey(taskId);

    /// <summary>CARD-2792. When this runner last let the time limit of a question pass, or null.</summary>
    public long? SlowSince(string runnerId) => _slowRunners.TryGetValue(runnerId, out var at) ? at : null;

    public void MarkSlow(string runnerId, long timestamp) => _slowRunners[runnerId] = timestamp;

    /// <summary>
    /// CARD-2792. The caller hears of each reason once per start of the session (CARD-2814). A later different note for
    /// the same start is its own reason and is sent once (CARD-2890). A server restart repeats the note. Without a
    /// session row the start is not known, and then a note for any start counts.
    /// <see cref="KeepOnly"/> leaves these entries: it cannot tell a task that ended from one that is Blocked for a moment.
    /// </summary>
    public bool CallerTold(Guid sessionId, bool living, DateTime? generation, bool records = false) =>
        _callerTold.TryGetValue((sessionId, living, records), out var told) && (generation is null || told == generation);

    public void MarkCallerTold(Guid sessionId, bool living, DateTime? generation, bool records = false) =>
        _callerTold[(sessionId, living, records)] = generation;
}

/// <summary>
/// CARD-2792. Why a task with a dead session row is not failed: its runner still runs the process
/// (<paramref name="Living"/>), does not answer, or reported the end but not the last records (<paramref name="Records"/>,
/// CARD-2796). <paramref name="Since"/> is a <see cref="TimeProvider"/> timestamp.
/// </summary>
public sealed record DeadSessionHold(
    Guid SessionId, string RunnerId, bool Living, long Since, bool Records = false, DateTime? Generation = null)
{
    /// <summary>For the caller's note and the attention row.</summary>
    public string Why => Records ? $"runner '{RunnerId}' has not delivered the last records of the session"
        : Living ? $"runner '{RunnerId}' still runs its process"
        : RunnerId == PhoneHomeProtocol.LocalRunnerId ? "the local runner does not answer"
        : $"runner '{RunnerId}' does not answer";
}
