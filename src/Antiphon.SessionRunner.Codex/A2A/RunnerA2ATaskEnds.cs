using System.Text.Json;
using System.Threading.Channels;
using A2A;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// Records how a task ended. The SDK saves what it reads from the event queue, but when the client of a blocking send
/// leaves, or that of a return-immediately send before it got its task, the SDK gives up the run and drops what is still in
/// the queue (CARD-2863). An event that the queue took is therefore not yet saved.
/// </summary>
public sealed class RunnerA2ATaskEnds(ITaskStore store, ChannelEventNotifier notifier, TimeProvider clock,
    ILogger<RunnerA2ATaskEnds> log)
{
    private static readonly TimeSpan SavedPoll = TimeSpan.FromMilliseconds(10);

    public StreamResponse Status(RequestContext context, TaskState state, Message? message = null,
        Dictionary<string, JsonElement>? metadata = null) => new()
    {
        StatusUpdate = new TaskStatusUpdateEvent
        {
            TaskId = context.TaskId,
            ContextId = context.ContextId,
            Status = new A2A.TaskStatus { State = state, Timestamp = clock.GetUtcNow(), Message = message },
            Metadata = metadata,
        },
    };

    internal async Task FailAsync(RequestContext context, AgentEventQueue eventQueue, Exception exception,
        CancellationToken cancellationToken)
    {
        var exceptionType = exception.GetType().Name;
        var detail = exception.Message;
        var stack = exception.StackTrace;
        foreach (var part in context.Message.Parts ?? [])
        {
            if (part?.Text is not { Length: > 0 } text) continue;
            detail = detail.Replace(text, "[redacted]", StringComparison.Ordinal);
            stack = stack?.Replace(text, "[redacted]", StringComparison.Ordinal);
        }
        log.LogWarning("A2A task {TaskId}: unexpected turn exception {ExceptionType}: {ExceptionMessage}\n{ExceptionStack}",
            context.TaskId, exceptionType, detail, stack);
        var end = await WriteAsync(eventQueue,
            Status(context, TaskState.Failed, HeadlessA2AAgent.AgentText($"An unexpected {exceptionType} interrupted the A2A turn.")));
        await SaveAsync(context, end, cancellationToken);
    }

    /// <summary>Hands the task's last events, the final state at the end, to the SDK. Follow it with <see cref="SaveAsync"/>.</summary>
    public async Task<IReadOnlyList<StreamResponse>> WriteAsync(AgentEventQueue eventQueue, params IReadOnlyList<StreamResponse> events)
    {
        try
        {
            foreach (var item in events) await eventQueue.WriteAsync(item, CancellationToken.None);
        }
        catch (ChannelClosedException) { } // The SDK gave up the run.
        eventQueue.Complete();
        return events;
    }

    /// <summary>
    /// Waits until the SDK has saved the final state, and saves it itself once the run is cancelled. Call it after the
    /// context and the turn slot are free: a client that sees the final state may send the next message at once.
    /// </summary>
    public async Task SaveAsync(RequestContext context, IReadOnlyList<StreamResponse> events, CancellationToken run)
    {
        // The SDK never gives up a streaming run; it reads the queue to the end without the client.
        if (context.StreamingResponse) return;
        try
        {
            while (await store.GetTaskAsync(context.TaskId, run) is not { } saved || !saved.Status.State.IsTerminal())
                await Task.Delay(SavedPoll, clock, run);
            return;
        }
        catch (OperationCanceledException) { }

        // The SDK saves under the same lock and leaves a final state alone, so neither side can undo the other's. It may
        // still be about to save the task's first event, so a missing task gets its final state too.
        using var taskLock = await notifier.AcquireTaskLockAsync(context.TaskId, CancellationToken.None);
        var task = await store.GetTaskAsync(context.TaskId, CancellationToken.None) ?? new AgentTask
        {
            Id = context.TaskId,
            ContextId = context.ContextId,
            Status = new A2A.TaskStatus { State = TaskState.Submitted, Timestamp = clock.GetUtcNow() },
        };
        if (task.Status.State.IsTerminal()) return;
        var missing = events.Where(item => !IsSaved(task, item)).ToList();
        await store.SaveTaskAsync(context.TaskId, missing.Aggregate(task, (current, item) => TaskProjection.Apply(current, item)!),
            CancellationToken.None);
        foreach (var item in missing) notifier.Notify(context.TaskId, item);
        log.LogInformation("A2A task {TaskId}: recorded {State} after its client had gone", context.TaskId,
            events[^1].StatusUpdate!.Status.State);
    }

    /// <summary>True for an artifact or a status message that the task already holds.</summary>
    private static bool IsSaved(AgentTask task, StreamResponse item) =>
        item.ArtifactUpdate is { } artifact
            ? task.Artifacts?.Any(saved => saved.ArtifactId == artifact.Artifact.ArtifactId) == true
            : item.StatusUpdate?.Status.Message is { } message
              && (task.History ?? []).Append(task.Status.Message).Any(saved => saved?.MessageId == message.MessageId);
}
