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
using Polly.RateLimiting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// CARD-2407: while a build loads the desktop the session runner stalls for 10-12 s and the
/// server's capability probe fails. The cache used to store that failure as "no capabilities" for
/// the whole 5-minute TTL, so every launch read "does not advertise sessionGenerationV1. Rebuild
/// and restart it" and the always-on agent's restart ladder ran out. A failed probe now keeps the
/// last-known-good snapshot, is retried after a short failure TTL, and with no snapshot is a
/// transient "capabilities unavailable" error, never a missing feature.
/// </summary>
[Category("Unit")]
public class SessionRunnerCapabilityCacheTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FailureTtl = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments(Failure.Limiter)]
    [Arguments(Failure.Refused)]
    [Arguments(Failure.Http503)]
    public async Task C2407_A_failed_refresh_keeps_the_last_good_snapshot_and_launches(Failure failure)
    {
        var clock = new FakeTimeProvider();
        var handler = new RunnerStub();
        var client = Client(handler, clock);

        await client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None);
        handler.CapabilityReads.ShouldBe(1);

        // The snapshot is due; the runner stalls and the refresh fails.
        clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        handler.Failing = failure;
        await client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None);
        await client.CapabilityProbeTask;
        handler.CapabilityReads.ShouldBeGreaterThanOrEqualTo(2, "the due snapshot was refreshed, and the refresh failed");

        // The failed refresh did not replace the last-good snapshot with "no capabilities".
        await client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None);
        handler.SessionPosts.ShouldBe(3);
    }

    [Test]
    [Arguments(Failure.Refused, "refused")]
    [Arguments(Failure.Http503, "http-503")]
    public async Task C2407_A_failed_first_probe_is_unavailable_not_missing_and_recovers_at_once(Failure failure, string reason)
    {
        var clock = new FakeTimeProvider();
        var handler = new RunnerStub { Failing = failure };
        var client = Client(handler, clock);

        var unavailable = await Should.ThrowAsync<ServiceUnavailableException>(() =>
            client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None));

        unavailable.ShouldNotBeOfType<RunnerLaunchDeferredException>();
        unavailable.Code.ShouldBe(SessionRunnerHttpClient.CapabilitiesUnavailableCode);
        unavailable.Message.ShouldContain($"capabilities unavailable (probe failed: {reason})");
        unavailable.Message.ShouldNotContain("does not advertise");
        unavailable.Message.ShouldNotContain("Rebuild");
        unavailable.InnerException.ShouldBeOfType<HttpRequestException>(
            "the restart policy charges an HttpRequestException cause as infrastructure, not a failed resume");
        handler.SessionPosts.ShouldBe(0, "nothing is POSTed before the capability answer");

        // The runner recovers. With no snapshot the next launch probes again at once; it does not
        // wait out the failure TTL, let alone the 5-minute TTL.
        handler.Failing = Failure.None;
        await client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None);
        handler.CapabilityReads.ShouldBe(2);
        handler.SessionPosts.ShouldBe(1);
    }

    [Test]
    public async Task C2407_A_failed_refresh_is_retried_after_the_failure_ttl_not_a_whole_ttl()
    {
        var clock = new FakeTimeProvider();
        var handler = new RunnerStub();
        var client = Client(handler, clock);
        await client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None);

        clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        handler.Failing = Failure.Http503;
        await client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None);
        await client.CapabilityProbeTask;
        handler.CapabilityReads.ShouldBe(2);

        // Inside the failure TTL the last-good snapshot answers without another probe.
        handler.Failing = Failure.None;
        await client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None);
        handler.CapabilityReads.ShouldBe(2);

        // Seconds later, not five minutes later, the next launch refreshes it.
        clock.Advance(FailureTtl);
        await client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None);
        await client.CapabilityProbeTask;
        handler.CapabilityReads.ShouldBe(3);
        handler.SessionPosts.ShouldBe(4);
    }

    [Test]
    public async Task C2407_A_runner_that_answers_without_the_feature_is_still_refused_as_not_advertised()
    {
        var clock = new FakeTimeProvider();
        var handler = new RunnerStub { Features = [] };
        var client = Client(handler, clock);

        var refused = await Should.ThrowAsync<RunnerCapabilityMismatchException>(() =>
            client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None));

        refused.Message.ShouldContain($"does not advertise {RunnerCapabilityFeatures.SessionGenerationV1}");
        refused.Message.ShouldContain("built from 0123456");
        handler.SessionPosts.ShouldBe(0);
    }

    [Test]
    public async Task C2407_A_successful_refresh_without_the_feature_replaces_the_last_good_snapshot()
    {
        var clock = new FakeTimeProvider();
        var handler = new RunnerStub();
        var client = Client(handler, clock);
        await client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None);

        // A real answer is evidence: a runner rebuilt without the feature is refused once the
        // refresh lands. Only a failed probe keeps the last-good snapshot.
        clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        handler.Features = [];
        await client.ReadLaunchCapabilitiesAsync(CancellationToken.None);
        await client.CapabilityProbeTask;
        handler.CapabilityReads.ShouldBe(2);

        await Should.ThrowAsync<RunnerCapabilityMismatchException>(() =>
            client.StartAsync(SessionId, GenerationSpec(), CancellationToken.None));
        handler.SessionPosts.ShouldBe(1);
    }

    public enum Failure
    {
        None,
        Limiter,
        Refused,
        Http503,
    }

    private static readonly Guid SessionId = Guid.NewGuid();

    private static readonly DateTime Generation =
        SessionGeneration.Normalize(new DateTime(2026, 12, 14, 16, 26, 0, DateTimeKind.Utc));

    private static AgentLaunchSpec GenerationSpec() =>
        new("fake", AgentKind.Raw, "cmd", [], new Dictionary<string, string>(), Path.GetTempPath(), 120, 30,
            AcceptedStartedAt: Generation);

    private static SessionRunnerHttpClient Client(RunnerStub handler, TimeProvider clock) =>
        new(new HttpClient(handler), new StubFactory(),
            Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.test" }), time: clock);

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Encoding.UTF8, "application/json"),
    };

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    /// <summary>A desktop runner whose /capabilities answer can fail the way a stalled or restarting runner does.</summary>
    private sealed class RunnerStub : HttpMessageHandler
    {
        private int _capabilityReads;
        private int _sessionPosts;

        public volatile Failure Failing;
        public IReadOnlyList<string> Features { get; set; } = [RunnerCapabilityFeatures.SessionGenerationV1];
        public int CapabilityReads => Volatile.Read(ref _capabilityReads);
        public int SessionPosts => Volatile.Read(ref _sessionPosts);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/capabilities")
            {
                Interlocked.Increment(ref _capabilityReads);
                return Task.FromResult(Failing switch
                {
                    // The exact shape AdmittedReadHandler throws for a RateLimiterRejectedException.
                    Failure.Limiter => throw new HttpRequestException("The read attempt limit was reached.", new RateLimiterRejectedException()),
                    Failure.Refused => throw new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made."),
                    Failure.Http503 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    _ => Json(new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false,
                        Build: new RunnerBuildDto("1.0.0+0123456789012345678901234567890123456789",
                            "0123456789012345678901234567890123456789", DateTime.UnixEpoch, DateTime.UnixEpoch),
                        Features: Features)),
                });
            }

            Interlocked.Increment(ref _sessionPosts);
            return Task.FromResult(Json(new RunnerSessionDto(
                SessionId, 1, DateTime.UtcNow, "Running", null, "", 0, AcceptedStartedAt: Generation)));
        }
    }
}
