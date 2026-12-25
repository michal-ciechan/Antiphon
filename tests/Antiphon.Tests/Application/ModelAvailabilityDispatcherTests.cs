using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0022 S3: queued work whose model is held stays Queued; other models on the same tick
/// still dispatch. Isolated schema so TickAsync / ListAvailable do not see other suites'
/// holds or Queued rows (CARD-0336).
/// </summary>
[Category("Integration")]
[NotInParallel]
public class ModelAvailabilityDispatcherTests
{
    [Test]
    public async Task A_fable_hold_skips_fable_and_dispatches_sonnet_on_the_same_tick()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var holdId = Guid.NewGuid();
        var dispatcher = CreateDispatcher(schema.ConnectionString);
        var (fableAgent, _) = await SeedWarmAgentAsync(schema.ConnectionString, workspace.Path);
        var (sonnetAgent, _) = await SeedWarmAgentAsync(schema.ConnectionString, workspace.Path);
        var fable = await SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, pinnedAgentId: fableAgent, level: AgentModelLevel.Frontier, title: "fable plan");
        var sonnet = await SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, pinnedAgentId: sonnetAgent, level: AgentModelLevel.Medium, title: "sonnet docs");
        await SeedHoldAsync(schema.ConnectionString, holdId, "fable", until: DateTime.UtcNow.AddHours(1), manual: false);

        var result = await dispatcher.TickAsync(CancellationToken.None);

        result.SkippedModelAvailability.ShouldBeGreaterThanOrEqualTo(1);
        await using var verify = CreateContext(schema.ConnectionString);
        (await verify.AgentTasks.SingleAsync(t => t.Id == fable.Id)).Status
            .ShouldBe(AgentTaskStatus.Queued);
        (await verify.AgentTasks.SingleAsync(t => t.Id == sonnet.Id)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
        var held = await verify.AgentTaskEvents
            .Where(e => e.AgentTaskId == fable.Id && e.Type == AgentTaskEventType.Held)
            .ToListAsync();
        held.ShouldContain(e => e.Detail.Contains("fable"));
    }

    [Test]
    public async Task A_manual_fable_hold_skips_queued_fable_and_dispatches_sonnet()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var holdId = Guid.NewGuid();
        var dispatcher = CreateDispatcher(schema.ConnectionString);
        var (fableAgent, _) = await SeedWarmAgentAsync(schema.ConnectionString, workspace.Path);
        var (sonnetAgent, _) = await SeedWarmAgentAsync(schema.ConnectionString, workspace.Path);
        var fable = await SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, pinnedAgentId: fableAgent, level: AgentModelLevel.Frontier, title: "manual fable");
        var sonnet = await SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, pinnedAgentId: sonnetAgent, level: AgentModelLevel.Medium, title: "manual sonnet");
        await SeedHoldAsync(schema.ConnectionString, holdId, "fable", until: DateTime.UtcNow.AddHours(1), manual: true);

        var result = await dispatcher.TickAsync(CancellationToken.None);

        result.SkippedModelAvailability.ShouldBeGreaterThanOrEqualTo(1);
        await using var verify = CreateContext(schema.ConnectionString);
        (await verify.AgentTasks.SingleAsync(t => t.Id == fable.Id)).Status
            .ShouldBe(AgentTaskStatus.Queued);
        (await verify.AgentTasks.SingleAsync(t => t.Id == sonnet.Id)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
    }

    [Test]
    public async Task An_expired_hold_clears_and_then_dispatches()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var holdId = Guid.NewGuid();
        var dispatcher = CreateDispatcher(schema.ConnectionString);
        var (agentId, _) = await SeedWarmAgentAsync(schema.ConnectionString, workspace.Path);
        var task = await SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, pinnedAgentId: agentId, level: AgentModelLevel.Frontier, title: "expired hold");
        await SeedHoldAsync(schema.ConnectionString, holdId, "fable", until: DateTime.UtcNow.AddSeconds(-2));

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext(schema.ConnectionString);
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
        (await verify.ModelAvailabilityHolds.SingleAsync(h => h.Id == holdId)).ClearedAt
            .ShouldNotBeNull();
    }

    internal static AgentTaskDispatcher CreateDispatcher(string connectionString, TimeProvider? timeProvider = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(timeProvider ?? TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings
        {
            CapacityRecovery = new CapacityRecoverySettings { Enabled = false },
        }));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings
        {
            PoolReservedForCallerMinutes = 2,
            PoolIdleRetireMinutes = 5,
            PoolMaxIdlePerDirectory = 3,
            MaxConcurrentTasks = 512,
        }));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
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
        services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-model-hold-wt"),
        });
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.IModelAvailabilityStore, Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore>(); services.AddScoped<ModelAvailability>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();

        var provider = services.BuildServiceProvider();
        return provider.CreateScope().ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
    }

    private static async Task SeedHoldAsync(
        string connectionString, Guid id, string alias, DateTime? until, bool manual = false)
    {
        await using var db = CreateContext(connectionString);
        await db.ModelAvailabilityHolds
            .Where(h => h.Kind == AgentKind.ClaudeCode && h.ModelAlias == alias && h.ClearedAt == null)
            .ExecuteDeleteAsync();
        db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold
        {
            Id = id,
            Kind = AgentKind.ClaudeCode,
            ModelAlias = alias,
            Source = manual ? ModelAvailabilitySource.Manual : ModelAvailabilitySource.AutoDetected,
            DisabledUntil = until,
            HitAt = DateTime.UtcNow,
            Reason = manual
                ? "manual hold"
                : until is null ? "Fable 5 per-model cap (no reset stated)" : "session-limit resets 18:10 Europe/London",
        });
        await db.SaveChangesAsync();
    }

    internal static async Task<AgentTask> SeedQueuedTaskAsync(
        string connectionString, string directory, Guid pinnedAgentId, AgentModelLevel level, string title,
        DateTime? createdAt = null)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = title,
            Goal = title,
            Role = AgentTaskRole.Docs,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = level,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = directory,
            Status = AgentTaskStatus.Queued,
            AgentId = pinnedAgentId,
            Ephemeral = false,
            CreatedAt = createdAt ?? DateTime.UtcNow,
        };
        await using var db = CreateContext(connectionString);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    internal static async Task<(Guid AgentId, Guid SessionId)> SeedWarmAgentAsync(
        string connectionString, string directory, DateTime? at = null, AgentModelLevel level = AgentModelLevel.Medium)
    {
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var now = at ?? DateTime.UtcNow;
        await using var db = CreateContext(connectionString);
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = directory,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        db.Agents.Add(new Agent
        {
            Id = agentId,
            Name = $"task-{agentId:N}"[..13],
            Slug = $"task-{agentId:N}"[..13],
            WorkingDirectory = directory,
            Details = "Warm pool delegate.",
            Status = AgentStatus.Idle,
            Kind = AgentKind.ClaudeCode,
            ModelLevel = level,
            PoolClaudeEffort = ClaudeLaunchArgs.Effort(level),
            IsPoolDelegate = true,
            PoolIdleSince = now.AddMinutes(-3),
            PersistentSessionId = sessionId.ToString("D"),
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return (agentId, sessionId);
    }

    private static AppDbContext CreateContext(string connectionString) =>
        new(TestDbFixture.CreateDbContextOptions(connectionString));

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-model-hold").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}