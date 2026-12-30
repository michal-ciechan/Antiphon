using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Composition;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Session health watch (spec slice 3): RC bridge re-arm -> restart-when-idle escalation and the
/// liveness probes, driven entirely through fakes so verdicts are deterministic. Idle gating is
/// pinned: a session with moving output is never probed or repaired.
/// </summary>
[Category("Integration")]
[NotInParallel("AgentSupervision")]
public class SessionHealthTests
{
    [Test]
    public async Task C514_Armed_zero_connections_never_reserves_arm()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot);
            var (agent, sessionId) = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            harness.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 10)];
            harness.Probe.Armed = true;
            harness.Probe.Connections = 0;

            (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(0);
            (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(1);
            harness.Actions.AutomaticArms.ShouldBeEmpty();
            harness.Actions.EnqueuedWhenIdle.ShouldBeEmpty();
            harness.Actions.KilledSessions.ShouldBeEmpty();

            await using var verify = CreateContext();
            (await verify.AgentIncidents.AnyAsync(
                i => i.AgentId == agent.Id && i.Kind == AgentIncidentKind.RcDegraded)).ShouldBeTrue();
            (await verify.AgentIncidents.AnyAsync(
                i => i.AgentId == agent.Id && i.Kind == AgentIncidentKind.RcRestart)).ShouldBeFalse();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    /// <summary>One agent's incident that cannot be saved must not be sent again with the next agent's, and must still be
    /// reported by a later tick.</summary>
    [Test]
    public async Task An_incident_that_could_not_be_saved_is_not_sent_with_the_next_agent_and_is_reported_later()
    {
        var tempRoot = NewTempRoot();
        try
        {
            // The alert's save carries the incident and survives a failure on its own; the incident's save after it does not.
            static bool Incident(DbContext db) => db.ChangeTracker.Entries<AgentIncident>()
                .Any(e => e.State == EntityState.Added && e.Entity.Kind == AgentIncidentKind.RcDegraded);
            static bool Alert(DbContext db) => db.ChangeTracker.Entries<Alert>().Any(e => e.State == EntityState.Added);
            await using var harness = BuildHarness(tempRoot, saveFaults:
            [
                new ThrowOnceSaveInterceptor(when: db => Incident(db) && Alert(db)),
                new ThrowOnceSaveInterceptor(when: db => Incident(db) && !Alert(db)),
            ]);
            var one = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            var two = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            harness.Runner.Sessions = [RunnerDto(one.SessionId, pid: 4242, lastSeq: 10), RunnerDto(two.SessionId, pid: 4243, lastSeq: 10)];
            harness.Probe.Armed = true;
            harness.Probe.Connections = 0;
            async Task<int> ReportedAsync()
            {
                await using var verify = CreateContext();
                return await verify.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.RcDegraded
                    && (i.AgentId == one.Agent.Id || i.AgentId == two.Agent.Id));
            }

            await harness.Health().TickAsync(CancellationToken.None);
            await harness.Health().TickAsync(CancellationToken.None);
            (await ReportedAsync()).ShouldBe(1);

            await harness.Health().TickAsync(CancellationToken.None);
            await harness.Health().TickAsync(CancellationToken.None);
            (await ReportedAsync()).ShouldBe(2);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task C514_Repeated_rc_degradation_never_kills()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot);
            var (_, sessionId) = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            harness.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 10)];
            harness.Probe.Armed = true;
            harness.Probe.Connections = 0;

            for (var i = 0; i < 8; i++)
                await harness.Health().TickAsync(CancellationToken.None);

            harness.Actions.KilledSessions.ShouldBeEmpty();
            harness.Actions.AutomaticArms.ShouldBeEmpty();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    // ── Never-armed bridge (live miss 2026-08-08) ──────────────────────────────────────────
    // An agent restarted by supervision came up with the rename half of arming done and
    // /remote-control never delivered, then worked for 3.5h. Two independent guards each hid it:
    // the idle gate meant a busy session was never probed, and the connection count was non-zero
    // the whole time because a working session talks to Anthropic for its own API calls. It sat
    // NO-RC until a human noticed.

    [Test]
    public async Task A_session_that_was_never_armed_is_repaired_even_while_busy()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot, idleQuietMinutes: 5);
            var (agent, sessionId) = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            // Exactly the live incident: never armed, busy every tick, and holding connections
            // for its own API calls.
            harness.Probe.Armed = false;
            harness.Probe.Connections = 2;

            var actions = 0;
            for (var seq = 1; seq <= 3; seq++)
            {
                harness.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: seq)];
                actions += await harness.Health().TickAsync(CancellationToken.None);
            }

            actions.ShouldBeGreaterThanOrEqualTo(1);
            harness.Actions.AutomaticArms.ShouldContain(x => x.SessionId == sessionId);
            harness.Actions.EnqueuedWhenIdle.ShouldBeEmpty();
            harness.Actions.KilledSessions.ShouldBeEmpty();

            await using var verify = CreateContext();
            var incident = await verify.AgentIncidents
                .Where(i => i.AgentId == agent.Id && i.Kind == AgentIncidentKind.RemoteControlArmSuppressed)
                .OrderBy(i => i.CreatedAt)
                .FirstAsync();
            incident.Message.ShouldContain("never armed");
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Dead_bridge_re_arm_settle_pass_dismisses_a_standing_menu()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot);
            var (agent, sessionId) = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            harness.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 10)];
            harness.Probe.Connections = 0;

            (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(0);
            (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(1);
            harness.Actions.AutomaticArms.ShouldBeEmpty();
            harness.Actions.EnqueuedWhenIdle.ShouldBeEmpty();
            harness.Actions.KilledSessions.ShouldBeEmpty();
            harness.Actions.RawInputs.ShouldBeEmpty();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Dead_bridge_re_arm_settle_pass_with_no_menu_costs_one_check()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot);
            var (_, sessionId) = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            harness.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 10)];
            harness.Probe.Connections = 0;

            (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(0);
            (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(1);
            harness.Actions.AutomaticArms.ShouldBeEmpty();
            harness.Actions.MenuDismissChecks.ShouldBeEmpty();
            harness.Actions.RawInputs.ShouldBeEmpty();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Connections_do_not_excuse_a_missing_bridge()
    {
        var tempRoot = NewTempRoot();
        try
        {
            // Idle AND holding connections — the old code's definition of healthy. It is not
            // healthy if the bridge was never armed.
            await using var harness = BuildHarness(tempRoot, idleQuietMinutes: 0);
            var (agent, sessionId) = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            harness.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 10)];
            harness.Probe.Armed = false;
            harness.Probe.Connections = 4;

            for (var i = 0; i < 3; i++)
                await harness.Health().TickAsync(CancellationToken.None);

            harness.Actions.AutomaticArms.ShouldContain(x => x.SessionId == sessionId);
            harness.Actions.EnqueuedWhenIdle.ShouldBeEmpty();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task A_freshly_launched_session_is_given_time_to_arm_before_being_repaired()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot, idleQuietMinutes: 0);
            var (agent, sessionId) = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            harness.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 10)];
            harness.Probe.Armed = false;
            harness.Probe.Connections = 2;

            // Arming takes a few seconds; one unarmed probe must not trigger a repair
            // (threshold is 2 in this harness).
            (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(0);
            harness.Actions.EnqueuedWhenIdle.ShouldBeEmpty();

            // It armed on its own before the threshold — no repair, and the streak resets.
            harness.Probe.Armed = true;
            for (var i = 0; i < 3; i++)
                (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(0);

            harness.Actions.EnqueuedWhenIdle.ShouldBeEmpty();
            harness.Actions.AutomaticArms.ShouldBeEmpty();
            await using var verify = CreateContext();
            (await verify.AgentIncidents.AnyAsync(i => i.AgentId == agent.Id)).ShouldBeFalse();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task C514_New_generation_resets_health_streaks()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot);
            var (_, sessionId) = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            harness.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 10)];
            harness.Probe.Armed = true;
            harness.Probe.Connections = 0;
            (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(0);

            await using var db = CreateContext();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
            session.StartedAt = SessionGeneration.Next(session.StartedAt, DateTime.UtcNow.AddMinutes(1));
            await db.SaveChangesAsync();

            harness.Actions.AutomaticArms.Clear();
            (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(0);
            harness.Actions.AutomaticArms.ShouldBeEmpty();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task An_unreadable_session_file_is_not_treated_as_unarmed()
    {
        var tempRoot = NewTempRoot();
        try
        {
            // StateFileFound=false means the probe knows nothing. Guessing "unarmed" would
            // re-arm healthy sessions every probe interval on any filesystem hiccup.
            await using var harness = BuildHarness(tempRoot, idleQuietMinutes: 5);
            var (agent, sessionId) = await CreateSupervisedRunningAgentAsync(harness, tempRoot);
            harness.Probe.Armed = false;
            harness.Probe.StateFileFound = false;
            harness.Probe.Connections = 2;

            for (var seq = 1; seq <= 5; seq++)
            {
                harness.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: seq)];
                (await harness.Health().TickAsync(CancellationToken.None)).ShouldBe(0);
            }

            harness.Actions.EnqueuedWhenIdle.ShouldBeEmpty();
            harness.Actions.KilledSessions.ShouldBeEmpty();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    // NOTE: there are deliberately NO periodic liveness probes here. The TUI echo probe was
    // removed 2026-07-21 (false-positive-killed healthy idle sessions) and the round-trip "pong"
    // probe was removed 2026-07-23 (spent model turns on healthy idle sessions). Deadness is only
    // checked when a real message delivery misbehaves; see
    // SessionMessageQueueDeliveryVerificationTests.

    // Unavailable_connection_count_does_not_record_rc_degraded, Healthy_bridge_resets_streaks_and_takes_no_action,
    // Busy_session_is_never_probed_or_repaired and No_probe_prompts_are_ever_sent_to_an_idle_session run in
    // SessionHealthServiceUnitTests (CARD-1729 Phase 9).

    // ---------- helpers ----------

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), $"antiphon-sessionhealth-tests-{Guid.NewGuid():N}");

    private static SessionRunnerSessionDto RunnerDto(Guid sessionId, int pid, long lastSeq) =>
        new(sessionId, pid, DateTime.UtcNow, "Running", null, AgentExitReason.Unknown, lastSeq);

    private static async Task<(AgentDetailDto Agent, Guid SessionId)> CreateSupervisedRunningAgentAsync(
        Harness harness, string tempRoot)
    {
        var workspace = Path.Combine(tempRoot, $"agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var agent = await harness.Scope.ServiceProvider.GetRequiredService<AgentService>()
            .CreateAsync(new CreateAgentRequest("Health", workspace), CancellationToken.None);

        var db = harness.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = harness.Clock.GetUtcNow().UtcDateTime;
        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            DefinitionName = "claude",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = workspace,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        };
        db.AgentSessions.Add(session);
        var entity = await db.Agents.SingleAsync(a => a.Id == agent.Id);
        entity.AlwaysOn = true;
        entity.RemoteControlEnabled = true;
        entity.PersistentSessionId = session.Id.ToString("D");
        await db.SaveChangesAsync();
        return (agent, session.Id);
    }

    private static Harness BuildHarness(
        string tempRoot,
        int idleQuietMinutes = 0,
        ThrowOnceSaveInterceptor[]? saveFaults = null)
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var runner = new ControllableRunnerClient();
        var probe = new FakeRcProbe();
        var actions = new RecordingHealthActions();

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }).AddInterceptors(saveFaults ?? []));
        var eventBus = new MockEventBus();
        services.AddSingleton(eventBus);
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IOptions<SupervisionSettings>>(Options.Create(new SupervisionSettings
        {
            RcWatch = new RcWatchSettings
            {
                Enabled = true,
                IdleQuietMinutes = idleQuietMinutes,
                ConsecutiveFailedProbesBeforeAction = 2,
                ReArmAttemptsBeforeRestart = 1,
                ReArmSettleMinutes = 0,
            },
        }));
        services.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings
        {
            SessionLogPath = Path.Combine(tempRoot, "session-logs"),
        }));
        services.AddSingleton<IOptions<OrchestratorSettings>>(Options.Create(new OrchestratorSettings
        {
            InternalTrackerRepositoryPathPrefix = tempRoot,
        }));
        services.AddSingleton<ISessionRunnerClient>(runner);
        services.AddSingleton<IRcBridgeProbe>(probe);
        services.AddSingleton<ISessionHealthActions>(actions);
        services.AddSingleton<SessionHealthStateStore>();
        services.AddScoped<ISessionHealthStore, SessionHealthStore>();
        services.AddScoped<SessionHealthService>();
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
        services.AddScoped<AgentSupervisorService>();
        services.AddScoped<IAlertStore, AlertStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IAlertService, AlertService>();
        services.AddScoped<IAlertRouter, NullAlertRouter>();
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
        services.TryAddScoped<IAgentStore, AgentStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.AddScoped<AgentService>();
        services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
        services.AddScoped<AgentSessionService>();
        services.AddScoped<RetryScheduler>();
        services.AddScoped<IExternalTrackerSyncStore, ExternalTrackerSyncStore>();
        services.AddScoped<ExternalTrackerSyncService>();
        services.AddScoped<CardWorkflowRunFactory>();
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
        // OrchestratorService depends on AgentSessionLaunchComposer since 1b1b667 (2026-08-26);
        // this harness's copy of that registration was missed at the time.
        services.AddSingleton<IOptions<DelegationSettings>>(Options.Create(new DelegationSettings()));
        services.AddScoped<AgentSessionLaunchComposer>();
        services.TryAddScoped<IAgentSessionLaunchComposerStore, AgentSessionLaunchComposerStore>();
        services.TryAddScoped<IOrchestratorStore, OrchestratorStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<OrchestratorService>();
        services.AddSingleton<OrchestratorControlState>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
            new OptionsMonitorStub<AgentRegistrySettings>(new AgentRegistrySettings
            {
                DefaultDefinition = "fake",
                Definitions =
                {
                    ["fake"] = new AgentDefinition
                    {
                        Kind = "Raw",
                        Exe = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    },
                },
            }));
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<IAgentProtocolAdapterFactory>(new ThrowingAdapterFactory());
        services.AddSingleton<IWorktreeManager>(new NoWorktreeManager());
        services.AddSingleton<IWorkspaceHookRunner>(
            new Antiphon.Server.Infrastructure.WorkspaceHooks.WorkspaceHookRunner(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    Antiphon.Server.Infrastructure.WorkspaceHooks.WorkspaceHookRunner>.Instance));
        services.AddScoped<WorkspaceHookService>();
        services.AddSingleton<Antiphon.Server.Application.Interfaces.IDirectoryWriter>(
            new Antiphon.Server.Infrastructure.FileSystem.FileSystemDirectoryWriter(
                new System.IO.Abstractions.FileSystem()));
        services.AddLogging();

        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        return new Harness(provider, scope, runner, probe, actions, clock);
    }

    private static async Task CleanupAsync(string tempRoot)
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
            // Best-effort.
        }
    }

    private sealed record Harness(
        ServiceProvider Provider,
        IServiceScope Scope,
        ControllableRunnerClient Runner,
        FakeRcProbe Probe,
        RecordingHealthActions Actions,
        MutableTimeProvider Clock) : IAsyncDisposable
    {
        public SessionHealthService Health()
        {
            var scope = Provider.CreateScope();
            return scope.ServiceProvider.GetRequiredService<SessionHealthService>();
        }

        public async ValueTask DisposeAsync()
        {
            Scope.Dispose();
            await Provider.DisposeAsync();
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeRcProbe : IRcBridgeProbe
    {
        public int Connections { get; set; } = 2;

        /// <summary>Whether the session file records a bridgeSessionId. False = never armed.</summary>
        public bool Armed { get; set; } = true;

        /// <summary>False models an unreadable/absent session file — the probe knows nothing.</summary>
        public bool StateFileFound { get; set; } = true;

        /// <summary>False means <see cref="Connections"/> is not a count.</summary>
        public bool ConnectionCountMeasured { get; set; } = true;

        public RcProbeResult Probe(int pid) => new(Armed, Connections, StateFileFound, ConnectionCountMeasured);
    }

    private sealed class RecordingHealthActions : ISessionHealthActions
    {
        public List<(Guid SessionId, string Text)> EnqueuedWhenIdle { get; } = [];
        public List<(Guid SessionId, DateTime Generation)> AutomaticArms { get; } = [];
        public List<Guid> KilledSessions { get; } = [];
        public List<(Guid SessionId, string Input)> RawInputs { get; } = [];
        public string ScreenText { get; set; } = "screen";

        /// <summary>CARD-0292 S5: every post-settle menu check, and whether a menu stood.</summary>
        public List<Guid> MenuDismissChecks { get; } = [];
        public bool MenuPresent { get; set; }

        public Task EnqueueWhenIdleAsync(Guid sessionId, string text, CancellationToken ct)
        {
            EnqueuedWhenIdle.Add((sessionId, text));
            return Task.CompletedTask;
        }

        public Task<Guid?> RequestAutomaticArmAsync(
            Guid sessionId, DateTime acceptedStartedAt, CancellationToken ct)
        {
            AutomaticArms.Add((sessionId, acceptedStartedAt));
            return Task.FromResult<Guid?>(Guid.NewGuid());
        }

        public Task KillSessionAsync(Guid sessionId, CancellationToken ct)
        {
            KilledSessions.Add(sessionId);
            return Task.CompletedTask;
        }

        public Task<string> SnapshotScreenAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(ScreenText);

        public Task SendRawInputAsync(Guid sessionId, string input, CancellationToken ct)
        {
            RawInputs.Add((sessionId, input));
            return Task.CompletedTask;
        }

        public Task<bool> TryDismissRemoteControlMenuAsync(Guid sessionId, CancellationToken ct)
        {
            MenuDismissChecks.Add(sessionId);
            if (!MenuPresent)
                return Task.FromResult(false);
            MenuPresent = false;
            RawInputs.Add((sessionId, "\u001b"));
            return Task.FromResult(true);
        }
    }

    private sealed class ControllableRunnerClient : ISessionRunnerClient
    {
        public IReadOnlyList<SessionRunnerSessionDto> Sessions { get; set; } = [];

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult(Sessions);

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
            => throw new NotSupportedException();

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct)
            => throw new NotSupportedException();
    
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
}

    private sealed class ThrowingAdapterFactory : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) =>
            throw new NotSupportedException("Session health tests never launch processes.");
    }

    private sealed class NoWorktreeManager : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class OptionsMonitorStub<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}