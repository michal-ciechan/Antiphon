using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using A2A;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>One agent the A2A endpoint routes tasks to (<see cref="RunnerA2AAgent"/>).</summary>
public interface IRunnerA2AAgent : IAgentHandler
{
    /// <summary>The <c>antiphon.agent</c> value that selects it: <c>grok</c>, <c>codex</c> or <c>claude</c>.</summary>
    string Name { get; }

    /// <summary>True while the agent holds this A2A context (it ran a turn there and has not evicted it).</summary>
    bool HasContext(string contextId);

    /// <summary>Stops the task's running turn and waits until it recorded Canceled. False when the agent runs no such turn.</summary>
    Task<bool> StopTurnAsync(string taskId, CancellationToken cancellationToken);
}

/// <summary>The endpoint-wide turn slots (<see cref="RunnerA2ASettings.MaxConcurrentTurns"/>), shared by every agent.</summary>
public sealed class RunnerA2ATurnSlots(RunnerA2ASettings settings)
{
    public SemaphoreSlim Slots { get; } = new(settings.MaxConcurrentTurns, settings.MaxConcurrentTurns);
}

/// <summary>A context's state: its working directory and the agent's own conversation (Codex thread, Grok or Claude session).</summary>
public sealed class HeadlessA2AContext
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public string? Cwd { get; set; }

    /// <summary>The Codex thread id, or the Grok or Claude session id.</summary>
    public string? SessionId { get; set; }

    /// <summary>True once the session exists in the agent's store, so the next turn resumes it.</summary>
    public bool SessionStarted { get; set; }

    public DateTimeOffset LastUsed { get; set; }
}

/// <summary>How one headless turn ended. <see cref="Error"/> null is success.</summary>
public sealed record HeadlessTurnOutcome(string? SessionId, string? FinalMessage, JsonElement? Usage, string? Error,
    string? Stderr = null)
{
    public bool Succeeded => Error is null;
}

/// <summary>
/// Reports a turn's progress as <c>working</c> status updates. An agent message is held back until a later item shows it
/// was not the final answer; the final one becomes the <c>response</c> artifact instead.
/// </summary>
public sealed class A2ATurnProgress
{
    private readonly TaskUpdater _updater;
    private readonly CancellationToken _cancellationToken;
    private string? _pending;

    internal A2ATurnProgress(TaskUpdater updater, CancellationToken cancellationToken)
    {
        _updater = updater;
        _cancellationToken = cancellationToken;
    }

    /// <summary>An agent message: reports the one held before it, and holds this one.</summary>
    public async ValueTask MessageAsync(string text)
    {
        await FlushAsync();
        _pending = text;
    }

    /// <summary>A step (command, tool call, file change): reports the held message, then the step.</summary>
    public async ValueTask StepAsync(string summary)
    {
        await FlushAsync();
        await _updater.StartWorkAsync(HeadlessA2AAgent.AgentText(summary), cancellationToken: _cancellationToken);
    }

    private async ValueTask FlushAsync()
    {
        if (_pending is null) return;
        var text = _pending;
        _pending = null;
        await _updater.StartWorkAsync(HeadlessA2AAgent.AgentText(text), cancellationToken: _cancellationToken);
    }
}

/// <summary>
/// An A2A handler over a headless CLI. One A2A context is one conversation of the agent (Codex thread, Grok session); each
/// message is one turn. Turns in a context run one at a time, and at most
/// <see cref="RunnerA2ASettings.MaxConcurrentTurns"/> run at once across all agents.
/// </summary>
public abstract class HeadlessA2AAgent : IRunnerA2AAgent
{
    public const string CwdKey = "antiphon.cwd";
    public const string AgentKey = "antiphon.agent";

    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SavedPoll = TimeSpan.FromMilliseconds(10);
    private readonly ConcurrentDictionary<string, HeadlessA2AContext> _contexts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RunningTurn> _running = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _capacity;
    private readonly ITaskStore _store;
    private readonly ChannelEventNotifier _notifier;

