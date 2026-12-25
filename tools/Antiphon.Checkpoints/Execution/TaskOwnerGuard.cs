using System.Net;

namespace Antiphon.Checkpoints;

/// <summary>
/// Observes the task that owns a detached executor. All ownership decisions live here; the
/// owner endpoint is an <see cref="ITaskOwnerReader"/>, so the token stays transport-only.
/// After the uncertainty budget records owner-unverified, polling continues so a
/// later definitive settlement still cancels running work.
/// </summary>
public sealed class TaskOwnerGuard : ITaskOwnerGuard
{
    internal static readonly TimeSpan AssignmentAttempt = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan OwnerReadDeadline = TimeSpan.FromSeconds(12);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan DefaultUncertaintyBudget = TimeSpan.FromMinutes(3);
    private readonly ITaskOwnerReader _reader;
    private readonly bool _ownsReader;
    private readonly string? _launchTaskId;
    private string? _taskId;
    private readonly bool _requiresAssignment;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _uncertaintyBudget;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _read = new(1, 1);
    private readonly CancellationTokenSource _ended = new();
    private readonly CancellationTokenSource _settled = new();
    private string? _sessionId;
    private int? _attempt;
    private bool _assignmentVerified;

    public TaskOwnerGuard(
        Func<string, string?>? environment = null,
        HttpMessageHandler? handler = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        string? expectedTaskId = null,
        string? expectedSessionId = null,
        Func<TimeSpan, CancellationToken, CancellationTokenSource>? deadline = null,
        Func<DateTimeOffset>? now = null,
        TimeSpan? uncertaintyBudget = null,
        Action<string>? log = null,
        int? expectedAttempt = null,
        bool assignmentNotApplicable = false)
        : this(environment ?? Environment.GetEnvironmentVariable, handler, deadline, new TaskOwnerGuardOptions
        {
            ExpectedTaskId = expectedTaskId,
            ExpectedSessionId = expectedSessionId,
            ExpectedAttempt = expectedAttempt,
            AssignmentNotApplicable = assignmentNotApplicable,
            Log = log,
        }, delay, now, uncertaintyBudget)
    {
    }

    private TaskOwnerGuard(Func<string, string?> environment, HttpMessageHandler? handler,
        Func<TimeSpan, CancellationToken, CancellationTokenSource>? deadline, TaskOwnerGuardOptions options,
        Func<TimeSpan, CancellationToken, Task>? delay, Func<DateTimeOffset>? now, TimeSpan? uncertaintyBudget)
        : this(new HttpTaskOwnerReader(environment("ANTIPHON_API"), environment("ANTIPHON_TASK_TOKEN"), handler, deadline),
            environment("ANTIPHON_TASK_ID"),
            options.ExpectedSessionId is null ? options with { ExpectedSessionId = environment("ANTIPHON_SESSION_ID") } : options,
            delay, now, uncertaintyBudget, ownsReader: true)
    {
    }

    /// <summary>
    /// The decision core. <paramref name="launchTaskId"/> is ANTIPHON_TASK_ID; the expected session
    /// in <paramref name="options"/> already defaults to ANTIPHON_SESSION_ID.
    /// </summary>
    internal TaskOwnerGuard(ITaskOwnerReader reader, string? launchTaskId, TaskOwnerGuardOptions options,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? now = null,
        TimeSpan? uncertaintyBudget = null, bool ownsReader = false)
    {
        _reader = reader;
        _ownsReader = ownsReader;
        _taskId = options.ExpectedTaskId;
        _launchTaskId = launchTaskId;
        _sessionId = options.ExpectedSessionId;
        _attempt = options.ExpectedAttempt;
        AssignmentNotApplicable = options.AssignmentNotApplicable;
        _requiresAssignment = !options.AssignmentNotApplicable && (!string.IsNullOrWhiteSpace(_sessionId)
            || reader.HasCredential || !string.IsNullOrWhiteSpace(_launchTaskId));
        _delay = delay ?? Task.Delay;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _uncertaintyBudget = uncertaintyBudget ?? DefaultUncertaintyBudget;
        _log = options.Log;
    }

    public bool Bound => !string.IsNullOrWhiteSpace(_taskId);
    public string? TaskId => _taskId;
    public string? SessionId => _sessionId;
    public int? Attempt => _attempt;
    internal bool AssignmentNotApplicable { get; private set; }
    bool ITaskOwnerGuard.AssignmentNotApplicable => AssignmentNotApplicable;
    public string? Reason { get; private set; }
    internal string? AssignmentFailure { get; private set; }
    string? ITaskOwnerGuard.AssignmentFailure => AssignmentFailure;
    public CancellationToken Ended => _ended.Token;

