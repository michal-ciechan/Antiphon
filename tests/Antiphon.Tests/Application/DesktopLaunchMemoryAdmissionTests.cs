using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1478. A fresh desktop memory sample below the operator floor holds a new local worker
/// before lease, claim, session, or launch. The floor stays off until an operator sets it.
/// </summary>
[Category("Integration")]
[NotInParallel]
public sealed class DesktopLaunchMemoryAdmissionTests
{
    [Test, Arguments(true), Arguments(false)]
    [Timeout(180_000)]
    public async Task Cold_dispatch_requires_fresh_memory_after_runner_recovers_during_backoff(
        bool refreshAnswers, CancellationToken ct)
    {
        var transport = new DesktopTransport();
        await using var world = await World.OpenAsync(floorMb: 6144, transport: transport);
        world.RecordDesktop(6145);
        world.Advance(TimeSpan.FromSeconds(16));
        using var poll = world.CreatePoll();
        await poll.TickOnceAsync(ct);
        transport.StatsReads.ShouldBe(1);

        world.Advance(TimeSpan.FromSeconds(1));
        transport.CapabilitiesAvailable = true;
        if (refreshAnswers)
            transport.Sample = World.MemorySample(world.Now, 6145);
        (await world.RunnerDirectory.DescribeAsync(null, ct))!.DispatchEligible.ShouldBeTrue();
        await poll.TickOnceAsync(ct);
        transport.StatsReads.ShouldBe(1, "the scheduled stats read is still in backoff");

        var task = await world.SeedQueuedAsync(platform: RequiredPlatform.Windows);
        await world.DispatchQueuedAsync(ct);

        (await world.ReloadAsync(task.Id)).Status.ShouldBe(
            refreshAnswers ? AgentTaskStatus.Dispatched : AgentTaskStatus.Queued);
        world.Sink.Count.ShouldBe(refreshAnswers ? 1 : 0);
        transport.StatsReads.ShouldBe(2, "admission makes one independent memory read");
        var holds = await world.MemoryHoldsAsync(task.Id);
        if (refreshAnswers)
            holds.ShouldBeEmpty();
        else
            holds.ShouldHaveSingleItem().ShouldBe(Hold("stale", world.SampleAt, null, 6144));
    }