    protected HeadlessA2AAgent(RunnerA2ASettings settings, RunnerA2ATurnSlots slots, ITaskStore store,
        ChannelEventNotifier notifier, TimeProvider clock, ILogger log)
    {
        Settings = settings;
        _capacity = slots.Slots;
        _store = store;
        _notifier = notifier;
        Clock = clock;
        Log = log;
    }

    protected RunnerA2ASettings Settings { get; }
    protected TimeProvider Clock { get; }
    protected ILogger Log { get; }

    public abstract string Name { get; }

    /// <summary>"Codex", "Grok": used in progress and failure text.</summary>
    protected abstract string DisplayName { get; }

    /// <summary>"thread", "session".</summary>
    protected abstract string SessionNoun { get; }

    /// <summary>Metadata key carrying the conversation id, in and out (antiphon.codex.threadId, antiphon.grok.sessionId).</summary>
    protected abstract string SessionMetadataKey { get; }

    /// <summary>Metadata key carrying the turn's usage (antiphon.codex.usage, antiphon.grok.usage).</summary>
    protected abstract string UsageMetadataKey { get; }

    /// <summary>Binds a new context to an existing conversation named by <see cref="SessionMetadataKey"/>. Returns a refusal or null.</summary>
    protected abstract string? AttachSession(HeadlessA2AContext state, JsonElement requested);

    /// <summary>True when the next turn continues the context's conversation rather than starting one.</summary>
    protected abstract bool Resumes(HeadlessA2AContext state);

    /// <summary>
    /// Runs one turn and reports progress. Throws <see cref="OperationCanceledException"/> when
    /// <paramref name="cancellationToken"/> stops it; a timeout is a failed outcome.
    /// </summary>
    protected abstract Task<HeadlessTurnOutcome> RunAgentTurnAsync(HeadlessA2AContext state, string prompt,
        A2ATurnProgress progress, CancellationToken cancellationToken);

    internal int ContextCount => _contexts.Count;

    public bool HasContext(string contextId) => _contexts.TryGetValue(contextId, out var state) && state.Cwd is not null;

    /// <summary>
    /// Stops the task's running turn and waits until the turn has recorded Canceled. False when no turn is running.
    /// The SDK runs the cancel handler only after the turn releases the task's execution lock, so
    /// <see cref="RunnerA2ARequestHandler"/> calls this before the SDK's own cancel.
    /// </summary>
    public async Task<bool> StopTurnAsync(string taskId, CancellationToken cancellationToken)
    {
        if (!_running.TryGetValue(taskId, out var turn)) return false;
        try { await turn.Cancellation.CancelAsync(); }
        catch (ObjectDisposedException) { } // The turn finished between the lookup and the cancel.
        try { await turn.Finished.Task.WaitAsync(StopWait, Clock, cancellationToken); }
        catch (TimeoutException)
        {
            Log.LogWarning("A2A task {TaskId}: the {Agent} turn did not stop within {Seconds}s", taskId, DisplayName, StopWait.TotalSeconds);
        }
        return true;
    }

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        await updater.SubmitAsync(cancellationToken: cancellationToken);

        var prompt = string.Join("\n\n", context.Message.Parts.Where(part => part.Text is not null).Select(part => part.Text));
        if (string.IsNullOrWhiteSpace(prompt))
        {
            await updater.RejectAsync(AgentText("The message has no text part."), cancellationToken: cancellationToken);
            return;
        }

