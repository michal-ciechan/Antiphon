using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Tui;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2774: creating a task for a named AlwaysOn standing agent with no live session still
/// queues the task. A continuity, Herdr, or boot hold returns that reason, the hold time, and
/// what to do. A person-suspended AlwaysOn agent returns one line and no time. An agent that is
/// not AlwaysOn, one that already has a live session, and a hold that has ended add no such line.
/// The private hold note stays out of that text.
/// </summary>
[Category("Integration")]
[NotInParallel("AgentQueue")]
[ParallelLimiter<ProcessSpawnLimit>]
public class StandingAgentHoldCreateTests
{
    private const string Canary = "CANARY-private-evidence";

    [Test]
    public async Task a_held_standing_agent_warns_and_still_creates_the_task()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Held standing");
        var since = Utc(2026, 12, 27, 1, 2, 3);
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        var state = await SeedSupervisionAsync(agentId, row =>
        {
            row.ContinuityHeldAt = since;
            row.ContinuityReason = StandingContinuityReason.RepeatedResumeFailure;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        await AssertHoldWarningAsync(created, workspace.Path, name, agentId, state, since);
    }

    [Test]
    public async Task a_herdr_hold_names_that_kind()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Herdr standing");
        var since = Utc(2026, 12, 27, 4, 5, 6);
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        var state = await SeedSupervisionAsync(agentId, row =>
        {
            row.HerdrFailureHeldAt = since;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        await AssertHoldWarningAsync(created, workspace.Path, name, agentId, state, since);
        created.Warning.ShouldContain("Herdr hold");
    }

    [Test]
    public async Task a_boot_hold_names_that_kind()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Boot standing");
        var since = Utc(2026, 12, 27, 7, 8, 9);
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        var state = await SeedSupervisionAsync(agentId, row =>
        {
            row.LivenessLatchedAt = since;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        await AssertHoldWarningAsync(created, workspace.Path, name, agentId, state, since);
        created.Warning.ShouldContain("boot hold");
    }

    [Test]
    public async Task continuity_takes_the_time_when_herdr_is_also_held()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Both holds");
        var continuity = Utc(2026, 12, 27, 1, 2, 3);
        var herdr = Utc(2026, 12, 27, 4, 5, 6);
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        var state = await SeedSupervisionAsync(agentId, row =>
        {
            row.ContinuityHeldAt = continuity;
            row.ContinuityReason = StandingContinuityReason.RepeatedResumeFailure;
            row.HerdrFailureHeldAt = herdr;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        await AssertHoldWarningAsync(created, workspace.Path, name, agentId, state, continuity);
        created.Warning.ShouldContain("RepeatedResumeFailure");
        created.Warning.ShouldContain("repair Herdr");
        created.Warning.ShouldNotContain(herdr.ToString("O"));
    }

    [Test]
    public async Task the_api_agent_id_pin_warns_the_same_way()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Api pin");
        var since = Utc(2026, 12, 27, 2, 3, 4);
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        var state = await SeedSupervisionAsync(agentId, row =>
        {
            row.ContinuityHeldAt = since;
            row.ContinuityReason = StandingContinuityReason.NativeSessionMissing;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: true);

        await AssertHoldWarningAsync(created, workspace.Path, name, agentId, state, since);
        created.Warning.ShouldContain("NativeSessionMissing");
    }

    [Test]
    public async Task an_agent_without_a_hold_adds_no_hold_warning()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Free standing");
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        AssertNoHoldWarning(created, workspace.Path, name);
        await AssertNoHoldSentenceStoredAsync(created.Id);
    }

    [Test]
    public async Task a_hold_that_ended_adds_no_hold_warning_and_hides_the_private_note()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Ended hold");
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        await SeedSupervisionAsync(agentId, row =>
        {
            row.ContinuityReason = StandingContinuityReason.RepeatedResumeFailure;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        AssertNoHoldWarning(created, workspace.Path, name);
        created.Warning.ShouldNotContain(Canary);
        created.Warning.ShouldNotContain("RepeatedResumeFailure");
        await AssertNoHoldSentenceStoredAsync(created.Id);
    }

    [Test]
    public async Task a_pool_task_adds_no_warning()
    {
        using var workspace = new TempWorkspace();
        var goal = $"pool create {Guid.NewGuid():N}";

        await using var db = CreateContext();
        var created = await CreateService(db).CreateAsync(
            new CreateAgentTaskRequest(Goal: goal, Workspace: WorkspaceMode.Shared),
            ManualCaller(workspace.Path),
            CancellationToken.None);

        created.Warning.ShouldBeNull();
        created.Status.ShouldBe(AgentTaskStatus.Queued);
        await using var verify = CreateContext();
        var row = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        row.AgentId.ShouldBeNull();
    }

    [Test]
    public async Task an_unknown_agent_is_refused_as_today()
    {
        using var workspace = new TempWorkspace();
        var reference = Unique("no such agent");
        var goal = $"unknown hold pin {Guid.NewGuid():N}";

        await using var db = CreateContext();
        var ex = await Should.ThrowAsync<ValidationException>(
            () => CreateService(db).CreateAsync(
                new CreateAgentTaskRequest(Goal: goal, Workspace: WorkspaceMode.Shared) { Agent = reference },
                ManualCaller(workspace.Path),
                CancellationToken.None));

        string.Join(" ", ex.Errors.Values.SelectMany(v => v)).ShouldContain(reference);
        await using var verify = CreateContext();
        (await verify.AgentTasks.CountAsync(t => t.Goal == goal)).ShouldBe(0);
    }

    [Test]
    public async Task an_agent_that_is_not_always_on_adds_no_hold_warning()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Plain standing");
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: false);
        await SeedSupervisionAsync(agentId, row =>
        {
            row.ContinuityHeldAt = Utc(2026, 12, 27, 1, 2, 3);
            row.ContinuityReason = StandingContinuityReason.RepeatedResumeFailure;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        AssertNoHoldWarning(created, workspace.Path, name);
        await AssertNoHoldSentenceStoredAsync(created.Id);
    }

    [Test]
    public async Task a_live_session_adds_no_hold_warning()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Live standing");
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        await SeedSessionAsync(agentId, workspace.Path, SessionStatus.Running);
        await SeedSupervisionAsync(agentId, row =>
        {
            row.ContinuityHeldAt = Utc(2026, 12, 27, 1, 2, 3);
            row.ContinuityReason = StandingContinuityReason.RepeatedResumeFailure;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        AssertNoHoldWarning(created, workspace.Path, name);
        await AssertNoHoldSentenceStoredAsync(created.Id);
    }

    [Test]
    public async Task a_stopped_session_still_warns()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Stopped standing");
        var since = Utc(2026, 12, 27, 3, 4, 5);
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        await SeedSessionAsync(agentId, workspace.Path, SessionStatus.Stopped);
        var state = await SeedSupervisionAsync(agentId, row =>
        {
            row.ContinuityHeldAt = since;
            row.ContinuityReason = StandingContinuityReason.TargetMissing;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        await AssertHoldWarningAsync(created, workspace.Path, name, agentId, state, since);
    }

    [Test]
    public async Task a_suspended_always_on_agent_warns_without_a_time()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Suspended standing");
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        await SeedSupervisionAsync(agentId, row =>
        {
            row.Suspended = true;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        AssertSuspensionWarning(created, workspace.Path, name, agentId);
        created.Warning.ShouldNotContain(Canary);
    }

    [Test]
    public async Task a_suspended_agent_with_a_boot_hold_does_not_quote_that_time()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Suspended boot");
        var since = Utc(2026, 12, 27, 8, 9, 10);
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        await SeedSupervisionAsync(agentId, row =>
        {
            row.Suspended = true;
            row.LivenessLatchedAt = since;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: true);

        AssertSuspensionWarning(created, workspace.Path, name, agentId);
        created.Warning.ShouldNotContain(since.ToString("O"));
        created.Warning.ShouldNotContain("boot hold");
        created.Warning.ShouldNotContain(Canary);
    }

    [Test]
    public async Task a_suspended_agent_with_a_live_session_adds_no_hold_warning()
    {
        using var workspace = new TempWorkspace();
        var name = Unique("Suspended live");
        var agentId = await SeedStandingAgentAsync(workspace.Path, name, alwaysOn: true);
        await SeedSessionAsync(agentId, workspace.Path, SessionStatus.Running);
        await SeedSupervisionAsync(agentId, row =>
        {
            row.Suspended = true;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var created = await CreateAsync(db, workspace.Path, name, agentId, byAgentId: false);

        AssertNoHoldWarning(created, workspace.Path, name);
        await AssertNoHoldSentenceStoredAsync(created.Id);
    }

    [Test]
    public async Task a_hold_warning_matches_the_task_after_one_real_tick()
    {
        using var waitingWorkspace = new TempWorkspace();
        using var startingWorkspace = new TempWorkspace();
        var since = Utc(2026, 12, 27, 1, 2, 3);
        var waitingName = Unique("Tick wait");
        var startingName = Unique("Tick go");
        var waitingAgent = await SeedStandingAgentAsync(waitingWorkspace.Path, waitingName, alwaysOn: true);
        var startingAgent = await SeedStandingAgentAsync(startingWorkspace.Path, startingName, alwaysOn: false);
        var waitingState = await SeedSupervisionAsync(waitingAgent, row =>
        {
            row.ContinuityHeldAt = since;
            row.ContinuityReason = StandingContinuityReason.RepeatedResumeFailure;
            row.ContinuityEvidence = Canary;
        });
        await SeedSupervisionAsync(startingAgent, row =>
        {
            row.ContinuityHeldAt = since;
            row.ContinuityReason = StandingContinuityReason.RepeatedResumeFailure;
            row.ContinuityEvidence = Canary;
        });

        await using var db = CreateContext();
        var waited = await CreateAsync(db, waitingWorkspace.Path, waitingName, waitingAgent, byAgentId: true);
        var started = await CreateAsync(db, startingWorkspace.Path, startingName, startingAgent, byAgentId: true);

        await AssertHoldWarningAsync(waited, waitingWorkspace.Path, waitingName, waitingAgent, waitingState, since);
        AssertNoHoldWarning(started, startingWorkspace.Path, startingName);

        var (dispatcher, provider) = CreateDispatcher();
        await using var owned = provider;
        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == waited.Id)).Status
            .ShouldBe(AgentTaskStatus.Queued);
        (await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == started.Id)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
    }

    private static async Task AssertHoldWarningAsync(
        AgentTaskCreatedDto created, string directory, string name, Guid agentId,
        AgentSupervisionState state, DateTime since)
    {
        var expected = HoldSentence(agentId, name, state, since);
        var reuse = $"Reusing existing agent '{name}' at {directory} as {WorkspaceMode.Shared}.";
        created.Status.ShouldBe(AgentTaskStatus.Queued);
        created.Warning.ShouldBe(reuse + " " + expected);
        created.Warning.ShouldNotContain(Canary);
        await using var verify = CreateContext();
        var row = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        row.AgentId.ShouldBe(agentId);
        row.Status.ShouldBe(AgentTaskStatus.Queued);
        var warningEvent = await verify.AgentTaskEvents.AsNoTracking()
            .SingleAsync(e => e.AgentTaskId == created.Id && e.Type == AgentTaskEventType.Warning);
        warningEvent.Detail.ShouldBe(created.Warning);
        warningEvent.Detail.ShouldNotContain(Canary);
    }

    private static void AssertNoHoldWarning(AgentTaskCreatedDto created, string directory, string name)
    {
        created.Status.ShouldBe(AgentTaskStatus.Queued);
        created.Warning.ShouldBe($"Reusing existing agent '{name}' at {directory} as {WorkspaceMode.Shared}.");
        created.Warning.ShouldNotContain("Held since");
        created.Warning.ShouldNotContain("choose a pool agent");
        created.Warning.ShouldNotContain("supervision suspended");
        created.Warning.ShouldNotContain(Canary);
    }

    private static void AssertSuspensionWarning(
        AgentTaskCreatedDto created, string directory, string name, Guid agentId)
    {
        var state = new AgentSupervisionState { AgentId = agentId, Suspended = true };
        var expected = new StandingAgentWait(
            Guid.Empty, "", null, agentId, name, null, default, state, null, null, null, false).Describe();
        created.Status.ShouldBe(AgentTaskStatus.Queued);
        created.Warning.ShouldBe(
            $"Reusing existing agent '{name}' at {directory} as {WorkspaceMode.Shared}. " + expected);
        created.Warning.ShouldNotContain("Held since");
        created.Warning.ShouldNotContain("choose a pool agent");
    }

    private static async Task AssertNoHoldSentenceStoredAsync(Guid taskId)
    {
        await using var verify = CreateContext();
        var details = await verify.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId)
            .Select(e => e.Detail)
            .ToListAsync();
        details.ShouldNotContain(detail => detail.Contains("Held since", StringComparison.Ordinal));
        details.ShouldNotContain(detail => detail.Contains(Canary, StringComparison.Ordinal));
    }

    private static string HoldSentence(Guid agentId, string name, AgentSupervisionState state, DateTime since)
    {
        var wait = new StandingAgentWait(
            Guid.Empty, "", null, agentId, name, null, since, state, null, null, null, false);
        return wait.Describe()
            + $" Held since {since:O}. Wait, release the hold, or choose a pool agent.";
    }

    private static async Task<AgentTaskCreatedDto> CreateAsync(
        AppDbContext db, string directory, string name, Guid agentId, bool byAgentId)
    {
        var request = new CreateAgentTaskRequest(
            Goal: $"hold create {Guid.NewGuid():N}", Workspace: WorkspaceMode.Shared);
        request = byAgentId ? request with { AgentId = agentId } : request with { Agent = name };
        return await CreateService(db).CreateAsync(request, ManualCaller(directory), CancellationToken.None);
    }

    private static DateTime Utc(int year, int month, int day, int hour, int minute, int second) =>
        new(year, month, day, hour, minute, second, DateTimeKind.Utc);

    private static string Unique(string prefix) => $"{prefix} {Guid.NewGuid():N}"[..(prefix.Length + 9)];

    private static string UniqueSlug() => $"hold-{Guid.NewGuid():N}"[..16];

    private static AgentTaskService.Caller ManualCaller(string directory) => new(null, null, directory);

    private static async Task<Guid> SeedStandingAgentAsync(string directory, string name, bool alwaysOn)
    {
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            Name = name,
            Slug = UniqueSlug(),
            WorkingDirectory = directory,
            Details = "A standing agent for CARD-2774.",
            Status = AgentStatus.Idle,
            ModelLevel = AgentModelLevel.High,
            Kind = AgentKind.ClaudeCode,
            AlwaysOn = alwaysOn,
            IsPoolDelegate = false,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        await using var db = CreateContext();
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<AgentSupervisionState> SeedSupervisionAsync(
        Guid agentId, Action<AgentSupervisionState> configure)
    {
        var state = new AgentSupervisionState { AgentId = agentId, UpdatedAt = DateTime.UtcNow };
        configure(state);
        await using var db = CreateContext();
        db.AgentSupervisionStates.Add(state);
        await db.SaveChangesAsync();
        return state;
    }

    private static async Task SeedSessionAsync(Guid agentId, string directory, SessionStatus status)
    {
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = CreateContext();
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = status,
            Cwd = directory,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
            EndedAt = status == SessionStatus.Stopped ? now : null,
        });
        var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
        agent.PersistentSessionId = sessionId.ToString("D");
        await db.SaveChangesAsync();
    }

    private static (AgentTaskDispatcher Dispatcher, ServiceProvider Provider) CreateDispatcher()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(TestDbFixture.ConnectionString));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(new AgentSessionSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings
        {
            MaxConcurrentTasks = 512,
            PoolIdleRetireMinutes = 525_600,
            PoolMaxIdlePerDirectory = int.MaxValue,
            RolePolicy = new(StringComparer.OrdinalIgnoreCase),
            FinalMessageGraceSeconds = 0,
            SubagentGraceMinutes = 0,
        }));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
            s.Definitions["codex"] = new AgentDefinition { Kind = "Codex", Exe = "codex" };
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.AddSingleton<ISessionRunnerClient, BridgeQueueHarness.EmptyRunnerClient>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
        services.AddSingleton<SessionStateStore>();
        services.TryAddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<SessionRuntimeActionCoordinator>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<IDelegateSessionStopper>(new RecordingSessionStopper());
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-hold-wt"),
        });
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        services.AddSingleton<AgentTaskReplyService>();
        services.AddSingleton<IAgentTuiSecretProtector, HoldNoOpSecretProtector>();
        services.AddSingleton<AgentTuiMetrics>();
        services.AddSingleton<AgentTuiRunnerCatalog>();
        services.AddScoped<IAgentTuiProfileReader, AgentTuiProfileReader>();
        services.AddScoped<AgentTuiLaunchResolver>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();

        var provider = services.BuildServiceProvider();
        return (provider.CreateScope().ServiceProvider.GetRequiredService<AgentTaskDispatcher>(), provider);
    }

    private sealed class HoldNoOpSecretProtector : IAgentTuiSecretProtector
    {
        public string Protect(Guid profileId, string environmentName, string plaintext) => plaintext;

        public string Unprotect(Guid profileId, string environmentName, string protectedValue) =>
            protectedValue;
    }

    private static AgentTaskService CreateService(AppDbContext db)
    {
        var settings = new DelegationSettings
        {
            MaxDepth = 5,
            MaxTasksPerRoot = 40,
            MaxCostUsdPerRoot = 5.00m,
            AllowedRoots = [],
        };
        return new AgentTaskService(
            new AgentTaskStore(db),
            new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(settings),
            new MockEventBus(),
            new RecordingSessionStopper(),
            TimeProvider.System,
            NullLogger<AgentTaskService>.Instance);
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-hold-create").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}
