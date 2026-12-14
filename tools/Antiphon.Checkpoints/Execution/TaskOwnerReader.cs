using System.Net;
using System.Text.Json;

namespace Antiphon.Checkpoints;

/// <summary>What went wrong with one current-assignment read, before any ownership decision.</summary>
internal enum OwnerReadFault
{
    None,
    Http,
    Timeout,
    Transport,
    Invalid,
}

/// <summary>
/// One current-assignment read as the owner endpoint reported it: an active assignment
/// (task, attempt, state), a bare state (ended, unassigned, not-applicable), or a fault.
/// Retry and ownership decisions belong to <see cref="TaskOwnerGuard"/>.
/// </summary>
internal readonly record struct AssignmentRead(
    Guid? TaskId = null, int? Attempt = null, string? State = null,
    OwnerReadFault Fault = OwnerReadFault.None, HttpStatusCode? StatusCode = null)
{
    public static AssignmentRead Assigned(Guid taskId, int attempt, string state = "Working") => new(taskId, attempt, state);
    public static AssignmentRead Bare(string state) => new(State: state);
    public static AssignmentRead HttpStatus(HttpStatusCode status) => new(Fault: OwnerReadFault.Http, StatusCode: status);
    public static AssignmentRead Failed(OwnerReadFault fault) => new(Fault: fault);
}

/// <summary>
/// One task-detail read. <see cref="Failure"/> is set when the response carried no usable task
/// identity and status. Later fields keep their own failure text so the guard reports the first
/// failure it reaches, in its own order.
/// </summary>
internal sealed record TaskDetailRead
{
    public string? Failure { get; init; }
    public string? TaskStatus { get; init; }
    public Guid? BoundSessionId { get; init; }
    /// <summary>Why <see cref="BoundSessionId"/> is absent; null means "missing session identity in response".</summary>
    public string? BoundSessionFailure { get; init; }
    /// <summary>The session object does not match the bound session or has no status.</summary>
    public string? SessionFailure { get; init; }
    public string? SessionStatus { get; init; }

    public static TaskDetailRead Failed(string failure) => new() { Failure = failure };

    public static TaskDetailRead Of(string? taskStatus, Guid? boundSessionId, string? sessionStatus) =>
        new() { TaskStatus = taskStatus, BoundSessionId = boundSessionId, SessionStatus = sessionStatus };
}

/// <summary>The owner endpoint as the guard sees it. The credential stays inside the reader.</summary>
internal interface ITaskOwnerReader : IDisposable
{
    /// <summary>ANTIPHON_API is present.</summary>
    bool HasApi { get; }

    /// <summary>ANTIPHON_API forms an absolute http(s) current-assignment URI.</summary>
    bool HasAssignmentEndpoint { get; }

    /// <summary>ANTIPHON_TASK_TOKEN is present.</summary>
    bool HasCredential { get; }

    Task<AssignmentRead> ReadAssignmentAsync(TimeSpan timeout, CancellationToken cancellationToken);