    [Test]
    [Timeout(180_000)]
    public async Task Five_cold_memory_holds_spend_one_refresh_budget_before_warm_reuse(CancellationToken ct)
    {
        var transport = new DesktopTransport();
        await using var world = await World.OpenAsync(floorMb: 6144, transport: transport);
        world.RecordDesktop(6143);
        var cold = new List<AgentTask>();
        for (var i = 0; i < 5; i++)
        {
            cold.Add(await world.SeedQueuedAsync(directory: world.NewCheckout()));
            world.Advance(TimeSpan.FromMilliseconds(1));
        }
        await world.SeedWarmAsync(world.Checkout);
        var warm = await world.SeedQueuedAsync();
        var started = world.Now;
        transport.ReadStats = token =>
        {
            world.Advance(TimeSpan.FromSeconds(1));
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("the direct read must be cancelled at one second");
        };

        await world.DispatchQueuedAsync(ct);

        (await world.ReloadAsync(warm.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        foreach (var task in cold)
        {
            (await world.ReloadAsync(task.Id)).Status.ShouldBe(AgentTaskStatus.Queued);
            (await world.MemoryHoldsAsync(task.Id)).ShouldHaveSingleItem();
        }
        world.Sink.Count.ShouldBe(0, "only the warm task can run");
        (transport.StatsReads, world.Now - started).ShouldBe((1, TimeSpan.FromSeconds(1)));
    }

    [Test]
    [Timeout(180_000)]
    public async Task Spawn_refuses_an_older_high_reply_after_newer_low_memory_is_cached(CancellationToken ct)
    {
        var transport = new DesktopTransport();
        await using var world = await World.OpenAsync(floorMb: 6144, transport: transport);
        world.RecordDesktop(6143);
        // A live pin bypasses pre-claim admission. The different Claude effort forces a fresh spawn.
        var pinned = await world.SeedWarmAsync(world.Checkout, effort: "high");
        var task = await world.SeedQueuedAsync(pinnedAgentId: pinned);
        world.Advance(TimeSpan.FromSeconds(1));
        var staleHigh = World.MemorySample(world.Now, 7000);
        var pending = new TaskCompletionSource<RunnerHostStatsDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ReadStats = token =>
        {
            reading.TrySetResult();
            return pending.Task.WaitAsync(token);
        };

        var dispatch = world.DispatchQueuedAsync(ct);
        try
        {
            var first = await Task.WhenAny(reading.Task, dispatch).WaitAsync(ct);
            first.ShouldBeSameAs(reading.Task);
            world.Advance(TimeSpan.FromMilliseconds(1));
            world.RecordDesktop(6142);
        }
        finally
        {
            pending.TrySetResult(staleHigh);
            await dispatch;
        }

        world.Sink.Count.ShouldBe(0, "the latest sample is below the floor at the spawn check");
        (await world.ReloadAsync(task.Id)).Status.ShouldBe(AgentTaskStatus.Queued);
        (await world.MemoryHoldsAsync(task.Id)).ShouldHaveSingleItem()
            .ShouldBe(Hold("fresh", world.SampleAt, 6142, 6144));
        transport.StatsReads.ShouldBe(1);
    }

    [Test]
    [Timeout(180_000)]
    public async Task Low_memory_holds_before_launch(CancellationToken ct)
    {
        await using var world = await World.OpenAsync(floorMb: 6144);
        world.RecordDesktop(6143);
        var task = await world.SeedQueuedAsync();
        var token = task.ConcurrencyToken;

        await world.DispatchQueuedAsync(ct);

        world.Sink.Count.ShouldBe(0, "launch-count");
        var stored = await world.ReloadAsync(task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Queued);
        stored.ConcurrencyToken.ShouldBe(token);
        stored.AgentSessionId.ShouldBeNull();
        stored.WorktreePath.ShouldBeNull();
        stored.RunnerId.ShouldBeNull();
        var held = await world.HeldDetailsAsync(task.Id);
        held.Count.ShouldBe(1);
        held[0].ShouldBe(Hold("fresh", world.SampleAt, 6143, 6144));
        (await world.SessionCountAsync()).ShouldBe(0);
    }

    [Test]
    [Timeout(180_000)]
    public async Task Equality_and_above_admit(CancellationToken ct)
    {
        await using var world = await World.OpenAsync(floorMb: 6144);
        world.RecordDesktop(6144);
        var atFloor = await world.SeedQueuedAsync();

        await world.DispatchQueuedAsync(ct);

        world.Sink.Count.ShouldBe(1, "launch-count");
        (await world.ReloadAsync(atFloor.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        (await world.MemoryHoldsAsync(atFloor.Id)).ShouldBeEmpty();

        world.Advance(TimeSpan.FromSeconds(1));
        world.RecordDesktop(6145);
        var above = await world.SeedQueuedAsync(directory: world.NewCheckout());

        await world.DispatchQueuedAsync(ct);

        world.Sink.Count.ShouldBe(2, "launch-count");
        (await world.ReloadAsync(above.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        (await world.MemoryHoldsAsync(atFloor.Id)).ShouldBeEmpty();
        (await world.MemoryHoldsAsync(above.Id)).ShouldBeEmpty();
    }

    [Test]
    [Timeout(180_000)]
    public async Task Unknown_or_stale_is_held_when_enabled(CancellationToken ct)
    {
        await using var world = await World.OpenAsync(floorMb: 6144);
        var task = await world.SeedQueuedAsync();

        await world.DispatchQueuedAsync(ct);

        world.Sink.Count.ShouldBe(0, "launch-count");
        (await world.ReloadAsync(task.Id)).Status.ShouldBe(AgentTaskStatus.Queued);
        var unknown = await world.MemoryHoldsAsync(task.Id);
        unknown.Count.ShouldBe(1);
        unknown[0].ShouldBe(Hold("unknown", null, null, 6144));

        world.RecordDesktop(100);
        var sample = world.SampleAt;
        world.Advance(TimeSpan.FromMilliseconds(15001));
        await world.DispatchQueuedAsync(ct);

        world.Sink.Count.ShouldBe(0, "launch-count");
        (await world.ReloadAsync(task.Id)).Status.ShouldBe(AgentTaskStatus.Queued);
        var held = await world.MemoryHoldsAsync(task.Id);
        held.Count.ShouldBe(2);
        held[1].ShouldBe(Hold("stale", sample, null, 6144));
        held[1].ShouldNotContain("availableMb=100");
        held[1].ShouldNotContain("availableMb=0");
    }

    [Test]
    [Timeout(180_000)]
    public async Task Disabled_preserves_existing_behavior(CancellationToken ct)
    {
        await using var world = await World.OpenAsync(floorMb: 0);
        world.RecordDesktop(100);
        var task = await world.SeedQueuedAsync();

        await world.DispatchQueuedAsync(ct);

        world.Sink.Count.ShouldBe(1, "launch-count");
        (await world.ReloadAsync(task.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        (await world.MemoryHoldsAsync(task.Id)).ShouldBeEmpty();
    }

    [Test]
    [Timeout(180_000)]
    public async Task Recovery_releases_once_and_deduplicates_hold(CancellationToken ct)
    {
        await using var world = await World.OpenAsync(floorMb: 6144);
        world.RecordDesktop(6143);
        var sample = world.SampleAt;
        var task = await world.SeedQueuedAsync();

        await world.DispatchQueuedAsync(ct);
        await world.DispatchQueuedAsync(ct);

        world.Sink.Count.ShouldBe(0, "launch-count");
        (await world.ReloadAsync(task.Id)).Status.ShouldBe(AgentTaskStatus.Queued);
        var held = await world.MemoryHoldsAsync(task.Id);
        held.Count.ShouldBe(1);
        held[0].ShouldBe(Hold("fresh", sample, 6143, 6144));

        world.Advance(TimeSpan.FromSeconds(1));
        world.RecordDesktop(7000);
        await world.DispatchQueuedAsync(ct);

        world.Sink.Count.ShouldBe(1, "launch-count");
        (await world.ReloadAsync(task.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        var after = await world.MemoryHoldsAsync(task.Id);
        after.Count.ShouldBe(1);
        after[0].ShouldBe(held[0]);
    }

    [Test]
    [Timeout(180_000)]
    public async Task Remote_and_warm_reuse_are_unchanged(CancellationToken ct)
    {
        await using var world = await World.OpenAsync(floorMb: 6144, remoteRunners: true);
        world.RecordDesktop(6143);
        await world.SeedWarmAsync(world.Checkout);
        var warm = await world.SeedQueuedAsync();

        await world.DispatchQueuedAsync(ct);

        world.Sink.Count.ShouldBe(0, "launch-count");
        (await world.ReloadAsync(warm.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        var reused = await world.DetailsAsync(warm.Id, AgentTaskEventType.Dispatched);
        reused.Count.ShouldBe(1);
        reused[0].ShouldContain("Reused warm delegate");
        reused[0].ShouldContain("no cold start");
        (await world.MemoryHoldsAsync(warm.Id)).ShouldBeEmpty();

        var remote = await world.SeedQueuedAsync(
            directory: world.NewCheckout(),
            runnerId: "runner-b",
            remoteWorktreePath: "/antiphon/remote-card-1478");
        await world.DispatchQueuedAsync(ct);

        world.Sink.Count.ShouldBe(1, "launch-count");
        var stored = await world.ReloadAsync(remote.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched);
        stored.RunnerId.ShouldBe("runner-b");
        (await world.MemoryHoldsAsync(remote.Id)).ShouldBeEmpty();
        (await world.MemoryHoldsAsync(warm.Id)).ShouldBeEmpty();
    }

    [Test]
    [Timeout(180_000)]
    public async Task Ready_waiter_cannot_bypass_guard(CancellationToken ct)
    {
        await using var world = await World.OpenAsync(floorMb: 6144);
        world.RecordDesktop(6143);
        var task = await world.SeedQueuedAsync();
        var token = task.ConcurrencyToken;
        world.ArmReady(task.Id);

        await world.DispatchReadyWaitersAsync(ct);

        world.Sink.Count.ShouldBe(0, "launch-count");
        var stored = await world.ReloadAsync(task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Queued);
        stored.ConcurrencyToken.ShouldBe(token);
        stored.AgentSessionId.ShouldBeNull();
        var held = await world.MemoryHoldsAsync(task.Id);
        held.Count.ShouldBe(1);
        held[0].ShouldBe(Hold("fresh", world.SampleAt, 6143, 6144));
    }

    [Test]
    [Timeout(180_000)]
    public async Task Existing_sessions_and_platform_binding_are_unchanged(CancellationToken ct)
    {
        await using var world = await World.OpenAsync(floorMb: 6144);
        world.RecordDesktop(6143);
        var live = await world.SeedWorkingAsync(world.NewCheckout());
        var queued = await world.SeedQueuedAsync(platform: RequiredPlatform.Windows);

        await world.DispatchQueuedAsync(ct);

        world.Stopper.Killed.ShouldBeEmpty();
        (await world.ReloadSessionAsync(live.SessionId)).Status.ShouldBe(SessionStatus.Running);
        (await world.ReloadAsync(live.TaskId)).Status.ShouldBe(AgentTaskStatus.Working);
        world.Sink.Count.ShouldBe(0, "launch-count");
        var stored = await world.ReloadAsync(queued.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Queued);
        stored.RequiredPlatform.ShouldBe(RequiredPlatform.Windows);
        stored.RunnerId.ShouldBeNull();
        var held = await world.MemoryHoldsAsync(queued.Id);
        held.Count.ShouldBe(1);
        held[0].ShouldBe(Hold("fresh", world.SampleAt, 6143, 6144));
    }

    private static string Hold(string freshness, DateTimeOffset? sampleAt, long? availableMb, int floorMb)
    {
        var at = sampleAt is { } observed ? observed.ToString("O") : "unknown";
        var available = availableMb is long mb
            ? mb.ToString(CultureInfo.InvariantCulture)
            : "unknown";
        return $"desktop_launch_memory: freshness={freshness} sampleAt={at} availableMb={available} floorMb={floorMb.ToString(CultureInfo.InvariantCulture)}";
    }

    private sealed class CountingSink : IAgentTaskLaunchSink
    {
        public int Count { get; private set; }

        public void Enqueue(Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec) =>
            Count++;
    }

    private sealed class DesktopTransport : IHttpClientFactory
    {
        public RunnerHostStatsDto? Sample { get; set; }
        public Func<CancellationToken, Task<RunnerHostStatsDto>>? ReadStats { get; set; }
        public bool CapabilitiesAvailable { get; set; }
        public int StatsReads { get; private set; }
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(DesktopTransport transport) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/host-stats")
                {
                    transport.StatsReads++;
                    var sample = transport.ReadStats is { } read ? await read(cancellationToken) : transport.Sample;
                    if (sample is not null)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(sample) };
                }
                else if (path == "/capabilities" && transport.CapabilitiesAvailable)
                {
                    var capabilities = new RunnerCapabilitiesDto("ConPty", "ConPty", "", false,
                        Features: [RunnerPlatformWire.Feature], Platform: RunnerPlatformWire.Windows);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(capabilities) };
                }
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
        }
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private readonly ServiceProvider _provider;
        private readonly IServiceScope _scope;
        private readonly string _directory;
        private readonly List<string> _extras = [];
        private readonly FakeTimeProvider _clock;
        private readonly HostStatsCache _cache;
        private readonly RepositoryLeaseWaiters _waiters;

        private World(
            IsolatedTestSchema schema,
            ServiceProvider provider,
            IServiceScope scope,
            AgentTaskDispatcher dispatcher,
            CountingSink sink,
            RecordingSessionStopper stopper,
            string directory,
            FakeTimeProvider clock,
            HostStatsCache cache,
            RepositoryLeaseWaiters waiters)
        {
            _schema = schema;
            _provider = provider;
            _scope = scope;
            Dispatcher = dispatcher;
            Sink = sink;
            Stopper = stopper;
            _directory = directory;
            _clock = clock;
            _cache = cache;
            _waiters = waiters;
        }

        public AgentTaskDispatcher Dispatcher { get; }
        public CountingSink Sink { get; }
        public RecordingSessionStopper Stopper { get; }
        public string Checkout => _directory;
        public DateTimeOffset Now => _clock.GetUtcNow();
        public DateTimeOffset SampleAt =>
            _cache.Latest(RunnerPlatformWire.DesktopId)!.ObservedAt;
        public ISessionRunnerDirectory RunnerDirectory => _scope.ServiceProvider.GetRequiredService<ISessionRunnerDirectory>();

        public HostStatsPollService CreatePoll() =>
            new(RunnerDirectory, _cache, new EmptyCounters(), new MockEventBus(),
                Options.Create(new HostStatsSettings()), _clock, NullLogger<HostStatsPollService>.Instance);

        private sealed class EmptyCounters : IHostStatsAntiphonCounters
        {
            public Task<IReadOnlyDictionary<string, HostStatsAntiphonDto>> ReadAsync(CancellationToken ct) =>
                Task.FromResult<IReadOnlyDictionary<string, HostStatsAntiphonDto>>(new Dictionary<string, HostStatsAntiphonDto>());
        }

        public static async Task<World> OpenAsync(int floorMb, bool remoteRunners = false,
            DesktopTransport? transport = null)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var clock = new FakeTimeProvider();
            var stats = new HostStatsSettings();
            var cache = new HostStatsCache(stats, clock);
            var sink = new CountingSink();
            var stopper = new RecordingSessionStopper { StopsSessionsIn = schema.ConnectionString };
            var directory = System.IO.Directory.CreateTempSubdirectory("antiphon-mem-admit").FullName;
            var delegation = new DelegationSettings
            {
                PoolReservedForCallerMinutes = 0,
                PoolIdleRetireMinutes = 600,
                PoolMaxIdlePerDirectory = 8,
                MaxConcurrentTasks = 512,
                DesktopLaunchMemoryFloorMb = floorMb,
            };
            var waiters = new RepositoryLeaseWaiters(Options.Create(delegation), clock);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseNpgsql(schema.ConnectionString));
            services.AddSingleton<IEventBus, MockEventBus>();
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(Options.Create(new SupervisionSettings()));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(delegation));
            services.AddSingleton(waiters);
            services.AddOptions<AgentRegistrySettings>().Configure(s =>
            {
                s.DefaultDefinition = "claude";
                s.GrokCredentialProbeEnabled = false;
                s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
            });
            services.AddSingleton<AgentRegistry>();
            services.AddSingleton<AgentSessionLaunchQueue>();
            services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddSingleton<AgentSessionRuntime>();
            services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.AddSingleton<SessionMessageQueueService>();
            services.AddSingleton<IDelegateSessionStopper>(stopper);
            services.AddSingleton<DelegationWorkspaceResolver>();
            services.AddSingleton<IAgentTaskLaunchSink>(sink);
            services.AddSingleton(cache);
            services.AddSingleton(sp => new DesktopLaunchMemoryAdmission(
                cache, stats, clock, sp.GetService<DesktopRunnerHostPollClient>()));
            services.AddDelegationWorktreeGraph(new GitSettings
            {
                WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-mem-admit-wt"),
            });
            if (transport is not null)
            {
                var runnerSettings = Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.test" });
                services.AddSingleton(_ => new DesktopRunnerHostPollClient(transport, runnerSettings));
                services.AddSingleton(_ => transport.CreateClient(nameof(SessionRunnerHttpClient)));
                services.AddSingleton<ISessionRunnerDirectory>(sp => new PhoneHomeRunnerDirectory(
                    new SessionRunnerHttpClient(sp.GetRequiredService<HttpClient>(), transport, runnerSettings),
                    Options.Create(new PhoneHomeRunnerSettings { Enabled = false }),
                    sp.GetRequiredService<IServiceScopeFactory>(), clock,
                    desktopHostPoll: sp.GetRequiredService<DesktopRunnerHostPollClient>()));
            }
            else if (remoteRunners)
            {
                services.AddSingleton<ISessionRunnerDirectory>(new ConcurrencyRunnerDirectory());
                services.AddSingleton<RemoteWorkspaceService>();
            }

            services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<AgentTaskService>();
            services.AddPhase9DispatcherStore();
            services.AddScoped<AgentTaskDispatcher>();
            var provider = services.BuildServiceProvider();
            var scope = provider.CreateScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
            return new World(schema, provider, scope, dispatcher, sink, stopper, directory, clock, cache, waiters);
        }

        public void Advance(TimeSpan by) => _clock.Advance(by);

        public string NewCheckout()
        {
            var path = System.IO.Directory.CreateTempSubdirectory("antiphon-mem-admit").FullName;
            _extras.Add(path);
            return path;
        }

        public void ArmReady(Guid taskId)
        {
            _waiters.Register(
                Checkout, taskId, RepositoryLeasePurposes.Dispatch, _clock.GetUtcNow(), verificationCompatible: true);
            _waiters.SignalReady();
        }

        public void RecordDesktop(long? availableMb) =>
            _cache.Record(RunnerPlatformWire.DesktopId, MemorySample(Now, availableMb));

        public static RunnerHostStatsDto MemorySample(DateTimeOffset at, long? availableMb)
        {
            var bytes = availableMb is long mb ? mb * 1024L * 1024L : (long?)null;
            return new RunnerHostStatsDto(
                At: at,
                IntervalSeconds: 5,
                RetentionMinutes: 30,
                Cores: 8,
                Current: new RunnerHostCurrentDto(
                    null, null, null, null,
                    null, bytes, 32L * 1024 * 1024 * 1024,
                    null, null, [], null, []),
                Rollups: new Dictionary<string, RunnerHostWindowRollups>(),
                BuildSlots: null);
        }

        public async Task<AgentTask> SeedQueuedAsync(
            string? directory = null,
            RequiredPlatform platform = RequiredPlatform.Any,
            string? runnerId = null,
            string? remoteWorktreePath = null,
            Guid? pinnedAgentId = null)
        {
            var id = Guid.NewGuid();
            var now = _clock.GetUtcNow().UtcDateTime;
            var task = new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Title = "desktop memory admission",
                Goal = "desktop memory admission",
                Kind = AgentTaskKind.Worker,
                Role = AgentTaskRole.Docs,
                AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium,
                Workspace = WorkspaceMode.Shared,
                WorkingDirectory = directory ?? _directory,
                Ephemeral = true,
                Status = AgentTaskStatus.Queued,
                CreatedAt = now,
                ReplyTo = AgentTaskReplyTo.None,
                RequiredPlatform = platform,
                AgentId = pinnedAgentId,
                RunnerId = runnerId,
                RemoteWorktreePath = remoteWorktreePath,
            };
            await using var db = NewContext();
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            return task;
        }

        public async Task<Guid> SeedWarmAsync(string directory, string effort = "medium")
        {
            var sessionId = Guid.NewGuid();
            var agentId = Guid.NewGuid();
            var now = _clock.GetUtcNow().UtcDateTime;
            var name = $"p{agentId:N}"[..12];
            await using var db = NewContext();
            db.AgentSessions.Add(LiveSession(sessionId, directory, now));
            db.Agents.Add(new Agent
            {
                Id = agentId,
                Name = name,
                Slug = name,
                WorkingDirectory = directory,
                Details = "CARD-1478 warm pool delegate.",
                Status = AgentStatus.Idle,
                ModelLevel = AgentModelLevel.Medium,
                Kind = AgentKind.ClaudeCode,
                IsPoolDelegate = true,
                PoolIdleSince = now.AddMinutes(-10),
                PoolClaudeEffort = effort,
                PersistentSessionId = sessionId.ToString("D"),
                AlwaysOn = false,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
            return agentId;
        }

        public async Task<(Guid TaskId, Guid SessionId)> SeedWorkingAsync(string directory)
        {
            var sessionId = Guid.NewGuid();
            var agentId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            var now = _clock.GetUtcNow().UtcDateTime;
            var name = $"w{agentId:N}"[..12];
            await using var db = NewContext();
            db.AgentSessions.Add(LiveSession(sessionId, directory, now));
            db.Agents.Add(new Agent
            {
                Id = agentId,
                Name = name,
                Slug = name,
                WorkingDirectory = directory,
                Details = "CARD-1478 existing session.",
                Status = AgentStatus.Running,
                ModelLevel = AgentModelLevel.Medium,
                Kind = AgentKind.ClaudeCode,
                IsPoolDelegate = false,
                PersistentSessionId = sessionId.ToString("D"),
                AlwaysOn = false,
                CreatedAt = now,
                UpdatedAt = now,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId,
                RootTaskId = taskId,
                Title = "already working",
                Goal = "already working",
                Kind = AgentTaskKind.Worker,
                Role = AgentTaskRole.Docs,
                AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium,
                Workspace = WorkspaceMode.ReadOnly,
                WorkingDirectory = directory,
                Ephemeral = true,
                Status = AgentTaskStatus.Working,
                CreatedAt = now,
                DispatchedAt = now,
                ReplyTo = AgentTaskReplyTo.None,
                AgentId = agentId,
                AgentSessionId = sessionId,
            });
            await db.SaveChangesAsync();
            return (taskId, sessionId);
        }

        private static AgentSession LiveSession(Guid sessionId, string directory, DateTime now) => new()
        {
            Id = sessionId,
            DefinitionName = "claude",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = directory,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        };

        public Task DispatchQueuedAsync(CancellationToken ct) =>
            Dispatcher.DispatchQueuedAsync(ct);

        public Task DispatchReadyWaitersAsync(CancellationToken ct) =>
            Dispatcher.DispatchReadyWaitersAsync(ct);

        public async Task<AgentTask> ReloadAsync(Guid id)
        {
            await using var db = NewContext();
            return await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id);
        }

        public async Task<AgentSession> ReloadSessionAsync(Guid id)
        {
            await using var db = NewContext();
            return await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id);
        }

        public Task<List<string>> HeldDetailsAsync(Guid id) =>
            DetailsAsync(id, AgentTaskEventType.Held);

        public async Task<List<string>> MemoryHoldsAsync(Guid id) =>
            (await HeldDetailsAsync(id))
            .Where(detail => detail.StartsWith("desktop_launch_memory:", StringComparison.Ordinal))
            .ToList();

        public async Task<List<string>> DetailsAsync(Guid id, AgentTaskEventType type)
        {
            await using var db = NewContext();
            return await db.AgentTaskEvents.AsNoTracking()
                .Where(e => e.AgentTaskId == id && e.Type == type)
                .OrderBy(e => e.At).ThenBy(e => e.Id)
                .Select(e => e.Detail)
                .ToListAsync();
        }

        public async Task<int> SessionCountAsync()
        {
            await using var db = NewContext();
            return await db.AgentSessions.CountAsync();
        }

        private AppDbContext NewContext() =>
            new(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));

        public async ValueTask DisposeAsync()
        {
            _scope.Dispose();
            await _provider.DisposeAsync();
            await _schema.DisposeAsync();
            TryDelete(_directory);
            foreach (var extra in _extras)
                TryDelete(extra);
        }

        private static void TryDelete(string path)
        {
            try
            {
                System.IO.Directory.Delete(path, true);
            }
            catch (IOException)
            {
            }
        }
    }
}