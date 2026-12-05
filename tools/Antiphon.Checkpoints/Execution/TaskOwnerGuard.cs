using System.Net;
using System.Text.Json;

namespace Antiphon.Checkpoints;

/// <summary>
/// Observes the task that owns a detached executor. The token is transport-only.
/// After the uncertainty budget records owner-unverified, polling continues so a
/// later definitive settlement still cancels running work.
/// </summary>
public sealed class TaskOwnerGuard : IDisposable
{
    private const string TokenHeader = "X-Antiphon-Task-Token";
    private static readonly TimeSpan AssignmentAttempt = TimeSpan.FromSeconds(3);
    private readonly HttpClient _http;
    private readonly string? _launchTaskId;
    private string? _taskId;
    private readonly string? _api;
    private readonly string? _token;
    private readonly Uri? _assignmentUri;
    private readonly bool _requiresAssignment;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<TimeSpan, CancellationToken, CancellationTokenSource> _deadline;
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
    {
        environment ??= Environment.GetEnvironmentVariable;
        _taskId = expectedTaskId;
        _launchTaskId = environment("ANTIPHON_TASK_ID");
        _api = environment("ANTIPHON_API");
        _token = environment("ANTIPHON_TASK_TOKEN");
        _assignmentUri = AssignmentUri(_api);
        _sessionId = expectedSessionId ?? environment("ANTIPHON_SESSION_ID");
        _attempt = expectedAttempt;
        AssignmentNotApplicable = assignmentNotApplicable;
        _requiresAssignment = !assignmentNotApplicable && (!string.IsNullOrWhiteSpace(_sessionId)
            || !string.IsNullOrWhiteSpace(_token) || !string.IsNullOrWhiteSpace(_launchTaskId));
        _delay = delay ?? Task.Delay;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _uncertaintyBudget = uncertaintyBudget ?? TimeSpan.FromMinutes(3);
        _log = log;
        _deadline = deadline ?? ((span, token) =>
        {
            var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            source.CancelAfter(span);
            return source;
        });
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: handler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public bool Bound => !string.IsNullOrWhiteSpace(_taskId);
    public string? TaskId => _taskId;
    public string? SessionId => _sessionId;
    public int? Attempt => _attempt;
    internal bool AssignmentNotApplicable { get; private set; }
    public string? Reason { get; private set; }
    internal string? AssignmentFailure { get; private set; }
    public CancellationToken Ended => _ended.Token;

    /// <summary>Cancelled only for a definitively settled owner. Uncertainty does not cancel running work.</summary>
    public CancellationToken Settled => _settled.Token;

    internal async Task<bool> AdmitStarterAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_requiresAssignment)
            return true;
        if (_assignmentUri is null || string.IsNullOrWhiteSpace(_token))
            return RefuseAssignment("missing or invalid task API or credential");

        var started = _now();
        using var ownerDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ownerDeadline.CancelAfter(_uncertaintyBudget);
        try
        {
            var remaining = _uncertaintyBudget;
            while (remaining > TimeSpan.Zero)
            {
                var result = await ReadAssignmentAsync(_assignmentUri, AtMostAssignmentAttempt(remaining), ownerDeadline.Token)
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
                if (!result.Retry)
                    return RefuseAssignment(result.Failure!);

                Log("current assignment read failed: " + result.Failure);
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

    private static Uri? AssignmentUri(string? api) =>
        !string.IsNullOrWhiteSpace(api)
        && Uri.TryCreate(api.TrimEnd('/') + "/api/agent-tasks/current-assignment", UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" ? uri : null;

    private static TimeSpan AtMostAssignmentAttempt(TimeSpan remaining) =>
        remaining < AssignmentAttempt ? remaining : AssignmentAttempt;

    private readonly record struct AssignmentReadResult(
        Guid? TaskId = null, int? Attempt = null, string? State = null, string? Failure = null,
        bool Retry = false, HttpStatusCode? StatusCode = null);

    private async Task<AssignmentReadResult> ReadAssignmentAsync(Uri uri, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = _deadline(timeout, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation(TokenHeader, _token);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                deadline.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var status = (int)response.StatusCode;
                return new(Failure: "HTTP " + status, StatusCode: response.StatusCode, Retry: status >= 500
                    || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);
            }
            using var body = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false),
                cancellationToken: deadline.Token).ConfigureAwait(false);
            return ParseAssignment(body.RootElement);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(Failure: "request timed out", Retry: true);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or IOException)
        {
            return new(Failure: "transport failed", Retry: true);
        }
        catch (JsonException)
        {
            return new(Failure: "invalid assignment response");
        }
    }