    Task<TaskDetailRead> ReadTaskAsync(string taskId, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the owner endpoint over HTTP. The task token is sent only in the
/// X-Antiphon-Task-Token header and is redacted from every failure text.
/// </summary>
internal sealed class HttpTaskOwnerReader : ITaskOwnerReader
{
    internal const string TokenHeader = "X-Antiphon-Task-Token";
    private readonly HttpClient _http;
    private readonly string? _api;
    private readonly string? _token;
    private readonly Uri? _assignmentUri;
    private readonly Func<TimeSpan, CancellationToken, CancellationTokenSource> _deadline;

    public HttpTaskOwnerReader(string? api, string? token, HttpMessageHandler? handler = null,
        Func<TimeSpan, CancellationToken, CancellationTokenSource>? deadline = null)
    {
        _api = api;
        _token = token;
        _assignmentUri = AssignmentUri(api);
        _deadline = deadline ?? ((span, cancellation) =>
        {
            var source = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            source.CancelAfter(span);
            return source;
        });
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: handler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public bool HasApi => !string.IsNullOrWhiteSpace(_api);
    public bool HasAssignmentEndpoint => _assignmentUri is not null;
    public bool HasCredential => !string.IsNullOrWhiteSpace(_token);

    private static Uri? AssignmentUri(string? api) =>
        !string.IsNullOrWhiteSpace(api)
        && Uri.TryCreate(api.TrimEnd('/') + "/api/agent-tasks/current-assignment", UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" ? uri : null;

    public async Task<AssignmentRead> ReadAssignmentAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var uri = _assignmentUri ?? throw new InvalidOperationException("no current-assignment endpoint");
        try
        {
            using var deadline = _deadline(timeout, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation(TokenHeader, _token);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                deadline.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                return AssignmentRead.HttpStatus(response.StatusCode);
            using var body = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false),
                cancellationToken: deadline.Token).ConfigureAwait(false);
            return ParseAssignment(body.RootElement);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AssignmentRead.Failed(OwnerReadFault.Timeout);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or IOException)
        {
            return AssignmentRead.Failed(OwnerReadFault.Transport);
        }
        catch (JsonException)
        {
            return AssignmentRead.Failed(OwnerReadFault.Invalid);
        }
    }

    internal static AssignmentRead ParseAssignment(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("state", out var stateElement)
            && stateElement.ValueKind == JsonValueKind.String && root.TryGetProperty("taskId", out var taskId)
            && root.TryGetProperty("attempt", out var attempt))
        {
            var state = stateElement.GetString();
            if (state is ("ended" or "unassigned" or "not-applicable")
                && taskId.ValueKind == JsonValueKind.Null && attempt.ValueKind == JsonValueKind.Null)
                return AssignmentRead.Bare(state);
            if (state is ("Dispatched" or "Working" or "Blocked") && taskId.ValueKind == JsonValueKind.String
                && taskId.TryGetGuid(out var id) && id != Guid.Empty && attempt.ValueKind == JsonValueKind.Number
                && attempt.TryGetInt32(out var generation) && generation > 0)
                return AssignmentRead.Assigned(id, generation, state);
        }
        return AssignmentRead.Failed(OwnerReadFault.Invalid);
    }

    public async Task<TaskDetailRead> ReadTaskAsync(string taskId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = _deadline(timeout, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                _api!.TrimEnd('/') + "/api/agent-tasks/" + Uri.EscapeDataString(taskId));
            request.Headers.TryAddWithoutValidation(TokenHeader, _token);
            using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return TaskDetailRead.Failed("http " + (int)response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false));
            return ParseTask(document.RootElement, taskId);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            if (ex is OperationCanceledException)
                return TaskDetailRead.Failed(FormattableString.Invariant($"timeout after {timeout.TotalSeconds:0}s"));
            return TaskDetailRead.Failed(Describe(ex));
        }
    }

    private TaskDetailRead ParseTask(JsonElement root, string taskId)
    {
        if (!root.TryGetProperty("summary", out var summary)
            || !summary.TryGetProperty("id", out var id)
            || !Guid.TryParse(id.GetString(), out var parsed)
            || !parsed.ToString().Equals(taskId, StringComparison.OrdinalIgnoreCase)
            || !summary.TryGetProperty("status", out var statusElement))
            return TaskDetailRead.Failed("invalid task identity or status in response");
        var status = statusElement.GetString();

        // The guard may decide on the task status alone, so a malformed later field is kept as
        // that field's failure rather than failing the whole read.
        Guid? bound = null;
        string? boundFailure = null;
        try
        {
            if (summary.TryGetProperty("agentSessionId", out var boundId) && Guid.TryParse(boundId.GetString(), out var sessionId))
                bound = sessionId;
        }
        catch (InvalidOperationException ex)
        {
            boundFailure = Describe(ex);
        }

        string? sessionFailure = null;
        string? sessionStatus = null;
        if (bound is Guid boundSession)
        {
            try
            {
                if (!root.TryGetProperty("session", out var session) || session.ValueKind != JsonValueKind.Object
                    || !session.TryGetProperty("sessionId", out var actualId)
                    || !Guid.TryParse(actualId.GetString(), out var parsedSession)
                    || parsedSession != boundSession
                    || !session.TryGetProperty("status", out var sessionStatusElement))
                    sessionFailure = "invalid session identity or status in response";
                else
                    sessionStatus = sessionStatusElement.GetString();
            }
            catch (InvalidOperationException ex)
            {
                sessionFailure = Describe(ex);
            }
        }

        return new TaskDetailRead
        {
            TaskStatus = status,
            BoundSessionId = bound,
            BoundSessionFailure = boundFailure,
            SessionFailure = sessionFailure,
            SessionStatus = sessionStatus,
        };
    }

    private string Describe(Exception ex) =>
        ex.GetType().Name + ": " + ex.Message.Replace(_token ?? "", "[redacted]", StringComparison.Ordinal);

    public void Dispose() => _http.Dispose();
}
