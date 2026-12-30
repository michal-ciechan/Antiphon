using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;
using Polly.RateLimiting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// CARD-2445: a launch-time runner read refused by the server's shared read limiter (QueueLimit 0)
/// is a transient refusal, never evidence. The capability probe retries with bounded backoff and,
/// still refused, defers the launch retryably before any POST instead of concluding the runner lacks
/// sessionGenerationV1 / herdrNamedTabPlacement / herdr. Started-session reads (readiness snapshots,
/// text, sequence) retry the same way instead of throwing out of Claude's startup check.
/// </summary>
[Category("Unit")]
public class RunnerLaunchReadRefusalTests
{
    private static HttpRequestException LimiterRefusal() =>
        // The exact shape AdmittedReadHandler throws for a RateLimiterRejectedException.
        new("The read attempt limit was reached.", new RateLimiterRejectedException());

    [Test]
    [Arguments("generation")]
    [Arguments("named-tab")]
    [Arguments("herdr-backend")]
    public async Task C2445_A_capability_probe_refused_once_then_allowed_still_launches(string gate)
    {
        var sessionId = Guid.NewGuid();
        var refusals = 1;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/capabilities")
            {
                if (refusals-- > 0)
                    throw LimiterRefusal();
                return Json(FullCapabilities());
            }

            return Json(new RunnerSessionDto(sessionId, 1, DateTime.UtcNow, "Running", null, "", 0,
                AcceptedStartedAt: SpecFor(gate).AcceptedStartedAt,
                Backend: gate == "generation" ? null : SessionBackends.Herdr));
        });
        var client = Client(handler);

        await client.StartAsync(sessionId, SpecFor(gate), CancellationToken.None);

        handler.Paths.Count(p => p == "/capabilities").ShouldBe(2);
        handler.Paths.ShouldContain(p => p.StartsWith("/sessions", StringComparison.Ordinal));
    }

    [Test]
    [Arguments("generation")]
    [Arguments("named-tab")]
    [Arguments("herdr-backend")]
    public async Task C2445_A_capability_probe_refused_always_defers_the_launch_retryably_and_never_says_absent(string gate)
    {
        var sessionId = Guid.NewGuid();
        var refusing = true;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/capabilities")
                return refusing ? throw LimiterRefusal() : Json(FullCapabilities());
            return Json(new RunnerSessionDto(sessionId, 1, DateTime.UtcNow, "Running", null, "", 0,
                AcceptedStartedAt: SpecFor(gate).AcceptedStartedAt,
                Backend: gate == "generation" ? null : SessionBackends.Herdr));
        });
        var client = Client(handler);

        var deferred = await Should.ThrowAsync<RunnerLaunchDeferredException>(() =>
            client.StartAsync(sessionId, SpecFor(gate), CancellationToken.None));

        deferred.Code.ShouldBe(RunnerLaunchDeferredException.ProblemCode);
        deferred.Reason.ShouldBe("limiter");
        deferred.Message.ShouldNotContain("does not advertise");
        deferred.Message.ShouldNotContain("cannot host");
        handler.Paths.Count(p => p == "/capabilities").ShouldBeGreaterThan(1, "the refused probe is retried");
        handler.Paths.ShouldAllBe(p => p == "/capabilities", "nothing is POSTed before the capability answer");

        // A refused probe does not poison the capability cache for its TTL: the next launch probes again.
        refusing = false;
        await client.StartAsync(sessionId, SpecFor(gate), CancellationToken.None);
        handler.Paths.ShouldContain(p => p.StartsWith("/sessions", StringComparison.Ordinal));
    }

    [Test]
    public async Task C2445_A_definite_capability_answer_still_refuses_without_retry()
    {
        var sessionId = Guid.NewGuid();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath == "/capabilities"
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Json(new RunnerSessionDto(sessionId, 1, DateTime.UtcNow, "Running", null, "", 0)));
        var client = Client(handler);

        await Should.ThrowAsync<RunnerCapabilityMismatchException>(() =>
            client.StartAsync(sessionId, SpecFor("generation"), CancellationToken.None));
        handler.Paths.ShouldBe(["/capabilities"]);
    }

    [Test]
    [Arguments("screen")]
    [Arguments("text")]
    [Arguments("sequence")]
    public async Task C2445_A_started_session_read_refused_twice_then_allowed_returns_the_answer(string read)
    {
        var client = new RefusingReadClient { Refusals = 2 };
        var session = await StartedAsync(client);

        switch (read)
        {
            case "screen":
                (await session.SnapshotScreenAsync(CancellationToken.None)).ShouldBe(RefusingReadClient.Screen);
                break;
            case "text":
                (await session.SnapshotTextAsync(CancellationToken.None)).ShouldBe(RefusingReadClient.Raw);
                break;
            default:
                (await session.GetLastSequenceAsync(CancellationToken.None)).ShouldBe(RefusingReadClient.Sequence);
                break;
        }

        client.Reads.ShouldBe(3);
        session.StopWatching();
    }

    [Test]
    public async Task C2445_A_started_session_read_refused_always_names_the_refusal()
    {
        var client = new RefusingReadClient { Refusals = int.MaxValue };
        var session = await StartedAsync(client);

        var refused = await Should.ThrowAsync<RunnerReadRefusedException>(() =>
            session.SnapshotScreenAsync(CancellationToken.None));

        refused.Reason.ShouldBe("limiter");
        refused.Message.ShouldContain("refused by the server's read limit");
        refused.InnerException.ShouldBeOfType<HttpRequestException>();
        client.Reads.ShouldBeGreaterThan(1);
        session.StopWatching();
    }

    [Test]
    public async Task C2445_Claude_startup_readiness_survives_a_refused_snapshot_read()
    {
        var client = new RefusingReadClient { Refusals = 1 };
        var session = await StartedAsync(client);
        var options = new ClaudeReadinessOptions(
            new ComposerProbeOptions(TimeSpan.Zero, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(500)),
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10));

        var result = await ClaudeStartupReadiness.RunAsync(
            "probe", session.SnapshotScreenAsync, (_, _) => Task.CompletedTask, new ClaudeEffortIntent(),
            options, null, new TaskCompletionSource<int>().Task, CancellationToken.None);

        result.Outcome.ShouldBe(ClaudeReadinessOutcome.Ready);
        client.Reads.ShouldBe(2);
        session.StopWatching();
    }

    private static async Task<RunnerTerminalSession> StartedAsync(ISessionRunnerClient client)
    {
        var session = new RunnerTerminalSession(client);
        await session.StartAsync(new AgentLaunchSpec("fake", AgentKind.ClaudeCode, "claude", [],
            new Dictionary<string, string>(), Path.GetTempPath(), 120, 30, SessionId: Guid.NewGuid()),
            CancellationToken.None);
        return session;
    }

    private static AgentLaunchSpec SpecFor(string gate)
    {
        var generation = SessionGeneration.Normalize(new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc));
        var spec = new AgentLaunchSpec("fake", AgentKind.Raw, "cmd", [], new Dictionary<string, string>(),
            Path.GetTempPath(), 120, 30);
        return gate switch
        {
            "generation" => spec with { AcceptedStartedAt = generation },
            "named-tab" => spec with
            {
                Backend = SessionBackend.Herdr,
                Herdr = new HerdrLaunchOptions("none", "Antiphon", null, "g", TabLabel: "Orch"),
            },
            _ => spec with
            {
                Backend = SessionBackend.Herdr,
                Herdr = new HerdrLaunchOptions("none", "Antiphon", null, "g"),
            },
        };
    }

    private static RunnerCapabilitiesDto FullCapabilities() =>
        new("InboxConhost", "inbox", "test", false,
            SessionBackends: [SessionBackends.PtyHost, SessionBackends.Herdr],
            Features: [RunnerCapabilityFeatures.SessionGenerationV1, RunnerCapabilityFeatures.HerdrNamedTabPlacement]);

    private static SessionRunnerHttpClient Client(StubHandler handler) =>
        new(new HttpClient(handler), new StubFactory(),
            Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.test" }));

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Encoding.UTF8, "application/json"),
    };

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        private readonly List<string> _paths = [];

        public IReadOnlyList<string> Paths
        {
            get { lock (_paths) return _paths.ToList(); }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_paths)
                _paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(response(request));
        }
    }

    /// <summary>Refuses the first <see cref="Refusals"/> snapshot/buffer reads the way the shared limiter does.</summary>
    private sealed class RefusingReadClient : ISessionRunnerClient
    {
        public const string Screen = "> composer";
        public const string Raw = "raw output";
        public const long Sequence = 7;
        private int _reads;

        public int Refusals { get; set; }
        public int Reads => Volatile.Read(ref _reads);

        private void ReadOrRefuse()
        {
            if (Interlocked.Increment(ref _reads) <= Refusals)
                throw LimiterRefusal();
        }

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, 1, DateTime.UtcNow, "Running", null, AgentExitReason.Unknown, 0));

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

        // The exit watcher's read is not under test here; it always answers Running.
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, 1, DateTime.UtcNow, "Running", null, AgentExitReason.Unknown, Sequence));

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct)
        {
            ReadOrRefuse();
            return Task.FromResult(new SessionRunnerBufferDto(sessionId, Raw, Sequence));
        }

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct)
        {
            ReadOrRefuse();
            return Task.FromResult(new SessionRunnerSnapshotDto(sessionId, Raw, Screen, Sequence, DateTime.UtcNow));
        }

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => Task.CompletedTask;
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, 0));

        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
}
}
