using System.Reflection;
using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="HerdrStatusCorroborationService"/>'s sweep over an in-memory <see cref="IHerdrStatusCorroborationStore"/>
/// (CARD-1729 Phase 9): the store and unit of work come from the sweep's scope, unclaimed sessions are skipped before the
/// runner is asked, and the paths that raise nothing read and save nothing more. The working read keeps the tag the
/// static read took from <c>TryRaiseAsync</c>. The raising path (the scope's supervisor and its incident) stays with the
/// scenario tests; Phase9HerdrStatusCorroborationStoreTests covers the reads on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class HerdrStatusCorroborationUnitTests
{
    [Test]
    public async Task A_disabled_sweep_opens_no_scope_and_reads_nothing()
    {
        var world = new World(enabled: false);

        (await world.Service.SweepAsync(default)).ShouldBe(0);

        world.Store.Calls.ShouldBeEmpty();
        world.Runner.Gets.ShouldBeEmpty();
    }

    [Test]
    public async Task An_unclaimed_session_is_skipped_before_the_runner_is_asked()
    {
        var world = new World();
        var unclaimed = Guid.NewGuid();
        world.Store.Sessions.Add(unclaimed);

        (await world.Service.SweepAsync(default)).ShouldBe(0);

        world.Store.Calls.ShouldBe(["sessions", $"owner:{unclaimed}"]);
        world.Runner.Gets.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task An_agreeing_sustained_status_reads_working_once_with_the_try_raise_tag_and_raises_nothing()
    {
        var world = new World();
        var session = world.Claimed();
        world.Runner.Status[session] = ("working", DateTime.UtcNow.AddHours(-1));
        world.Store.Working[session] = true;

        (await world.Service.SweepAsync(default)).ShouldBe(0);

        world.Store.Calls.ShouldBe(["sessions", $"owner:{session}", $"working:{session}"]);
        world.Store.Callers.ShouldBe([SessionMessageQueueService.FallbackCaller("HerdrStatusCorroborationService.cs", "TryRaiseAsync")]);
        world.Runner.Gets.ShouldBe([session]);
        world.Work.Saves.ShouldBe(0);
    }

    [Test]
    [Arguments("unknown", 60)]
    [Arguments("", 60)]
    [Arguments("idle", 0)]
    public async Task An_unknown_or_fresh_status_never_reads_working(string status, int minutesAgo)
    {
        var world = new World();
        var session = world.Claimed();
        world.Runner.Status[session] = (status, DateTime.UtcNow.AddMinutes(-minutesAgo));

        (await world.Service.SweepAsync(default)).ShouldBe(0);

        world.Store.Calls.ShouldBe(["sessions", $"owner:{session}"]);
        world.Runner.Gets.ShouldBe([session]);
    }

    [Test]
    public async Task A_runner_failure_skips_the_session_and_the_sweep_continues()
    {
        var world = new World();
        var failing = world.Claimed();
        var next = world.Claimed();
        world.Runner.Status[next] = ("idle", DateTime.UtcNow.AddHours(-1));
        world.Store.Working[next] = false;

        (await world.Service.SweepAsync(default)).ShouldBe(0);

        world.Runner.Gets.ShouldBe([failing, next]);
        world.Store.Calls.ShouldBe(["sessions", $"owner:{failing}", $"owner:{next}", $"working:{next}"]);
    }

    private sealed class World
    {
        public FakeStore Store { get; } = new();
        public RecordingWork Work { get; } = new();
        public RunnerProxy Runner { get; }
        public HerdrStatusCorroborationService Service { get; }

        public World(bool enabled = true)
        {
            var runner = DispatchProxy.Create<ISessionRunnerClient, RunnerProxy>();
            Runner = (RunnerProxy)(object)runner;
            var services = new ServiceCollection();
            services.AddScoped<IHerdrStatusCorroborationStore>(_ => Store);
            services.AddScoped<IUnitOfWork>(_ => Work);
            // The paths under test never reach the supervisor; the sweep resolves it up front as before.
            services.AddScoped(_ => (AgentSupervisorService)RuntimeHelpers.GetUninitializedObject(typeof(AgentSupervisorService)));
            var provider = services.BuildServiceProvider();
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var runtime = new AgentSessionRuntime(runner, new MockEventBus(),
                Options.Create(new AgentSessionSettings { SessionLogPath = Path.Combine(Path.GetTempPath(), "z08-corroboration") }),
                scopes, TimeProvider.System, NullLogger<AgentSessionRuntime>.Instance);
            var settings = new SupervisionSettings();
            settings.HerdrCorroboration.Enabled = enabled;
            Service = new HerdrStatusCorroborationService(scopes, runtime, runner, Options.Create(settings),
                NullLogger<HerdrStatusCorroborationService>.Instance);
        }

        public Guid Claimed()
        {
            var session = Guid.NewGuid();
            Store.Sessions.Add(session);
            Store.Owners[session] = Guid.NewGuid();
            return session;
        }
    }

    private sealed class FakeStore : IHerdrStatusCorroborationStore
    {
        public List<Guid> Sessions { get; } = [];
        public Dictionary<Guid, Guid> Owners { get; } = [];
        public Dictionary<Guid, bool> Working { get; } = [];
        public List<string> Calls { get; } = [];
        public List<string> Callers { get; } = [];

        public Task<List<Guid>> ListRunningHerdrSessionIdsAsync(CancellationToken ct)
        {
            Calls.Add("sessions");
            return Task.FromResult(Sessions.ToList());
        }

        public Task<Guid?> FindOwnerAgentIdAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add($"owner:{sessionId}");
            return Task.FromResult(Owners.TryGetValue(sessionId, out var owner) ? owner : (Guid?)null);
        }

        public Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct)
        {
            Calls.Add($"working:{sessionId}");
            Callers.Add(caller);
            return Task.FromResult(Working[sessionId]);
        }

        public Task<DateTime?> FindLatestDisagreementAtAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add($"latest:{sessionId}");
            return Task.FromResult<DateTime?>(null);
        }

        public Task<bool> IsChannelBoundAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add($"bound:{sessionId}");
            return Task.FromResult(false);
        }
    }

    private sealed class RecordingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null,
            bool joinExisting = true) => throw new NotSupportedException();

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();

        public void Discard() { }
    }

    /// <summary>A runner client that answers only GetAsync, from <see cref="Status"/>; an unscripted session throws.</summary>
    public class RunnerProxy : DispatchProxy
    {
        public Dictionary<Guid, (string Status, DateTime Since)> Status { get; } = [];
        public List<Guid> Gets { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(ISessionRunnerClient.GetAsync))
                throw new InvalidOperationException($"The sweep must not call {targetMethod?.Name}.");
            var id = (Guid)args![0]!;
            Gets.Add(id);
            if (!Status.TryGetValue(id, out var status))
                return Task.FromException<SessionRunnerSessionDto>(new HttpRequestException("runner down"));
            return Task.FromResult(new SessionRunnerSessionDto(id, 1, DateTime.UtcNow, "running", null, AgentExitReason.Unknown, 0,
                AgentStatus: status.Status, AgentStatusSinceUtc: status.Since));
        }
    }
}