    private static AssignmentReadResult ParseAssignment(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("state", out var stateElement)
            && stateElement.ValueKind == JsonValueKind.String && root.TryGetProperty("taskId", out var taskId)
            && root.TryGetProperty("attempt", out var attempt))
        {
            var state = stateElement.GetString();
            if (state is ("ended" or "unassigned" or "not-applicable")
                && taskId.ValueKind == JsonValueKind.Null && attempt.ValueKind == JsonValueKind.Null)
                return new(State: state);
            if (state is ("Dispatched" or "Working" or "Blocked") && taskId.ValueKind == JsonValueKind.String
                && taskId.TryGetGuid(out var id) && id != Guid.Empty && attempt.ValueKind == JsonValueKind.Number
                && attempt.TryGetInt32(out var generation) && generation > 0)
                return new(id, generation, state);
        }
        return new(Failure: "invalid assignment response");
    }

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
            if (string.IsNullOrWhiteSpace(_api) || string.IsNullOrWhiteSpace(_token)
                || !Guid.TryParse(_taskId, out _))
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
                await _delay(TimeSpan.FromSeconds(3) < remaining ? TimeSpan.FromSeconds(3) : remaining,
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
                await _delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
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

    private readonly record struct OwnerReadResult(string State, string? Failure = null, bool Retry = true);

    private async Task<OwnerReadResult> ReadOnceAsync(CancellationToken cancellationToken)
    {
        if (_attempt is int attempt)
        {
            if (_assignmentUri is null)
                return new("owner-unverified", "invalid task API");
            var assignment = await ReadAssignmentAsync(_assignmentUri, TimeSpan.FromSeconds(12), cancellationToken).ConfigureAwait(false);
            if (assignment.State == "ended")
                return new("owner-ended");
            // Only a credential observed live by this executor can be revoked during its work.
            if (assignment.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
                assignment.State is "unassigned" or "not-applicable")
                return _assignmentVerified ? new("owner-replaced")
                    : new("owner-unverified", assignment.Failure ?? "credential has no current assignment", Retry: false);
            if (assignment.TaskId is not Guid taskId)
                return new("owner-unverified", assignment.Failure);
            if (!taskId.ToString("D").Equals(_taskId, StringComparison.OrdinalIgnoreCase) || assignment.Attempt > attempt)
                return new("owner-replaced");
            if (assignment.Attempt != attempt)
                return new("owner-unverified", "older assignment attempt in response");
            _assignmentVerified = true;
            return new("live");
        }

        try
        {
            using var deadline = _deadline(TimeSpan.FromSeconds(12), cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                _api.TrimEnd('/') + "/api/agent-tasks/" + Uri.EscapeDataString(_taskId!));
            request.Headers.TryAddWithoutValidation(TokenHeader, _token);
            using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new("owner-unverified", "http " + (int)response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false));
            var root = document.RootElement;
            if (!root.TryGetProperty("summary", out var summary)
                || !summary.TryGetProperty("id", out var id)
                || !Guid.TryParse(id.GetString(), out var parsed)
                || !parsed.ToString().Equals(_taskId, StringComparison.OrdinalIgnoreCase)
                || !summary.TryGetProperty("status", out var statusElement))
                return new("owner-unverified", "invalid task identity or status in response");
            var status = statusElement.GetString();
            if (status is "Succeeded" or "Failed" or "Canceled")
                return new("owner-ended");
            if (status is not ("Dispatched" or "Working" or "Blocked"))
                return new("owner-unverified", "unknown task status " + status);
            if (!summary.TryGetProperty("agentSessionId", out var boundId)
                || !Guid.TryParse(boundId.GetString(), out var sessionId))
                return new("owner-unverified", "missing session identity in response");
            if (_sessionId is not null && !sessionId.ToString().Equals(_sessionId, StringComparison.OrdinalIgnoreCase))
                return new("owner-unverified", "session identity mismatch");
            _sessionId ??= sessionId.ToString();
            if (!root.TryGetProperty("session", out var session) || session.ValueKind != JsonValueKind.Object
                || !session.TryGetProperty("sessionId", out var actualId)
                || !Guid.TryParse(actualId.GetString(), out var parsedSession)
                || parsedSession != sessionId
                || !session.TryGetProperty("status", out var sessionStatus))
                return new("owner-unverified", "invalid session identity or status in response");
            return sessionStatus.GetString() switch
            {
                "Stopped" or "Failed" or "Stopping" => new("owner-ended"),
                "Running" or "Starting" or "Created" => new("live"),
                var unknown => new("owner-unverified", "unknown session status " + unknown),
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            if (ex is OperationCanceledException)
                return new("owner-unverified", "timeout after 12s");
            return new("owner-unverified", ex.GetType().Name + ": " + ex.Message.Replace(_token ?? "", "[redacted]", StringComparison.Ordinal));
        }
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
        _http.Dispose();
        _read.Dispose();
        _ended.Dispose();
        _settled.Dispose();
    }
}
