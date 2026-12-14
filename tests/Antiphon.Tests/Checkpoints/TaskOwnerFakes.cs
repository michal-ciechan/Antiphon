using System.Collections.Concurrent;
using Antiphon.Checkpoints;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// The owner endpoint with scripted answers: each read takes the next queued answer, else the
/// default (an owned task). It records every read and the timeout it was asked for.
/// </summary>
internal sealed class FakeOwnerReader : ITaskOwnerReader
{
    public static readonly Guid TaskId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    public static readonly Guid SessionId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    public static readonly Guid OtherTaskId = Guid.Parse("33333333-3333-4333-8333-333333333333");

    public bool HasApi { get; init; } = true;
    public bool HasAssignmentEndpoint { get; init; } = true;
    public bool HasCredential { get; init; } = true;
    public AssignmentRead DefaultAssignment { get; set; } = AssignmentRead.Assigned(TaskId, 1);
    public TaskDetailRead DefaultTask { get; set; } = TaskDetailRead.Of("Working", SessionId, "Running");
    public ConcurrentQueue<AssignmentRead> Assignments { get; } = new();
    public ConcurrentQueue<TaskDetailRead> Tasks { get; } = new();
    public ConcurrentQueue<TimeSpan> AssignmentTimeouts { get; } = new();
    public ConcurrentQueue<TimeSpan> TaskTimeouts { get; } = new();
    public ConcurrentQueue<string> TaskIds { get; } = new();
    public int AssignmentReads => AssignmentTimeouts.Count;
    public int TaskReads => TaskTimeouts.Count;
    public bool Disposed { get; private set; }

    public FakeOwnerReader QueueAssignments(params AssignmentRead[] reads)
    {
        foreach (var read in reads)
            Assignments.Enqueue(read);
        return this;
    }

    public FakeOwnerReader QueueTasks(params TaskDetailRead[] reads)
    {
        foreach (var read in reads)
            Tasks.Enqueue(read);
        return this;
    }

    public Task<AssignmentRead> ReadAssignmentAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AssignmentTimeouts.Enqueue(timeout);
        return Task.FromResult(Assignments.TryDequeue(out var next) ? next : DefaultAssignment);
    }

    public Task<TaskDetailRead> ReadTaskAsync(string taskId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskIds.Enqueue(taskId);
        TaskTimeouts.Enqueue(timeout);
        return Task.FromResult(Tasks.TryDequeue(out var next) ? next : DefaultTask);
    }

    public void Dispose() => Disposed = true;
}

/// <summary>A clock whose delays complete at once and move time forward by the span asked for.</summary>
internal sealed class FastOwnerClock
{
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    public ConcurrentQueue<TimeSpan> Delays { get; } = new();
    public DateTimeOffset Now() => _now;

    public Task Delay(TimeSpan span, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Delays.Enqueue(span);
        _now += span;
        return Task.CompletedTask;
    }
}

/// <summary>
/// An owner guard that answers each named check from a script. It keeps the real guard's token
/// rules: owner-ended and owner-replaced cancel <see cref="Settled"/> and <see cref="Ended"/>;
/// owner-unverified cancels only <see cref="Ended"/>; once ended no check passes.
/// </summary>
internal sealed class ScriptedOwnerGuard : ITaskOwnerGuard
{
    private readonly CancellationTokenSource _ended = new();
    private readonly CancellationTokenSource _settled = new();
    private readonly ConcurrentDictionary<OwnerCheck, int> _counts = new();
    private string? _reason;

    public bool Bound { get; init; } = true;
    public string? TaskId { get; init; } = FakeOwnerReader.TaskId.ToString("D");
    public string? SessionId { get; init; } = FakeOwnerReader.SessionId.ToString("D");
    public int? Attempt { get; init; } = 1;
    public bool AssignmentNotApplicable { get; init; }
    public string? AssignmentFailure { get; init; }

    /// <summary>Start admission's answer: null admits, else the reason it refuses with.</summary>
    public string? StarterRefusal { get; init; }

    /// <summary>Called with each check and its 1-based count for that check; a non-null result ends the owner with it.</summary>
    public Func<OwnerCheck, int, string?>? OnCheck { get; set; }

    /// <summary>The options the executor or starter built this guard with.</summary>
    public TaskOwnerGuardOptions? Options { get; private set; }

    public ConcurrentQueue<OwnerCheck> Checks { get; } = new();
    public TaskCompletionSource WatchStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Watches;
    public bool Disposed { get; private set; }

    public string? Reason => Volatile.Read(ref _reason);
    public CancellationToken Ended => _ended.Token;
    public CancellationToken Settled => _settled.Token;

    /// <summary>The runtime factory: records the options and hands out this guard.</summary>
    public ITaskOwnerGuard Create(TaskOwnerGuardOptions options)
    {
        Options = options;
        return this;
    }

    public void Log(string line) => Options?.Log?.Invoke(line);

    public void End(string reason)
    {
        Volatile.Write(ref _reason, reason);
        if (reason is "owner-ended" or "owner-replaced" && !_settled.IsCancellationRequested)
            _settled.Cancel();
        if (!_ended.IsCancellationRequested)
            _ended.Cancel();
    }

    public Task<bool> AdmitStarterAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (StarterRefusal is null)
            return Task.FromResult(true);
        End(StarterRefusal);
        return Task.FromResult(false);
    }

    public Task<bool> EnsureLiveAsync(OwnerCheck check, CancellationToken cancellationToken)
    {
        Checks.Enqueue(check);
        if (!Bound)
            return Task.FromResult(true);
        if (_settled.IsCancellationRequested || _ended.IsCancellationRequested && Reason != "owner-unverified")
            return Task.FromResult(false);
        var count = _counts.AddOrUpdate(check, 1, (_, n) => n + 1);
        if (OnCheck?.Invoke(check, count) is { } reason)
            End(reason);
        return Task.FromResult(Reason is null);
    }

    public async Task WatchAsync(CancellationToken cancellationToken)
    {
        if (!Bound)
            return;
        Interlocked.Increment(ref Watches);
        WatchStarted.TrySetResult();
        try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    // The token sources stay usable after disposal so a test can still read them.
    public void Dispose() => Disposed = true;
}
