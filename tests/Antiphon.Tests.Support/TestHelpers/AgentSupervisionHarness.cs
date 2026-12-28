using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Composition;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.Application;

/// <summary>
/// The agent supervisor over the test database: the production graph with fake adapters, a movable clock and a fake runner.
/// It is linked, not in Support, because FakeSessionRunnerClient reads the formats of the real runner.
/// </summary>
internal static class AgentSupervisionHarness
{
    internal static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    internal static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), $"antiphon-supervision-tests-{Guid.NewGuid():N}");

    internal static async Task<AgentDetailDto> CreateAlwaysOnAgentAsync(Harness harness, string tempRoot)
    {
        var workspace = Path.Combine(tempRoot, $"agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var agent = await harness.Scope.ServiceProvider.GetRequiredService<AgentService>()
            .CreateAsync(new CreateAgentRequest("Supervised", workspace), CancellationToken.None);

        // Flip AlwaysOn through the SAME scope context so the harness's tracked instance (used
        // by Control.Start/Stop) agrees with the database.
        var db = harness.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var entity = await db.Agents.SingleAsync(a => a.Id == agent.Id);
        entity.AlwaysOn = true;
        await db.SaveChangesAsync();
        return agent;
    }

    internal static Harness BuildHarness(string tempRoot, IReadOnlyList<IAgentProtocolAdapter> adapters,
        SupervisionSettings? supervision = null, ISessionRunnerClient? runner = null,
        bool includeModelAvailability = false, string definitionKind = "Raw",
        Action<DbContextOptionsBuilder>? configureDb = null,
        string? connectionString = null, TimeProvider? supervisorTimeProvider = null,
        Action<IServiceCollection>? configure = null)
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var supervisorLog = new List<string>();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options =>
        {
            options.UseNpgsql(connectionString ?? TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            });
            configureDb?.Invoke(options);
        });
        var eventBus = new MockEventBus();
        services.AddSingleton(eventBus);
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings
        {
            FirstDeltaTimeoutMs = 1_000,
            KillGraceMs = 100,
            SessionLogPath = Path.Combine(tempRoot, "session-logs")
        }));
        services.AddSingleton<IOptions<OrchestratorSettings>>(Options.Create(new OrchestratorSettings
        {
            InternalTrackerRepositoryPathPrefix = tempRoot
        }));
        services.AddSingleton<IOptions<SupervisionSettings>>(Options.Create(supervision ?? new SupervisionSettings
        {
            TickSeconds = 1,
            BackoffBaseSeconds = 5,
            HealthyUptimeResetMinutes = 10,
            FreshAfterResumeFailures = 2,
        }));
        services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
            new OptionsMonitorStub<AgentRegistrySettings>(new AgentRegistrySettings
            {
                DefaultDefinition = "fake",
                Definitions = { ["fake"] = new AgentDefinition { Kind = definitionKind, Exe = AgentControlServiceFixture.FixtureExecutable } }
            }));
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<IWorktreeManager>(new NoWorktreeManager());
        services.AddSingleton<IAgentProtocolAdapterFactory>(new QueueAdapterFactory(adapters));
        services.AddSingleton<IWorkspaceHookRunner>(
            new Antiphon.Server.Infrastructure.WorkspaceHooks.WorkspaceHookRunner(
                NullLogger<Antiphon.Server.Infrastructure.WorkspaceHooks.WorkspaceHookRunner>.Instance));
        services.AddScoped<WorkspaceHookService>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
        services.AddScoped<AgentSessionService>();
        services.AddScoped<RetryScheduler>();
        services.AddScoped<IExternalTrackerSyncStore, ExternalTrackerSyncStore>();
        services.AddScoped<ExternalTrackerSyncService>();
        services.AddSingleton<OrchestratorControlState>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        // As production composition: HerdrSupervisionStateService takes the launch queue as ILaunchOwnership.
        services.AddSingleton<ILaunchOwnership>(sp => sp.GetRequiredService<AgentSessionLaunchQueue>());
        // OrchestratorService depends on AgentSessionLaunchComposer since 1b1b667 (2026-08-26);
        // this harness's copy of that registration was missed at the time.
        services.AddSingleton<IOptions<DelegationSettings>>(Options.Create(new DelegationSettings()));
        services.AddScoped<AgentSessionLaunchComposer>();
        services.TryAddScoped<IAgentSessionLaunchComposerStore, AgentSessionLaunchComposerStore>();
        services.TryAddScoped<IOrchestratorStore, OrchestratorStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<OrchestratorService>();
        services.AddScoped<CardWorkflowRunFactory>();
        services.TryAddScoped<IAgentStore, AgentStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.AddScoped<AgentService>();
        services.AddScoped<IHerdrLaunchContextStore, HerdrLaunchContextStore>();
        services.AddScoped<HerdrLaunchContextResolver>();
        // CARD-1729 Phase 9: AgentControlService reads and writes through its store on the caller's context.
        services.TryAddScoped<IAgentControlStore, AgentControlStore>();
        services.TryAddScoped<IStandingSpecialistSeatPolicyStore, StandingSpecialistSeatPolicyStore>();
        services.TryAddScoped<IStandingSessionOwnershipStore, StandingSessionOwnershipStore>();
        services.TryAddScoped<IStandingContinuityStore, StandingContinuityStore>();
        services.TryAddScoped<ICapacityRecoveryStore, CapacityRecoveryStore>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.TryAddScoped<IHerdrSupervisionStateStore, HerdrSupervisionStateStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<ISetBasedWriter, EfSetBasedWriter>();
        services.AddScoped<AgentControlService>();
        services.AddSingleton<CapacityRecoveryService>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.ICapacityRecoveryStore, Antiphon.Server.Infrastructure.Data.CapacityRecoveryStore>();
        // CARD-1729 Phase 9: the supervisor reads and writes through its store on the caller's context.
        services.TryAddScoped<IAgentSupervisorStore, AgentSupervisorStore>();
        services.TryAddScoped<IStandingSpecialistSeatPolicyStore, StandingSpecialistSeatPolicyStore>();
        services.TryAddScoped<IStandingContinuityStore, StandingContinuityStore>();
        services.TryAddScoped<ICapacityRecoveryStore, CapacityRecoveryStore>();
        services.TryAddScoped<IStandingBootAttentionStore, StandingBootAttentionStore>();
        services.TryAddScoped<IBootReplyStore, BootReplyStore>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.TryAddScoped<IHerdrSupervisionStateStore, HerdrSupervisionStateStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        if (supervisorTimeProvider is null)
            services.AddScoped<AgentSupervisorService>();
        else
            services.AddScoped(sp => ActivatorUtilities.CreateInstance<AgentSupervisorService>(sp, supervisorTimeProvider));
        services.AddScoped<IHerdrSupervisionStateStore, HerdrSupervisionStateStore>();
        services.AddScoped<IRowLocks, EfRowLocks>();
        services.AddScoped<HerdrSupervisionStateService>();
        if (includeModelAvailability)
        {
            services.AddScoped<Antiphon.Server.Application.Interfaces.IModelAvailabilityStore, Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore>();
            services.AddScoped<ModelAvailability>();
        }
        services.AddScoped<IAlertStore, AlertStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IAlertService, AlertService>();
        services.AddScoped<IAlertRouter, NullAlertRouter>();
        var fakeRunner = new FakeSessionRunnerClient();
        services.AddSingleton<ISessionRunnerClient>(runner ?? fakeRunner);
        services.AddSingleton<Antiphon.Server.Application.Interfaces.IDirectoryWriter>(
            new Antiphon.Server.Infrastructure.FileSystem.FileSystemDirectoryWriter(
                new System.IO.Abstractions.FileSystem()));
        services.AddScoped<IBoardStore, BoardStore>();
        services.AddScoped<IBoardRuntimeStore, BoardRuntimeStore>();
        services.AddScoped<BoardService>();
        // CardService now depends on AgentReviewCheckpointService (files-review checkpoints);
        // register it and its GitWorkspaceService dep alongside, as ReviewLoopTests does.
        services.AddGitWorkspaceService();
        services.AddScoped<AgentReviewCheckpointService>();
        services.TryAddScoped<IAgentReviewCheckpointStore, AgentReviewCheckpointStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<CardService>();
        services.TryAddScoped<ICardStore, CardStore>();
        services.TryAddScoped<ICardContextUsageReader, CardContextUsageReader>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
        services.AddLogging();
        // Capture the supervisor's own log lines (its per-agent catch would otherwise swallow
        // failures invisibly in tests).
        services.AddSingleton<Microsoft.Extensions.Logging.ILogger<AgentSupervisorService>>(
            new ListLogger<AgentSupervisorService>(supervisorLog));
        configure?.Invoke(services);

        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        return new Harness(
            provider,
            scope,
            scope.ServiceProvider.GetRequiredService<AgentControlService>(),
            provider.GetRequiredService<AgentSessionLaunchQueue>(),
            eventBus,
            clock,
            supervisorLog,
            fakeRunner);
    }

    internal static async Task CleanupAsync(string tempRoot)
    {
        await using var db = CreateContext();
        var agentIds = await db.Agents
            .Where(a => a.WorkingDirectory.StartsWith(tempRoot))
            .Select(a => a.Id)
            .ToListAsync();
        await db.AgentIncidents.Where(i => i.AgentId != null && agentIds.Contains(i.AgentId.Value)).ExecuteDeleteAsync();
        await db.Alerts.Where(a => a.AgentId != null && agentIds.Contains(a.AgentId.Value)).ExecuteDeleteAsync();
        await db.AgentSupervisionStates.Where(s => agentIds.Contains(s.AgentId)).ExecuteDeleteAsync();
        await db.Agents.Where(a => agentIds.Contains(a.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.PersistentSessionId, (string?)null));
        await db.AgentSessions.Where(s => s.CardId == null && s.Cwd.StartsWith(tempRoot)).ExecuteDeleteAsync();
        await db.Agents.Where(a => agentIds.Contains(a.Id)).ExecuteDeleteAsync();

        try
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    internal sealed record Harness(
        ServiceProvider Provider,
        IServiceScope Scope,
        AgentControlService Control,
        AgentSessionLaunchQueue LaunchQueue,
        MockEventBus EventBus,
        MutableTimeProvider Clock,
        List<string> SupervisorLog,
        FakeSessionRunnerClient Runner) : IAsyncDisposable
    {
        // Fresh scope per call: a reused scope's DbContext identity-resolves to stale tracked
        // entities, hiding writes made through other contexts (and real ticks run in fresh
        // scopes via the hosted service anyway).
        public AgentSupervisorService Supervisor()
        {
            var scope = Provider.CreateScope();
            return scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
        }

        public async ValueTask DisposeAsync()
        {
            Scope.Dispose();
            await Provider.DisposeAsync();
        }
    }

    private sealed class ListLogger<T>(List<string> sink) : Microsoft.Extensions.Logging.ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (sink)
                sink.Add($"[{logLevel}] {formatter(state, exception)}{(exception is null ? "" : $" :: {exception}")}");
        }
    }

    private sealed class OptionsMonitorStub<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    /// CARD-0222: an OFFSET over the real clock, not a frozen instant — see
    /// HerdrAlwaysOnChannelParityTests' identical provider for why a frozen clock deadlocks any
    /// SessionMessageQueueService poll loop.
    internal sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private TimeSpan _offset = start - DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

        public void Advance(TimeSpan by) => _offset += by;
    }

    private sealed class QueueAdapterFactory(IEnumerable<IAgentProtocolAdapter> adapters)
        : IAgentProtocolAdapterFactory
    {
        private readonly Queue<IAgentProtocolAdapter> _adapters = new(adapters);

        public IAgentProtocolAdapter Create(AgentKind kind) =>
            _adapters.TryDequeue(out var adapter)
                ? adapter
                : throw new InvalidOperationException("No fake adapter was queued for dispatch.");
    }

    private sealed class NoWorktreeManager : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
            => throw new NotSupportedException("Supervision tests never spawn card work.");

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }

    /// <summary>The refusal of a Herdr launch whose agent kind was not detected in time.</summary>
    internal static ConflictException HerdrDetectTimeout() => new("herdr did not detect agent kind 'grok' within 60000ms (last observed: none)", "detect_timeout");
}
