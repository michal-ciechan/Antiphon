using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// The HTTP owner reader, tested once: the routes, the token header, response parsing,
/// failure kinds, the deadline and token redaction. Decisions on these reads are TaskOwnerGuardTests.
/// </summary>
[Category("Unit")]
public sealed class HttpTaskOwnerReaderTests
{
    private const string Api = "http://owner.invalid";
    private const string Token = "C759-SYNTHETIC-SECRET-SENTINEL";
    private static readonly Guid TaskId = FakeOwnerReader.TaskId;
    private static readonly Guid SessionId = FakeOwnerReader.SessionId;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            return respond(request, cancellationToken);
        }
    }

    private static Task<HttpResponseMessage> Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        });

    private static Task<HttpResponseMessage> Text(string body) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    private static object TaskBody(object? id = null, object? status = null, object? agentSessionId = null,
        object? sessionId = null, object? sessionStatus = null) => new
    {
        summary = new { id = id ?? TaskId, agentSessionId = agentSessionId ?? SessionId, status = status ?? "Working" },
        session = new { sessionId = sessionId ?? SessionId, status = sessionStatus ?? "Running" },
    };

    private static async Task<TaskDetailRead> ReadTask(Func<Task<HttpResponseMessage>> respond)
    {
        using var reader = new HttpTaskOwnerReader(Api, Token, new Handler((_, _) => respond()));
        return await reader.ReadTaskAsync(TaskId.ToString("D"), Deadline, CancellationToken.None);
    }

    private static async Task<AssignmentRead> ReadAssignment(Func<Task<HttpResponseMessage>> respond)
    {
        using var reader = new HttpTaskOwnerReader(Api, Token, new Handler((_, _) => respond()));
        return await reader.ReadAssignmentAsync(Deadline, CancellationToken.None);
    }

    [Test]
    [Arguments(Api)]
    [Arguments(Api + "/")]
    public async Task the_token_travels_only_in_the_task_token_header(string api)
    {
        var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("current-assignment", StringComparison.Ordinal)
            ? Json(new { taskId = TaskId, attempt = 1, state = "Working" })
            : Json(TaskBody()));
        using var reader = new HttpTaskOwnerReader(api, Token, handler);

        (await reader.ReadAssignmentAsync(Deadline, CancellationToken.None)).ShouldBe(AssignmentRead.Assigned(TaskId, 1));
        (await reader.ReadTaskAsync(TaskId.ToString("D"), Deadline, CancellationToken.None))
            .ShouldBe(TaskDetailRead.Of("Working", SessionId, "Running"));

        handler.Requests.Select(request => request.RequestUri!.AbsoluteUri).ShouldBe(
            [Api + "/api/agent-tasks/current-assignment", Api + "/api/agent-tasks/" + TaskId.ToString("D")]);
        foreach (var request in handler.Requests)
        {
            request.Method.ShouldBe(HttpMethod.Get);
            request.Headers.GetValues(HttpTaskOwnerReader.TokenHeader).ShouldBe([Token]);
            request.RequestUri!.AbsoluteUri.ShouldNotContain(Token);
            request.Headers.Where(header => header.Key != HttpTaskOwnerReader.TokenHeader)
                .SelectMany(header => header.Value).ShouldAllBe(value => !value.Contains(Token));
            request.Content.ShouldBeNull();
        }
    }

    [Test]
    public void endpoint_and_credential_presence_follow_the_environment()
    {
        using (var reader = new HttpTaskOwnerReader(Api, Token))
        {
            reader.HasApi.ShouldBeTrue();
            reader.HasAssignmentEndpoint.ShouldBeTrue();
            reader.HasCredential.ShouldBeTrue();
        }
        using (var reader = new HttpTaskOwnerReader("ftp://owner.invalid", " "))
        {
            reader.HasApi.ShouldBeTrue();
            reader.HasAssignmentEndpoint.ShouldBeFalse("only http and https form the assignment endpoint");
            reader.HasCredential.ShouldBeFalse();
        }
        using (var reader = new HttpTaskOwnerReader(null, null))
        {
            reader.HasApi.ShouldBeFalse();
            reader.HasAssignmentEndpoint.ShouldBeFalse();
            reader.HasCredential.ShouldBeFalse();
        }
    }

    [Test]
    public async Task assignment_bodies_parse_into_an_assignment_a_bare_state_or_invalid()
    {
        (await ReadAssignment(() => Json(new { taskId = TaskId, attempt = 3, state = "Blocked" })))
            .ShouldBe(AssignmentRead.Assigned(TaskId, 3, "Blocked"));
        foreach (var state in new[] { "ended", "unassigned", "not-applicable" })
            (await ReadAssignment(() => Json(new { taskId = (Guid?)null, attempt = (int?)null, state }))).ShouldBe(AssignmentRead.Bare(state));

        var invalid = AssignmentRead.Failed(OwnerReadFault.Invalid);
        foreach (var body in new object[]
        {
            new { taskId = TaskId, attempt = 1, state = "ended" },
            new { taskId = (Guid?)null, attempt = (int?)null, state = "Working" },
            new { taskId = Guid.Empty, attempt = 1, state = "Working" },
            new { taskId = TaskId, attempt = 0, state = "Working" },
            new { taskId = TaskId, attempt = 1, state = "Paused" },
            new { taskId = TaskId, state = "Working" },
            new[] { 1, 2 },
        })
            (await ReadAssignment(() => Json(body))).ShouldBe(invalid, JsonSerializer.Serialize(body));
        (await ReadAssignment(() => Text("{not json"))).ShouldBe(invalid);
    }

    [Test]
    public async Task assignment_faults_name_the_status_timeout_or_transport()
    {
        (await ReadAssignment(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))))
            .ShouldBe(AssignmentRead.HttpStatus(HttpStatusCode.InternalServerError));
        (await ReadAssignment(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent))))
            .ShouldBe(AssignmentRead.HttpStatus(HttpStatusCode.NoContent));
        (await ReadAssignment(() => throw new TaskCanceledException("synthetic assignment timeout")))
            .ShouldBe(AssignmentRead.Failed(OwnerReadFault.Timeout));
        (await ReadAssignment(() => throw new HttpRequestException("synthetic connection reset",
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset))))
            .ShouldBe(AssignmentRead.Failed(OwnerReadFault.Transport));
        (await ReadAssignment(() => throw new IOException("synthetic read failure")))
            .ShouldBe(AssignmentRead.Failed(OwnerReadFault.Transport));

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        using var reader = new HttpTaskOwnerReader(Api, Token, new Handler((_, token) => Task.FromCanceled<HttpResponseMessage>(token)));
        await Should.ThrowAsync<OperationCanceledException>(() => reader.ReadAssignmentAsync(Deadline, canceled.Token));
    }

    [Test]
    public async Task task_bodies_parse_identity_status_and_session_in_the_guard_order()
    {
        (await ReadTask(() => Json(TaskBody(status: "Succeeded", sessionStatus: "Stopped"))))
            .ShouldBe(TaskDetailRead.Of("Succeeded", SessionId, "Stopped"));
        (await ReadTask(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))))
            .ShouldBe(TaskDetailRead.Failed("http 500"));
        (await ReadTask(() => Json(TaskBody(id: Guid.Empty))))
            .ShouldBe(TaskDetailRead.Failed("invalid task identity or status in response"));
        (await ReadTask(() => Json(new { summary = new { id = TaskId } })))
            .ShouldBe(TaskDetailRead.Failed("invalid task identity or status in response"));
        (await ReadTask(() => Json(TaskBody(sessionId: Guid.Empty)))).ShouldBe(TaskDetailRead.Of("Working", SessionId, null)
            with { SessionFailure = "invalid session identity or status in response" });
        (await ReadTask(() => Json(new { summary = new { id = TaskId, status = "Working" } })))
            .ShouldBe(TaskDetailRead.Of("Working", null, null));

        // A malformed later field keeps its own failure; the task status stays readable.
        var malformed = await ReadTask(() => Json(TaskBody(status: "Canceled", agentSessionId: 7)));
        malformed.TaskStatus.ShouldBe("Canceled");
        malformed.BoundSessionId.ShouldBeNull();
        malformed.BoundSessionFailure.ShouldNotBeNull().ShouldStartWith("InvalidOperationException: ");
        var malformedSession = await ReadTask(() => Json(TaskBody(sessionStatus: 7)));
        malformedSession.SessionFailure.ShouldNotBeNull().ShouldStartWith("InvalidOperationException: ");

        (await ReadTask(() => Text("{not json"))).Failure.ShouldNotBeNull().ShouldStartWith("Json");
    }

    [Test]
    public async Task task_read_failures_redact_the_token_and_time_out_at_the_deadline()
    {
        var failed = await ReadTask(() => throw new IOException("synthetic owner response read failed " + Token));
        failed.ShouldBe(TaskDetailRead.Failed("IOException: synthetic owner response read failed [redacted]"));

        var spans = new ConcurrentQueue<TimeSpan>();
        var deadlineIssued = new TaskCompletionSource<CancellationTokenSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new HttpTaskOwnerReader(Api, Token, new Handler(async (_, token) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { held.TrySetResult(); throw; }
            throw new InvalidOperationException("held request unexpectedly completed");
        }), deadline: (span, token) =>
        {
            spans.Enqueue(span);
            var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadlineIssued.TrySetResult(source);
            return source;
        });
        var read = reader.ReadTaskAsync(TaskId.ToString("D"), Deadline, CancellationToken.None);
        (await deadlineIssued.Task.WaitAsync(TimeSpan.FromMinutes(1))).Cancel();

        (await read.WaitAsync(TimeSpan.FromMinutes(1))).ShouldBe(TaskDetailRead.Failed("timeout after 12s"));
        held.Task.IsCompleted.ShouldBeTrue("the held request observed the deadline");
        spans.ShouldBe([Deadline]);
    }
}