    /// <summary>Cancelled only for a definitively settled owner. Uncertainty does not cancel running work.</summary>
    public CancellationToken Settled => _settled.Token;

    Task<bool> ITaskOwnerGuard.AdmitStarterAsync(CancellationToken cancellationToken) => AdmitStarterAsync(cancellationToken);

    // Every named check applies the same rule; the name lets a scripted guard tell them apart.
    Task<bool> ITaskOwnerGuard.EnsureLiveAsync(OwnerCheck check, CancellationToken cancellationToken) =>
        EnsureLiveAsync(cancellationToken);

    internal async Task<bool> AdmitStarterAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_requiresAssignment)
            return true;
        if (!_reader.HasAssignmentEndpoint || !_reader.HasCredential)
            return RefuseAssignment("missing or invalid task API or credential");

        var started = _now();
        using var ownerDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ownerDeadline.CancelAfter(_uncertaintyBudget);
        try
        {
            var remaining = _uncertaintyBudget;
            while (remaining > TimeSpan.Zero)
            {
                var result = await _reader.ReadAssignmentAsync(AtMostAssignmentAttempt(remaining), ownerDeadline.Token)
                    .ConfigureAwait(false);
                ownerDeadline.Token.ThrowIfCancellationRequested();
                remaining = _uncertaintyBudget - (_now() - started);
                if (remaining <= TimeSpan.Zero)
                    break;
                if (result.TaskId is Guid taskId)
                {
                    // A pool worker's task credential survives a warm handoff. This response pins
                    // the task that this run will monitor even if the worker later changes hands.
                    _taskId = taskId.ToString("D");
                    _attempt = result.Attempt;
                    _assignmentVerified = true;
                    return true;
                }
                if (result.State == "not-applicable")
                {
                    AssignmentNotApplicable = true;
                    _taskId = _launchTaskId;
                    return !Bound || await EnsureLiveAsync(ownerDeadline.Token).ConfigureAwait(false);
                }
                if (result.State == "ended")
                {
                    End("owner-ended");
                    return false;
                }
                if (result.State == "unassigned")
                    return RefuseAssignment("credential has no current assignment");
                if (!IsTransient(result))
                    return RefuseAssignment(Describe(result)!);

                Log("current assignment read failed: " + Describe(result));
                await _delay(AtMostAssignmentAttempt(remaining), ownerDeadline.Token).ConfigureAwait(false);
                remaining = _uncertaintyBudget - (_now() - started);
            }
        }
        catch (OperationCanceledException) when (ownerDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }

        cancellationToken.ThrowIfCancellationRequested();
        return RefuseAssignment("owner deadline expired");
    }

    private static TimeSpan AtMostAssignmentAttempt(TimeSpan remaining) =>
        remaining < AssignmentAttempt ? remaining : AssignmentAttempt;

    /// <summary>The failure text of an assignment read, or null for a usable response.</summary>
    internal static string? Describe(AssignmentRead read) => read.Fault switch
    {
        OwnerReadFault.Http => "HTTP " + (int)read.StatusCode.GetValueOrDefault(),
        OwnerReadFault.Timeout => "request timed out",
        OwnerReadFault.Transport => "transport failed",
        OwnerReadFault.Invalid => "invalid assignment response",
        _ => null,
    };

    /// <summary>Timeouts, transport failures, 5xx, 408 and 429 may recover; anything else is final.</summary>
    internal static bool IsTransient(AssignmentRead read) => read.Fault switch
    {
        OwnerReadFault.Timeout or OwnerReadFault.Transport => true,
        OwnerReadFault.Http => read.StatusCode is { } status && ((int)status >= 500
            || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests),
        _ => false,
    };

    private bool RefuseAssignment(string failure)
    {
        AssignmentFailure = "current assignment could not be verified (" + failure + ")";
        End("owner-unverified");
        return false;
    }

    public async Task<bool> EnsureLiveAsync(CancellationToken cancellationToken)
    {
        if (!Bound)
        {
            if (!_requiresAssignment)
                return true;
            End("owner-unverified");
            return false;
        }
        await _read.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_settled.IsCancellationRequested)
                return false;
            if (_ended.IsCancellationRequested && Reason != "owner-unverified")
                return false;
            if (!_reader.HasApi || !_reader.HasCredential || !Guid.TryParse(_taskId, out _))
            {
                Log("owner read failed: missing task API, token, or valid task id");
                if (Reason != "owner-unverified")
                    End("owner-unverified");
                return false;
            }
            if (Reason == "owner-unverified")
            {
                var later = await ReadOnceAsync(cancellationToken).ConfigureAwait(false);
                if (IsDefinitive(later.State))
                    End(later.State);
                else if (later.Failure is not null)
                    Log("owner read failed: " + later.Failure);
                return false;
            }
            DateTimeOffset? firstFailure = null;
            while (true)
            {
                var result = await ReadOnceAsync(cancellationToken).ConfigureAwait(false);
                if (result.State == "live")
                {
                    return true;
                }
                if (IsDefinitive(result.State))
                {
                    End(result.State);
                    return false;
                }
                firstFailure ??= _now();
                Log("owner read failed: " + result.Failure);
                var remaining = _uncertaintyBudget - (_now() - firstFailure.Value);
                if (!result.Retry || remaining <= TimeSpan.Zero)
                {
                    End("owner-unverified");
                    return false;
                }
                await _delay(RetryInterval < remaining ? RetryInterval : remaining,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _read.Release();
        }
    }

    public async Task WatchAsync(CancellationToken cancellationToken)
    {
        if (!Bound)
            return;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_settled.IsCancellationRequested)
                    return;
                if (_ended.IsCancellationRequested && Reason != "owner-unverified")
                    return;
                await _delay(RetryInterval, cancellationToken).ConfigureAwait(false);
                await EnsureLiveAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _settled.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Log(string line)
    {
        try
        {
            _log?.Invoke(line);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    /// <summary>One owner read, classified: live, owner-ended, owner-replaced or owner-unverified.</summary>
    internal readonly record struct OwnerReadResult(string State, string? Failure = null, bool Retry = true);

    private async Task<OwnerReadResult> ReadOnceAsync(CancellationToken cancellationToken)
    {
        if (_attempt is int attempt)
        {
            if (!_reader.HasAssignmentEndpoint)
                return new("owner-unverified", "invalid task API");
            var assignment = await _reader.ReadAssignmentAsync(OwnerReadDeadline, cancellationToken).ConfigureAwait(false);
            return ClassifyAssignment(assignment, attempt);
        }

        var detail = await _reader.ReadTaskAsync(_taskId!, OwnerReadDeadline, cancellationToken).ConfigureAwait(false);
        return ClassifyTask(detail);
    }

    private OwnerReadResult ClassifyAssignment(AssignmentRead assignment, int attempt)
    {
        if (assignment.State == "ended")
            return new("owner-ended");
        // Only a credential observed live by this executor can be revoked during its work.
        if (assignment.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            assignment.State is "unassigned" or "not-applicable")
            return _assignmentVerified ? new("owner-replaced")
                : new("owner-unverified", Describe(assignment) ?? "credential has no current assignment", Retry: false);
        if (assignment.TaskId is not Guid taskId)
            return new("owner-unverified", Describe(assignment));
        if (!taskId.ToString("D").Equals(_taskId, StringComparison.OrdinalIgnoreCase) || assignment.Attempt > attempt)
            return new("owner-replaced");
        if (assignment.Attempt != attempt)
            return new("owner-unverified", "older assignment attempt in response");
        _assignmentVerified = true;
        return new("live");
    }

    private OwnerReadResult ClassifyTask(TaskDetailRead detail)
    {
        if (detail.Failure is not null)
            return new("owner-unverified", detail.Failure);
        var status = detail.TaskStatus;
        if (status is "Succeeded" or "Failed" or "Canceled")
            return new("owner-ended");
        if (status is not ("Dispatched" or "Working" or "Blocked"))
            return new("owner-unverified", "unknown task status " + status);
        if (detail.BoundSessionId is not Guid sessionId)
            return new("owner-unverified", detail.BoundSessionFailure ?? "missing session identity in response");
        if (_sessionId is not null && !sessionId.ToString().Equals(_sessionId, StringComparison.OrdinalIgnoreCase))
            return new("owner-unverified", "session identity mismatch");
        _sessionId ??= sessionId.ToString();
        if (detail.SessionFailure is not null)
            return new("owner-unverified", detail.SessionFailure);
        return detail.SessionStatus switch
        {
            "Stopped" or "Failed" or "Stopping" => new("owner-ended"),
            "Running" or "Starting" or "Created" => new("live"),
            var unknown => new("owner-unverified", "unknown session status " + unknown),
        };
    }

    private void End(string reason)
    {
        Reason = reason;
        Log(reason);
        if (IsDefinitive(reason) && !_settled.IsCancellationRequested)
            _settled.Cancel();
        if (!_ended.IsCancellationRequested)
            _ended.Cancel();
    }

    private static bool IsDefinitive(string reason) => reason is "owner-ended" or "owner-replaced";

    public void Dispose()
    {
        if (_ownsReader)
            _reader.Dispose();
        _read.Dispose();
        _ended.Dispose();
        _settled.Dispose();
    }
}