        var state = _contexts.GetOrAdd(context.ContextId, _ => new HeadlessA2AContext());
        state.LastUsed = Clock.GetUtcNow();
        if (!state.Gate.Wait(0))
        {
            await updater.RejectAsync(AgentText("A turn is already running in this context. Wait for it or cancel it."),
                cancellationToken: cancellationToken);
            return;
        }
        try
        {
            if (!_capacity.Wait(0))
            {
                await updater.RejectAsync(AgentText($"All {Settings.MaxConcurrentTurns} turn slots are busy. Try again later."),
                    cancellationToken: cancellationToken);
                return;
            }
            try
            {
                if (state.Cwd is null && Bind(state, context.Message.Metadata) is { } refusal)
                {
                    await updater.RejectAsync(AgentText(refusal), cancellationToken: cancellationToken);
                    return;
                }
                await RunTurnAsync(context, eventQueue, updater, state, prompt, cancellationToken);
            }
            finally { _capacity.Release(); }
        }
        finally
        {
            state.LastUsed = Clock.GetUtcNow();
            state.Gate.Release();
            Evict();
        }
    }

    public async Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        await StopTurnAsync(context.TaskId, cancellationToken);
        await new TaskUpdater(eventQueue, context.TaskId, context.ContextId).CancelAsync(cancellationToken: cancellationToken);
    }

    private async Task RunTurnAsync(RequestContext context, AgentEventQueue eventQueue, TaskUpdater updater,
        HeadlessA2AContext state, string prompt, CancellationToken cancellationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var running = new RunningTurn(cancellation);
        _running[context.TaskId] = running;
        try
        {
            HeadlessTurnOutcome result;
            try
            {
                await updater.StartWorkAsync(AgentText(Resumes(state)
                        ? $"Resuming the {DisplayName} {SessionNoun}."
                        : $"Starting a {DisplayName} {SessionNoun}."),
                    cancellationToken: cancellation.Token);
                result = await RunAgentTurnAsync(state, prompt, new A2ATurnProgress(updater, cancellation.Token), cancellation.Token);
            }
            catch (Exception e) when (e is OperationCanceledException && cancellation.IsCancellationRequested
                                          || e is ChannelClosedException)
            {
                // A CancelTask (StopTurnAsync), or the SDK cancelling the run: client gone, host stopping, or its own
                // cancel of a detached run. The SDK records no terminal state for a cancelled run, so record it here.
                await EndAsync(context, eventQueue, [Status(context, TaskState.Canceled)], cancellationToken);
                return;
            }
            if (result.SessionId is not null) state.SessionId = result.SessionId;

            var metadata = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                [AgentKey] = JsonSerializer.SerializeToElement(Name),
            };
            if (state.SessionId is not null) metadata[SessionMetadataKey] = JsonSerializer.SerializeToElement(state.SessionId);
            if (result.Usage is { } usage) metadata[UsageMetadataKey] = usage;
            // The stored task keeps artifacts and the status message, not status-update metadata, so the session id and
            // usage ride on the artifact (or the failure message) as well as on the final update.
            var end = new List<StreamResponse>();
            if (result.Succeeded)
            {
                end.Add(Response(context, result.FinalMessage ?? "", metadata));
                end.Add(Status(context, TaskState.Completed, metadata: metadata));
            }
            else
            {
                Log.LogWarning("A2A task {TaskId}: {Agent} turn failed: {Error} {Stderr}", context.TaskId, DisplayName,
                    result.Error, result.Stderr);
                if (result.FinalMessage is { } last) end.Add(Status(context, TaskState.Working, AgentText(last)));
                end.Add(Status(context, TaskState.Failed, AgentText(result.Error!, metadata), metadata));
            }
            await EndAsync(context, eventQueue, end, cancellationToken);
        }
        finally
        {
            _running.TryRemove(new KeyValuePair<string, RunningTurn>(context.TaskId, running));
            running.Finished.TrySetResult();
        }
    }

    /// <summary>
    /// Records the turn's last events, the final state among them. The SDK saves what it reads from the event queue, but
    /// it drops the queued events of a blocking send whose client has gone, so an event that the queue took is not yet
    /// saved (CARD-2863). This waits until the final state is saved, and saves it itself once the run is cancelled.
    /// Streaming and return-immediately runs do not end with their client; the SDK reads their queue to the end.
    /// </summary>
    private async Task EndAsync(RequestContext context, AgentEventQueue eventQueue, IReadOnlyList<StreamResponse> events,
        CancellationToken run)
    {
        var detached = context.StreamingResponse || context.Configuration?.ReturnImmediately == true;
        try
        {
            if (detached || !run.IsCancellationRequested)
            {
                foreach (var item in events) await eventQueue.WriteAsync(item, CancellationToken.None);
                eventQueue.Complete();
                if (detached) return;
                while (await _store.GetTaskAsync(context.TaskId, run) is not { } saved || !saved.Status.State.IsTerminal())
                    await Task.Delay(SavedPoll, Clock, run);
                return;
            }
        }
        catch (ChannelClosedException) { } // The SDK gave up the run.
        catch (OperationCanceledException) { }

        // The SDK saves under the same lock and leaves a final state alone, so neither side can undo the other's.
        using var taskLock = await _notifier.AcquireTaskLockAsync(context.TaskId, CancellationToken.None);
        if (await _store.GetTaskAsync(context.TaskId, CancellationToken.None) is not { } task || task.Status.State.IsTerminal()) return;
        await _store.SaveTaskAsync(context.TaskId, events.Aggregate(task, (current, item) => TaskProjection.Apply(current, item)!),
            CancellationToken.None);
        foreach (var item in events) _notifier.Notify(context.TaskId, item);
        Log.LogInformation("A2A task {TaskId}: recorded {State} after its client had gone", context.TaskId,
            events[^1].StatusUpdate!.Status.State);
    }

    private StreamResponse Status(RequestContext context, TaskState state, Message? message = null,
        Dictionary<string, JsonElement>? metadata = null) => new()
    {
        StatusUpdate = new TaskStatusUpdateEvent
        {
            TaskId = context.TaskId,
            ContextId = context.ContextId,
            Status = new A2A.TaskStatus { State = state, Timestamp = Clock.GetUtcNow(), Message = message },
            Metadata = metadata,
        },
    };

    private static StreamResponse Response(RequestContext context, string text, Dictionary<string, JsonElement> metadata) => new()
    {
        ArtifactUpdate = new TaskArtifactUpdateEvent
        {
            TaskId = context.TaskId,
            ContextId = context.ContextId,
            Artifact = new Artifact
            {
                ArtifactId = Guid.NewGuid().ToString("N"),
                Name = "response",
                Parts = [Part.FromText(text)],
                Metadata = metadata,
            },
            LastChunk = true,
        },
    };

    /// <summary>Fixes a new context's working directory and, when allowed, the existing conversation it continues.</summary>
    private string? Bind(HeadlessA2AContext state, Dictionary<string, JsonElement>? metadata)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Settings.WorkspaceRoot!));
        var cwd = root;
        if (metadata?.TryGetValue(CwdKey, out var requested) == true)
        {
            if (requested.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(requested.GetString()))
                return $"{CwdKey} must be a directory path.";
            cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(requested.GetString()!, root));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(cwd, root, comparison) && !cwd.StartsWith(root + Path.DirectorySeparatorChar, comparison))
                return $"{CwdKey} must be under the runner's workspace root.";
            if (!Directory.Exists(cwd)) return $"{CwdKey} '{cwd}' does not exist.";
            // A junction or symlink below the root could point anywhere; refuse any link between the root and cwd.
            for (var dir = new DirectoryInfo(cwd); !string.Equals(Path.TrimEndingDirectorySeparator(dir.FullName), root, comparison);
                 dir = dir.Parent!)
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return $"{CwdKey} must not pass through a link ('{dir.FullName}').";
        }
        if (metadata?.TryGetValue(SessionMetadataKey, out var session) == true)
        {
            if (!Settings.AllowThreadAttach)
                return $"{SessionMetadataKey} is refused: {RunnerA2ASettings.SectionName}:AllowThreadAttach is off.";
            if (AttachSession(state, session) is { } refusal) return refusal;
        }
        state.Cwd = cwd;
        return null;
    }

    /// <summary>Keeps at most MaxContexts contexts by dropping the least recently used idle ones.</summary>
    private void Evict()
    {
        var excess = _contexts.Count - Settings.MaxContexts;
        if (excess <= 0) return;
        foreach (var (id, state) in _contexts.Where(pair => pair.Value.Gate.CurrentCount == 1)
                     .OrderBy(pair => pair.Value.LastUsed).Take(excess).ToArray())
            _contexts.TryRemove(new KeyValuePair<string, HeadlessA2AContext>(id, state));
    }

    internal static Message AgentText(string text, Dictionary<string, JsonElement>? metadata = null) => new()
    {
        Role = Role.Agent,
        MessageId = Guid.NewGuid().ToString("N"),
        Parts = [Part.FromText(text)],
        Metadata = metadata,
    };

    private sealed record RunningTurn(CancellationTokenSource Cancellation)
    {
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
