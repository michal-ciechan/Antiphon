using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// CARD-2407: a capability probe that got no answer (nothing listening during a runner restart, a
/// 5xx from a stalled runner, a broken body) is not a negative answer. It must not replace a
/// last-known-good snapshot, must not be cached for the 5 minute TTL, and with no snapshot it defers
/// the launch as a failed probe instead of refusing it as "does not advertise sessionGenerationV1".
/// A runner that answers 404 (no capabilities endpoint) or a null body (CARD-0395) still refuses.
/// </summary>
[Category("Unit")]
public class RunnerCapabilityProbeFailureCacheTests
{
    [Test]
    [Arguments("refused")]
    [Arguments("http-503")]
    [Arguments("bad-body")]
    public async Task C2407_A_failed_refresh_keeps_the_last_good_snapshot(string failure)
    {
        var sessionId = Guid.NewGuid();
        var failing = false;
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath == "/capabilities"
            ? failing ? Fail(failure) : Json(FullCapabilities())
            : Started(sessionId));
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-14T16:00:00Z"));
        var client = Client(handler, clock);

        await client.StartAsync(sessionId, GenerationSpec(), CancellationToken.None);

        // The snapshot goes stale while the runner is stalled or restarting: the next launch uses the
        // snapshot and refreshes it in the background, and that refresh gets no answer.
        failing = true;
        clock.Advance(TimeSpan.FromMinutes(6));
        await client.StartAsync(sessionId, GenerationSpec(), CancellationToken.None);
        await client.CapabilityProbeSettledAsync();
        var probesAfterRefresh = handler.Count("/capabilities");

        // The failed refresh neither replaced the snapshot with "nothing advertised" nor held for the TTL.
        await client.StartAsync(sessionId, GenerationSpec(), CancellationToken.None);
        await client.CapabilityProbeSettledAsync();
        handler.Count("/capabilities").ShouldBeGreaterThan(probesAfterRefresh, "a failed refresh is probed again by the next caller");
        handler.Count("/sessions").ShouldBe(3);
    }

    [Test]
    [Arguments("refused", "refused")]
    [Arguments("http-503", "http-503")]
    [Arguments("bad-body", "bad-body")]
    public async Task C2407_A_failed_first_probe_defers_as_probe_failed_and_never_says_absent(string failure, string reason)
    {
        var sessionId = Guid.NewGuid();
        var failing = true;
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath == "/capabilities"
            ? failing ? Fail(failure) : Json(FullCapabilities())
            : Started(sessionId));
        var client = Client(handler, new FakeTimeProvider(DateTimeOffset.Parse("2026-12-14T16:00:00Z")));

        var deferred = await Should.ThrowAsync<RunnerLaunchDeferredException>(() =>
            client.StartAsync(sessionId, GenerationSpec(), CancellationToken.None));

        deferred.Reason.ShouldBe(reason);
        deferred.Message.ShouldNotContain("does not advertise");
        handler.Count("/sessions").ShouldBe(0, "nothing is POSTed without a capability answer");

        // The runner answers again seconds later (the clock has not moved): the failure was not
        // cached for the TTL, so the very next launch probes and starts.
        failing = false;
        await client.StartAsync(sessionId, GenerationSpec(), CancellationToken.None);
        handler.Count("/sessions").ShouldBe(1);
    }

    [Test]
    [Arguments("http-404")]
    [Arguments("null-body")]
    public async Task C2407_A_old_runner_answer_still_refuses_after_a_good_snapshot(string answer)
    {
        var sessionId = Guid.NewGuid();
        var old = false;
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath == "/capabilities"
            ? old ? OldRunner(answer) : Json(FullCapabilities())
            : Started(sessionId));
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-14T16:00:00Z"));
        var client = Client(handler, clock);
        await client.StartAsync(sessionId, GenerationSpec(), CancellationToken.None);

        // An old runner replaced the modern one: 404 (no endpoint) or a null body (CARD-0395) is its
        // answer, so the snapshot is replaced. The read that finds the snapshot stale starts the
        // refresh (its own result depends on how fast the refresh finishes, so it is not asserted).
        old = true;
        clock.Advance(TimeSpan.FromMinutes(6));
        await client.ReadLaunchCapabilitiesAsync(CancellationToken.None);
        await client.CapabilityProbeSettledAsync();

        var refused = await Should.ThrowAsync<RunnerCapabilityMismatchException>(() =>
            client.StartAsync(sessionId, GenerationSpec(), CancellationToken.None));
        refused.Message.ShouldContain("does not advertise");
        handler.Count("/sessions").ShouldBe(1);
    }

    private static HttpResponseMessage Fail(string failure) => failure switch
    {
        "refused" => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (runner.test:17204)"),
        "http-503" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        "bad-body" => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ptyBackend\":\"Inbox", Encoding.UTF8, "application/json"),
        },
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };

    private static HttpResponseMessage OldRunner(string answer) => answer == "http-404"
        ? new HttpResponseMessage(HttpStatusCode.NotFound)
        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null", Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Started(Guid sessionId) =>
        Json(new RunnerSessionDto(sessionId, 1, DateTime.UtcNow, "Running", null, "", 0,
            AcceptedStartedAt: GenerationSpec().AcceptedStartedAt));

    private static AgentLaunchSpec GenerationSpec() =>
        new("fake", AgentKind.Raw, "cmd", [], new Dictionary<string, string>(), Path.GetTempPath(), 120, 30)
        {
            AcceptedStartedAt = SessionGeneration.Normalize(new DateTime(2026, 12, 14, 16, 0, 0, DateTimeKind.Utc)),
        };

    private static RunnerCapabilitiesDto FullCapabilities() =>
        new("InboxConhost", "inbox", "test", false,
            SessionBackends: [SessionBackends.PtyHost, SessionBackends.Herdr],
            Features: [RunnerCapabilityFeatures.SessionGenerationV1, RunnerCapabilityFeatures.HerdrNamedTabPlacement]);

    private static SessionRunnerHttpClient Client(StubHandler handler, TimeProvider clock) =>
        new(new HttpClient(handler), new StubFactory(),
            Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.test" }))
        {
            CapabilityTtlClock = clock,
        };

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

        public int Count(string prefix)
        {
            lock (_paths)
                return _paths.Count(p => p.StartsWith(prefix, StringComparison.Ordinal));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_paths)
                _paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(response(request));
        }
    }
}
