using System.Text.Json;
using System.Threading.Channels;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

// One writer per server. No tracked entities, operation tokens or leased services
// cross the handoff. TryWrite never waits for space or runs a consumer inline.
public sealed class TaskTimingObserver : IAsyncDisposable
{
    private sealed record Observation(TimingOwner? Owner, TaskPhase[] Events, Guid? Settlement = null,
        TaskCompletionSource? Barrier = null);
    private readonly Channel<Observation> _channel;
    private readonly TimeProvider _clock;
    private readonly TaskTimingLoss _loss;
    private readonly Task _worker;

    internal TaskTimingObserver(TaskTimingStore store, TaskTimingEvidence evidence, TimeProvider clock, int capacity = 128)
        : this(null, evidence, clock, store.Loss, store, capacity) { }

    public TaskTimingObserver(IServiceScopeFactory scopes, TaskTimingEvidence evidence, TimeProvider clock, TaskTimingLoss loss)
        : this(scopes, evidence, clock, loss, null, 128) { }

    private TaskTimingObserver(IServiceScopeFactory? scopes, TaskTimingEvidence evidence, TimeProvider clock,
        TaskTimingLoss loss, TaskTimingStore? fixture, int capacity)
    {
        _channel = Channel.CreateBounded<Observation>(new BoundedChannelOptions(capacity)
            { SingleReader = true, AllowSynchronousContinuations = false });
        _clock = clock;
        _loss = loss;
        _worker = RunAsync(scopes, evidence, fixture);
    }

    internal readonly record struct Mark(DateTimeOffset Utc, long Tick);
    internal Mark Start() => new(_clock.GetUtcNow(), _clock.GetTimestamp());

    private static TimingOwner Snapshot(AgentTask task) =>
        new(task.Id, task.ProjectId, task.AgentSessionId, task.Attempt, task.CreatedAt,
            AgentTaskService.IsSettled(task.Status) ? task.CompletedAt : null);

    internal void Finish(AgentTask task, string phase, Mark start, string outcome)
    {
        var owner = Snapshot(task);
        var record = Event(owner.Id, phase, start.Utc, _clock.GetUtcNow(), _clock.GetElapsedTime(start.Tick).TotalSeconds, outcome);
        if (phase == "launch" && owner.Attempt == 1 && task.DispatchedAt is DateTime dispatched && dispatched >= task.CreatedAt)
            Submit(new(owner, [Event(task.Id, "queue", task.CreatedAt, dispatched, (dispatched - task.CreatedAt).TotalSeconds, "ok"),
                record with { Sequence = 2 }]));
        else Submit(new(owner, [record]));
    }

    private static Guid Milestone(Guid operation, string phase) =>
        new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{operation:N}/{phase}")).AsSpan(0, 16));

    internal void Landing(AgentTask task, AgentTaskLanding op, Guid terminalId)
    {
        List<TaskPhase> events = [];
        void Add(string name, DateTime? from, DateTime? to)
        {
            if (from != null && to >= from)
                events.Add(Event(task.Id, name, from.Value, to.Value, (to.Value - from.Value).TotalSeconds, "ok")
                    with { OperationId = op.Id, Sequence = events.Count + 1, EventId = name == "land-cleanup" ? terminalId : Milestone(op.Id, name) });
        }
        if (op.Mode != LandOperationMode.CleanupRetry)
        {
            Add("land-prepare", op.RebaseStartedAt, op.PreparedAt);
            Add("land-verify", op.VerificationStartedAt, op.VerifiedAt);
            Add("push-to-confirmation", op.PushStartedAt, op.RemoteConfirmedAt);
            Add("canonical-advance", op.CanonicalAdvanceStartedAt, op.CanonicalAdvancedAt);
        }
        Add("land-cleanup", op.CleanupStartedAt, op.CleanupCompletedAt);
        if (events.Count != 0) Submit(new(Snapshot(task), [..events]));
    }

    internal void Enqueued(AgentTaskLandNotification note, Mark start) =>
        Submit(new(null, [Event(note.TaskId, "caller-enqueue", start.Utc, _clock.GetUtcNow(),
            _clock.GetElapsedTime(start.Tick).TotalSeconds, "ok") with { OperationId = note.Id }], note.SourceEventId));

    internal void Receipt(AgentTaskLandNotification note)
    {
        if (note.State != LandNotificationState.Confirmed || note.ConfirmingPromptSequence == null
            || note.QueueMessageId == null || note.ConfirmedAt is not DateTime end || end < note.CreatedAt) return;
        Submit(new(null, [Event(note.TaskId, "caller-delivery", note.CreatedAt, end, (end - note.CreatedAt).TotalSeconds, "ok")
            with { OperationId = note.Id, EventId = note.Id }], note.SourceEventId));
    }

    private static TaskPhase Event(Guid task, string phase, DateTimeOffset from, DateTimeOffset to,
        double seconds, string outcome) => new(task, null, null, "server", null, 1,
            Guid.NewGuid(), phase, from, to, seconds, outcome, Runtime: Environment.Version.Major);

    private void Submit(Observation item)
    {
        if (!_channel.Writer.TryWrite(item)) _loss.Record(item.Events[0].TaskId);
    }

    private async Task RunAsync(IServiceScopeFactory? scopes, TaskTimingEvidence evidence, TaskTimingStore? fixture)
    {
        await foreach (var item in _channel.Reader.ReadAllAsync())
        {
            if (item.Barrier != null) { item.Barrier.TrySetResult(); continue; }
            var id = item.Events[0].TaskId;
            bool merging = false;
            try
            {
                using var budget = new ExecutionBudget(_clock.GetUtcNow().AddSeconds(2), _clock, CancellationToken.None);
                using var scope = scopes?.CreateScope();
                var store = fixture ?? scope!.ServiceProvider.GetRequiredService<TaskTimingStore>();
                var owner = item.Owner ?? await store.SettlementOwnerAsync(id, item.Settlement!.Value, budget.Token);
                var events = item.Events.Select(e => e with { AttemptId = owner.Session, Attempt = owner.Attempt }).ToArray();
                var bytes = System.Text.Encoding.UTF8.GetBytes(string.Concat(events.Select(e => JsonSerializer.Serialize(e, TaskPhase.Json) + "\n")));
                try { await evidence.WriteAsync(id, events[0].EventId, bytes, budget.Token); }
                catch (Exception) { /* The database remains usable without local diagnostics. */ }
                var batch = new TaskTimingBatch(TaskPhase.Digest(bytes), "server", events);
                merging = true;
                await store.MergeAsync(owner, batch, budget.Token);
            }
            catch (Exception)
            {
                // MergeAsync owns accounting once it accepts the batch.
                if (!merging) _loss.Record(id);
            }
        }
    }

    internal async Task FlushAsync(CancellationToken ct)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _channel.Writer.WriteAsync(new(null, [], Barrier: signal), ct);
        await signal.Task.WaitAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        await _worker;
    }
}
