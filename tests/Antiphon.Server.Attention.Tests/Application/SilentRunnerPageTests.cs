using System.Net;
using System.Net.Http.Json;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.AttentionServiceFixture;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class SilentRunnerPageTests
{
    private readonly FakeTimeProvider _clock = new();
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task Hold()
    {
        _asked.TrySetResult();
        return _release.Task;
    }

    // The runner is held indefinitely. Charge the request the whole budget if it reaches the wire,
    // then release and join it. Host load and database setup consume no runner time.
    private async Task<T> AnswerAsync<T>(Task<T> page)
    {
        var start = _clock.GetTimestamp();
        await Task.WhenAny(page, _asked.Task);
        if (_asked.Task.IsCompleted)
            _clock.Advance(TimeSpan.FromMilliseconds(200));
        _release.SetResult();
        var answer = await page;
        _clock.GetElapsedTime(start).ShouldBeLessThan(TimeSpan.FromMilliseconds(200));
        _asked.Task.IsCompleted.ShouldBeFalse("a page must never ask the runner");
        return answer;
    }

    [Test]
    public async Task Attention_answers_while_the_desktop_list_is_silent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var local = new FakeRunnerClient { Listed = Hold };
        var directory = new PhoneHomeRunnerDirectory(local, Options.Create(new PhoneHomeRunnerSettings()),
            services.GetRequiredService<IServiceScopeFactory>(), _clock);
        var service = BuildService(new RoutingSessionRunnerClient(directory, _clock), timeProvider: _clock, db: db);

        var feed = await AnswerAsync(service.GetAsync(default));

        feed.RunnerConsulted.ShouldBeFalse();
        feed.Items.ShouldContain(i => i.Kind == AttentionKind.RunnerUnavailable && i.ConditionKey == "runner-unavailable:desktop");
        feed.Items.ShouldNotContain(i => i.Kind == AttentionKind.SessionDisagreement);
    }

    [Test]
    public async Task Pipeline_answers_while_the_desktop_capabilities_are_silent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var local = new PhoneHomeTestHost.RecordingLocalClient { ReadCapabilitiesAsync = async _ => { await Hold(); return null; } };
        var directory = new PhoneHomeRunnerDirectory(local, Options.Create(new PhoneHomeRunnerSettings()),
            services.GetRequiredService<IServiceScopeFactory>(), _clock);
        var options = Options.Create(new DelegationSettings());
        var service = new AgentTaskPipelineStatusService(new AgentTaskPipelineStatusStore(db), options,
            new AreaMapLoader(options, NullLogger<AreaMapLoader>.Instance), _clock, directory: directory);

        var pipeline = await AnswerAsync(service.GetAsync(default));

        var desktop = pipeline.Runners.Single(r => r.RunnerId == "desktop");
        desktop.Available.ShouldBeFalse();
        desktop.DispatchEligible.ShouldBeFalse();
        desktop.Stale.ShouldBeTrue();
        desktop.UnavailableReason.ShouldBe("unreachable");
    }

    [Test]
    public async Task Both_pages_share_the_background_polls_backoff_and_recovery()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var wire = new RunnerWire();
        using var http = new DesktopRunnerHostPollClient(wire, Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.test" }));
        var local = new FakeRunnerClient { Listed = Hold };
        var directory = new PhoneHomeRunnerDirectory(local, Options.Create(new PhoneHomeRunnerSettings()),
            services.GetRequiredService<IServiceScopeFactory>(), _clock, desktopHostPoll: http);
        var options = Options.Create(new DelegationSettings());
        var attention = BuildService(new RoutingSessionRunnerClient(directory, _clock), timeProvider: _clock, db: db);
        var pipeline = new AgentTaskPipelineStatusService(new AgentTaskPipelineStatusStore(db), options,
            new AreaMapLoader(options, NullLogger<AreaMapLoader>.Instance), _clock, directory: directory);
        var settings = new HostStatsSettings();
        using var poll = new HostStatsPollService(directory, new HostStatsCache(settings, _clock),
            new HostStatsFixture.EmptyCounters(), new MockEventBus(), Options.Create(settings), _clock,
            NullLogger<HostStatsPollService>.Instance);

        var first = _clock.GetUtcNow();
        await poll.TickOnceAsync();
        var original = wire.Session;
        (await attention.GetAsync(default)).Items.ShouldContain(i =>
            i.Kind == AttentionKind.SessionDisagreement && i.SessionId == original);
        (await pipeline.GetAsync(default)).Runners.Single().DispatchEligible.ShouldBeTrue();

        wire.Silent = true;
        _clock.Advance(TimeSpan.FromSeconds(5));
        var held = poll.TickOnceAsync();
        held.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromSeconds(2));
        await held;
        var down = await attention.GetAsync(default);
        down.RunnerConsulted.ShouldBeFalse();
        down.Items.ShouldNotContain(i => i.Kind == AttentionKind.SessionDisagreement || i.Kind == AttentionKind.DeadSession);
        down.Items.Single(i => i.Kind == AttentionKind.RunnerUnavailable).Headline.ShouldContain("7 seconds ago");
        var offline = (await pipeline.GetAsync(default)).Runners.Single();
        offline.Platform.ShouldBe("windows");
        offline.PlatformObservedAt.ShouldBe(first);
        offline.UnavailableReason.ShouldBe("unreachable");
        offline.AcceptingNewWork.ShouldBeFalse();

        _clock.Advance(TimeSpan.FromSeconds(3));
        await poll.TickOnceAsync();
        wire.Lists.ShouldBe(2);
        wire.Probes.ShouldBe(2);
        _clock.Advance(TimeSpan.FromSeconds(5));
        held = poll.TickOnceAsync();
        _clock.Advance(TimeSpan.FromSeconds(2));
        await held;
        wire.Lists.ShouldBe(3);
        wire.Probes.ShouldBe(3);

        wire.Silent = false;
        wire.Session = Guid.NewGuid();
        _clock.Advance(TimeSpan.FromSeconds(8));
        await poll.TickOnceAsync();
        wire.Lists.ShouldBe(3, "the second pause grows past ten seconds");
        wire.Probes.ShouldBe(3);
        _clock.Advance(TimeSpan.FromSeconds(5));
        await poll.TickOnceAsync();
        var recovered = await attention.GetAsync(default);
        recovered.RunnerConsulted.ShouldBeTrue();
        recovered.Items.ShouldNotContain(i => i.Kind == AttentionKind.RunnerUnavailable || i.SessionId == original);
        recovered.Items.Single(i => i.Kind == AttentionKind.SessionDisagreement).SessionId.ShouldBe(wire.Session);
        var current = (await pipeline.GetAsync(default)).Runners.Single();
        current.PlatformObservedAt.ShouldBe(_clock.GetUtcNow());
        current.AcceptingNewWork.ShouldBeTrue();
        _clock.Advance(TimeSpan.FromSeconds(5));
        await poll.TickOnceAsync();
        wire.Lists.ShouldBe(5, "success resumes normal polling");
        wire.Probes.ShouldBe(5);
        _clock.Advance(TimeSpan.FromSeconds(15));
        (await attention.GetAsync(default)).Items.ShouldNotContain(i => i.Kind == AttentionKind.SessionDisagreement);
        (await pipeline.GetAsync(default)).Runners.Single().Available.ShouldBeFalse();
    }

    private sealed class RunnerWire : HttpMessageHandler, IHttpClientFactory
    {
        public bool Silent;
        public int Lists;
        public int Probes;
        public Guid Session = Guid.NewGuid();
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/host-stats")
                return new(HttpStatusCode.NotFound);
            if (path == "/sessions") Lists++;
            else if (path == "/capabilities") Probes++;
            else throw new InvalidOperationException(path);
            if (Silent)
                await Task.Delay(Timeout.Infinite, ct);

            return new(HttpStatusCode.OK)
            {
                Content = path == "/sessions"
                    ? JsonContent.Create(new[] { new RunnerSessionDto(Session, 1, DateTime.UnixEpoch, "Running", null, "Unknown", 0) })
                    : JsonContent.Create(new RunnerCapabilitiesDto("test", "test", "test", false,
                        Features: [RunnerPlatformWire.Feature], Platform: "windows")),
            };
        }
    }
}
