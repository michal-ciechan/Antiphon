using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;

namespace Antiphon.Server.Application.Services;

// All hooks run outside the authoritative write. Observations use their own context and
// cancellation budget and cannot decide the outcome, trigger a retry or wake a caller.
public sealed class TaskTimingObserver(TaskTimingStore store, TaskTimingEvidence evidence, TimeProvider clock)
{
    internal readonly record struct Mark(DateTimeOffset Utc, long Tick);
    internal Mark Start() => new(clock.GetUtcNow(), clock.GetTimestamp());

    internal Task FinishAsync(AgentTask task, string phase, Mark start, string outcome, CancellationToken ct)
    {
        var end = clock.GetUtcNow();
        var owner = new TimingOwner(task.Id, task.ProjectId, task.AgentSessionId, task.Attempt, task.CreatedAt,
            AgentTaskService.IsSettled(task.Status) ? task.CompletedAt : null);
        var duration = clock.GetElapsedTime(start.Tick).TotalSeconds;
        var record = Event(owner, phase, start.Utc, end, duration, outcome);
        List<TaskPhase> events = [];
        if (phase == "launch" && owner.Attempt == 1 && task.DispatchedAt is DateTime dispatched && dispatched >= task.CreatedAt)
            events.Add(Event(owner, "queue", task.CreatedAt, dispatched, (dispatched - task.CreatedAt).TotalSeconds, "ok"));
        events.Add(record with { Sequence = events.Count + 1 });
        return PublishAsync(task.Id, owner, _ => [..events], ct);
    }

    internal Task LandingAsync(AgentTaskLanding op, CancellationToken ct) =>
        PublishAsync(op.TaskId, null, owner =>
        {
            List<TaskPhase> events = [];
            void Add(string name, DateTime? from, DateTime? to)
            {
                if (from != null && to >= from)
                    events.Add(Event(owner, name, from.Value, to.Value, (to.Value - from.Value).TotalSeconds, "ok")
                        with { OperationId = op.Id, Sequence = events.Count + 1 });
            }
            Add("land-prepare", op.RebaseStartedAt, op.PreparedAt);
            Add("land-verify", op.VerificationStartedAt, op.VerifiedAt);
            Add("push-to-confirmation", op.PushStartedAt, op.RemoteConfirmedAt);
            Add("canonical-advance", op.CanonicalAdvanceStartedAt, op.CanonicalAdvancedAt);
            Add("land-cleanup", op.CleanupStartedAt, op.CleanupCompletedAt);
            return [..events];
        }, ct);

    internal Task EnqueuedAsync(AgentTaskLandNotification note, Mark start, CancellationToken ct)
    {
        var end = clock.GetUtcNow();
        var seconds = clock.GetElapsedTime(start.Tick).TotalSeconds;
        return PublishAsync(note.TaskId, null, owner =>
            [Event(owner, "caller-enqueue", start.Utc, end, seconds, "ok") with { OperationId = note.Id }], ct);
    }

    internal Task ReceiptAsync(AgentTaskLandNotification note, CancellationToken ct)
    {
        if (note.State != LandNotificationState.Confirmed || note.ConfirmingPromptSequence == null
            || note.QueueMessageId == null || note.ConfirmedAt is not DateTime end || end < note.CreatedAt)
            return Task.CompletedTask;
        return PublishAsync(note.TaskId, null, owner =>
            [Event(owner, "caller-delivery", note.CreatedAt, end, (end - note.CreatedAt).TotalSeconds, "ok")
                with { OperationId = note.Id, EventId = note.Id }], ct);
    }

    private static TaskPhase Event(TimingOwner owner, string phase, DateTimeOffset from, DateTimeOffset to,
        double seconds, string outcome) => new(owner.Id, owner.Session, owner.Attempt, "server", null, 1,
            Guid.NewGuid(), phase, from, to, seconds, outcome, Runtime: Environment.Version.Major);

    private async Task PublishAsync(Guid id, TimingOwner? owner, Func<TimingOwner, TaskPhase[]> collect, CancellationToken ct)
    {
        try
        {
            using var budget = new ExecutionBudget(clock.GetUtcNow().AddSeconds(2), clock, ct);
            owner ??= await store.OwnerAsync(id, budget.Token);
            var events = collect(owner);
            if (events.Length == 0) return;
            var bytes = System.Text.Encoding.UTF8.GetBytes(string.Concat(events.Select(e => JsonSerializer.Serialize(e, TaskPhase.Json) + "\n")));
            try { await evidence.WriteAsync(id, events[0].EventId, bytes, budget.Token); }
            catch (Exception) { /* The database remains usable without local diagnostics. */ }
            await store.MergeAsync(owner, new(TaskPhase.Digest(bytes), "server", events), budget.Token);
        }
        catch (Exception) { /* Missing coverage never changes the task. */ }
    }
}
