using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2878. A session that was deaf for days starts again. Without this, its first flush types every note that waited,
/// one after another. Here Antiphon's own notes that were withheld before this start, and were older than
/// <c>Delegation:FoldWithheldNotesAfterHours</c> at it, are canceled the way a prune cancels them, and one line says how
/// many there were and how to read them. What a prune keeps unless it is named is typed as before.
/// </summary>
public sealed partial class SessionMessageQueueService
{
    private const int FoldLineTasks = 20;

    /// <summary>
    /// Runs in the flush, under the session's queue lock, before anything is chosen for typing. The record of the fold has an id
    /// made of the session and its generation, and is written in the same transaction under the session's row lock: another
    /// flush, another server or a server restart finds it and folds nothing more. The age counts from the start of the
    /// generation, so a note does not become old enough while the session works.
    /// </summary>
    /// <returns>What this flush may still type.</returns>
    internal async Task<List<SessionQueuedMessage>> FoldWithheldNotesAsync(
        ISessionMessageQueueStore store, Guid sessionId, List<SessionQueuedMessage> pending, DateTime generation, CancellationToken ct)
    {
        var hours = _delegationSettings.FoldWithheldNotesAfterHours;
        if (hours <= 0 || generation.Ticks <= TimeSpan.FromHours(hours).Ticks) return pending;
        var before = generation.AddHours(-hours);
        // The usual flush has no such note and asks the database nothing.
        if (!pending.Any(IsOldNote)) return pending;

        var added = new List<object>();
        try { return await store.WithinStatementTimeoutAsync(FoldAsync, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Nothing is typed from a fold that may or may not be written: the next flush reads what became of it.
            foreach (var entity in added) store.Detach(entity);
            _logger.LogWarning("The withheld notes of session {SessionId} wait for the next flush ({Failure})", sessionId, ex.GetType().Name);
            return pending.Where(m => !IsOldNote(m)).ToList();
        }

        bool IsOldNote(SessionQueuedMessage m) => m.CreatedAt <= before && m.DeliveryAttempts == 0 && m.RuntimeActionKey == null
            && PruneOrigins.Contains(m.Origin);

        async Task<List<SessionQueuedMessage>> FoldAsync()
        {
            await using var tx = await store.BeginAsync(ct);
            await store.SetLocalStatementTimeoutAsync(PruneStatementTimeoutText, ct);
            if (await store.LockSessionGenerationAsync(sessionId, ct) is not { } start || SessionGeneration.Normalize(start.StartedAt) != generation)
                return []; // It is gone, or started again meanwhile. The flush of that start folds.
            var now = MicrosecondNow();
            var waiting = await store.ListPruneRowsAsync(sessionId, ct);
            var recordId = FoldRecordId(sessionId, generation);
            var old = await store.FindAuditAsync(recordId, ct) is null
                ? waiting.Where(r => WhyKept(r, now, before, long.MaxValue, []) is null).ToList() : [];
            if (old.Count == 0 || !await WereWithheldAsync(store, sessionId, start, old, generation, ct))
                return StillWaiting(store, pending, waiting.Select(r => r.Id));

            var ids = old.Select(r => r.Id).ToList();
            var canceled = await store.CancelUntypedAsync(sessionId, ids, now, ct);
            // Another server took one meanwhile: undone, and counted again by the next flush.
            if (canceled != ids.Count) return pending.Where(m => !IsOldNote(m)).ToList();
            var tasks = old.Where(r => r.Origin == QueuedMessageOrigin.Delegation && r.SourceTaskId != null)
                .Select(r => r.SourceTaskId!.Value).Distinct().ToList();
            var unread = tasks.Count == 0 ? [] : await store.ListUnreadTasksAsync(tasks, now, ct);
            var line = new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = sessionId, Origin = QueuedMessageOrigin.System, Status = QueuedMessageStatus.Pending,
                Sequence = await store.NextQueueSequenceAsync(sessionId, ct), CreatedAt = now, Body = FoldLine(sessionId, old, unread, generation, hours),
            };
            added.Add(line);
            added.Add(PruneRecord(recordId, sessionId, now, canceled, "Antiphon",
                $"older than {hours} hours when the session was started again at {generation:O}"));
            foreach (var entity in added) store.Add(entity);
            await store.SaveAsync(ct);
            await tx.CommitAsync(ct);
            _logger.LogInformation("Folded {Count} withheld notes of session {SessionId} into one line", canceled, sessionId);
            return [.. StillWaiting(store, pending, waiting.Select(r => r.Id).Except(ids)), line];
        }
    }

    /// <summary>
    /// A flush that is refused marks the notes. An idle deaf session has no flush, but the supervisor raised its alert.
    /// Either must be older than this generation: a runner that adopts the same process again starts none.
    /// </summary>
    private static async Task<bool> WereWithheldAsync(
        ISessionMessageQueueStore store, Guid sessionId, SessionStart start, List<PruneRow> old, DateTime generation, CancellationToken ct) =>
        // A note older than the conversation came with a move, which clears the marks.
        old.Any(r => r.FirstWithheldAt < generation || r.CreatedAt < start.CreatedAt)
        || await store.LastDeafAlertAsync(sessionId, start.StandingAgentId, generation, ct) is { } deaf && old.Any(r => r.CreatedAt <= deaf);

    /// <summary>The set-based cancellation went past the tracked rows, so those that no longer wait are forgotten.</summary>
    private static List<SessionQueuedMessage> StillWaiting(
        ISessionMessageQueueStore store, List<SessionQueuedMessage> pending, IEnumerable<Guid> waiting)
    {
        var ids = waiting.ToHashSet();
        foreach (var gone in pending.Where(m => !ids.Contains(m.Id))) store.Detach(gone);
        return pending.Where(m => ids.Contains(m.Id)).ToList();
    }

    private static Guid FoldRecordId(Guid sessionId, DateTime generation) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"queue-fold|{sessionId:N}|{generation.Ticks}")))[..16]);

    // The commands name the session: the line may be typed after a move to another conversation, and the notes stay here.
    private static string FoldLine(Guid sessionId, List<PruneRow> old, List<Guid> unread, DateTime generation, int hours)
    {
        var kinds = new (QueuedMessageOrigin Origin, string Name)[]
            { (QueuedMessageOrigin.Check, "check(s)"), (QueuedMessageOrigin.Delegation, "task note(s)"), (QueuedMessageOrigin.System, "system note(s)") };
        var counts = string.Join(", ", kinds.Select(k => (k.Name, Count: old.Count(r => r.Origin == k.Origin)))
            .Where(k => k.Count > 0).Select(k => $"{k.Count} {k.Name}"));
        var line = new StringBuilder(PruneRow.FoldLinePrefix).Append(CultureInfo.InvariantCulture,
            $"{old.Count} note(s) that waited since before this session was started again on {generation:yyyy-MM-dd HH:mm} UTC were not typed, because they were older than {hours} hours: {counts}. ");
        if (unread.Count == 0) line.Append("No unread task result is among them. ");
        else
        {
            line.Append(CultureInfo.InvariantCulture, $"{unread.Count} task(s) among them ended and nobody has read the result, newest first: ")
                .AppendJoin(", ", unread.Take(FoldLineTasks).Select(DelegationReportFormatter.Short));
            if (unread.Count > FoldLineTasks)
                line.Append(CultureInfo.InvariantCulture,
                    $" and {unread.Count - FoldLineTasks} more; all of them: scripts/antiphon delegate inbox --canceled --unread --session {sessionId:D}");
            line.Append(". One result: scripts/antiphon delegate status <id>. ");
        }
        return line.Append(CultureInfo.InvariantCulture,
            $"Every note that was not typed: scripts/antiphon delegate inbox --canceled --session {sessionId:D}.").ToString();
    }
}
