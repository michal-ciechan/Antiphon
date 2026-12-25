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
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Always-on supervision (spec: 2026-07-20-always-on-agents-and-alerting.md, slice 1):
/// AlwaysOn agents are started when down, restarted after crashes on a never-give-up backoff
/// ladder (30-day cap) with tier-escalation incidents, respect the user-stop suspend latch, and
/// never touch healthy or non-always-on agents.
/// </summary>
[Category("Integration")]
// Ungrouped on purpose: these tests drive AgentSupervisorService, which sweeps EVERY always-on
// agent in the assembly-wide test database. A group key only serialises this class against itself,
// so any other suite that registers a supervisor (SessionHealthTests, BridgeQueueHarness) can tick
// one concurrently and start, reschedule or reset this test's agent underneath it — seen as an
// inflated tick count, a zero tick count, a missing AgentSupervisionStates row, and a null
// PersistentSessionId. Exclusive execution is the only thing that actually removes the race.
[NotInParallel]
public class AgentSupervisionTests
{
    [Test]
    public async Task AlwaysOn_agent_with_no_session_is_scheduled_then_started()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot, [new FakeAgentProtocolAdapter()]);
            var agent = await CreateAlwaysOnAgentAsync(harness, tempRoot);

            // Tick 1: schedules the boot start (attempt 1, base backoff).
            // The return value is NOT asserted. It counts every agent the sweep acted on across the
            // whole shared database, which is wrong in both directions: another test's always-on
            // agent inflates it, and another suite's supervisor (SessionHealthTests and
            // BridgeQueueHarness both register one) can schedule this agent first and leave this
            // tick with nothing to do, making it 0. The per-agent checks below are the assertion.
            await harness.Supervisor().TickAsync(CancellationToken.None);
            await using (var verify = CreateContext())
            {
                var state = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
                state.NextRestartAt.ShouldNotBeNull();
                (await verify.AgentIncidents.CountAsync(
                    i => i.AgentId == agent.Id && i.Kind == AgentIncidentKind.RestartScheduled)).ShouldBe(1);
            }

            // Tick 2 (past the due time): actually starts the agent.
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await harness.Supervisor().TickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            var detail = await harness.Scope.ServiceProvider.GetRequiredService<AgentService>()
                .GetByIdAsync(agent.Id, CancellationToken.None);
            detail.Status.ShouldBe(AgentStatus.Running);
            detail.LiveSession.ShouldNotBeNull();

            await using (var verify = CreateContext())
            {
                var state = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
                state.NextRestartAt.ShouldBeNull();
            }
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Crash_is_recorded_and_restart_scheduled_with_backoff_details()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(
                tempRoot, [new FakeAgentProtocolAdapter(), new FakeAgentProtocolAdapter()]);
            var agent = await CreateAlwaysOnAgentAsync(harness, tempRoot);

            // Boot it via supervision, then crash it via the runtime exit path (exit 1 => Failed).
            await harness.Supervisor().TickAsync(CancellationToken.None);
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await harness.Supervisor().TickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            var sessionId = await WaitForPersistentSessionAsync(harness, agent.Id);
            var runtime = harness.Provider.GetRequiredService<AgentSessionRuntime>();
            await SessionExitObservation.ObserveMatchingAsync(
                runtime, sessionId, 1, AgentExitReason.ProcessExited, CreateContext);

            // Next tick records the crash and schedules the retry.
            await harness.Supervisor().TickAsync(CancellationToken.None);

            await using var verify = CreateContext();
            var incidents = await verify.AgentIncidents
                .Where(i => i.AgentId == agent.Id)
                .OrderBy(i => i.CreatedAt)
                .ToListAsync();
            incidents.ShouldContain(i => i.Kind == AgentIncidentKind.Crash);
            var scheduled = incidents.Last(i => i.Kind == AgentIncidentKind.RestartScheduled);
            scheduled.Message.ShouldContain("attempt");
            scheduled.Message.ShouldContain("scheduled for");
            scheduled.Message.ShouldContain("backing off");

            var state = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
            state.NextRestartAt.ShouldNotBeNull();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Stop_suspends_supervision_until_manual_start()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(
                tempRoot, [new FakeAgentProtocolAdapter(), new FakeAgentProtocolAdapter()]);
            var agent = await CreateAlwaysOnAgentAsync(harness, tempRoot);

            await harness.Control.StartAsync(agent.Id, new StartAgentRequest(), CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            await harness.Control.StopAsync(agent.Id, CancellationToken.None);

            await using (var verify = CreateContext())
            {
                var state = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
                state.Suspended.ShouldBeTrue();
                (await verify.AgentIncidents.AnyAsync(
                    i => i.AgentId == agent.Id && i.Kind == AgentIncidentKind.SuspendedByUser)).ShouldBeTrue();
            }

            // Suspended: ticks do nothing to THIS agent, forever. Asserted per-agent rather than on
            // the global tick count, which also counts other tests' always-on agents.
            harness.Clock.Advance(TimeSpan.FromDays(2));
            await harness.Supervisor().TickAsync(CancellationToken.None);
            await using (var verify = CreateContext())
            {
                var state = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
                state.Suspended.ShouldBeTrue();
                state.NextRestartAt.ShouldBeNull();
                (await verify.AgentIncidents.CountAsync(
                    i => i.AgentId == agent.Id && i.Kind == AgentIncidentKind.RestartScheduled)).ShouldBe(0);
            }

            // Manual start lifts the latch.
            await harness.Control.StartAsync(agent.Id, new StartAgentRequest(), CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            await using (var verify = CreateContext())
            {
                var state = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
                state.Suspended.ShouldBeFalse();
                (await verify.AgentIncidents.AnyAsync(
                    i => i.AgentId == agent.Id && i.Kind == AgentIncidentKind.ResumedByUser)).ShouldBeTrue();
            }
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task StartAsync_clears_the_liveness_latch_on_an_already_running_agent()
    {
        // CARD-0312 S4: a human StartAsync is what lifts LivenessLatchedAt. The agent already
        // has a live session, so this is a no-op launch — the latch clear is the whole test,
        // and it would stay green against the previous early-return that ignored the column.
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot, [new FakeAgentProtocolAdapter()]);
            var agent = await CreateAlwaysOnAgentAsync(harness, tempRoot);

            await harness.Control.StartAsync(agent.Id, new StartAgentRequest(), CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            // Same context StartAsync uses, so the tracked row is the one the latch-clear sees.
            var db = harness.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow;
            var seeded = await db.AgentSupervisionStates.SingleOrDefaultAsync(s => s.AgentId == agent.Id);
            if (seeded is null)
            {
                db.AgentSupervisionStates.Add(new AgentSupervisionState
                {
                    AgentId = agent.Id,
                    LivenessLatchedAt = now,
                    UpdatedAt = now,
                });
            }
            else
            {
                seeded.LivenessLatchedAt = now;
                seeded.UpdatedAt = now;
            }

            await db.SaveChangesAsync();

            await harness.Control.StartAsync(agent.Id, new StartAgentRequest(), CancellationToken.None);

            await using (var verify = CreateContext())
            {
                var state = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
                state.LivenessLatchedAt.ShouldBeNull(
                    "a human StartAsync clears CARD-0312's liveness latch");
            }
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Backoff_ladder_reaches_30_day_cap_and_escalates_once_per_tier()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot, []);
            var supervisor = harness.Supervisor();

            // The curve itself: doubling from 5s, capped at 30 days.
            supervisor.Backoff(0).ShouldBe(TimeSpan.FromSeconds(5));
            supervisor.Backoff(4).ShouldBe(TimeSpan.FromSeconds(80));
            supervisor.Backoff(10).ShouldBe(TimeSpan.FromSeconds(5 * 1024));
            supervisor.Backoff(19).ShouldBe(TimeSpan.FromDays(30));
            supervisor.Backoff(40).ShouldBe(TimeSpan.FromDays(30));

            // Escalation fires once per tier: fabricate a failing state deep in the ladder.
            var agent = await CreateAlwaysOnAgentAsync(harness, tempRoot);
            await using (var db = CreateContext())
            {
                db.AgentSupervisionStates.Add(new AgentSupervisionState
                {
                    AgentId = agent.Id,
                    RestartBackoffFailures = 10, // Backoff(10) after increment ≈ 2.8h => hourly tier
                    LastAttemptAt = harness.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1),
                    UpdatedAt = harness.Clock.GetUtcNow().UtcDateTime,
                });
                await db.SaveChangesAsync();
            }

            await harness.Supervisor().TickAsync(CancellationToken.None); // schedules; crosses hourly tier
            await using (var verify = CreateContext())
            {
                var escalations = await verify.AgentIncidents
                    .Where(i => i.AgentId == agent.Id && i.Kind == AgentIncidentKind.BackoffEscalated)
                    .ToListAsync();
                escalations.Count.ShouldBe(1);
                escalations[0].Severity.ShouldBe(AlertSeverity.Warning);
            }

            // Same tier again -> no duplicate escalation incident.
            await harness.Supervisor().TickAsync(CancellationToken.None);
            await using (var verify = CreateContext())
            {
                (await verify.AgentIncidents.CountAsync(
                    i => i.AgentId == agent.Id && i.Kind == AgentIncidentKind.BackoffEscalated)).ShouldBe(1);
            }

            // Deep ladder crosses the daily tier -> one Critical escalation.
            await using (var db = CreateContext())
            {
                var state = await db.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
                state.RestartBackoffFailures = 18;
                state.NextRestartAt = null;
                await db.SaveChangesAsync();
            }

            var tick3Actions = await harness.Supervisor().TickAsync(CancellationToken.None);
            await using (var verify = CreateContext())
            {
                tick3Actions.ShouldBe(1,
                    "tick 3 should have scheduled the deep-ladder retry; supervisor log:\n"
                    + string.Join("\n", harness.SupervisorLog));
                var after = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
                after.RestartBackoffFailures.ShouldBe(18, "observation without a new incarnation does not invent a failure");
                after.NextRestartAt.ShouldNotBeNull("tick should have scheduled the deep-ladder retry");
                after.LastEscalationTier.ShouldBe(2, $"delay was {after.NextRestartAt - harness.Clock.GetUtcNow().UtcDateTime}");

                var critical = await verify.AgentIncidents
                    .Where(i => i.AgentId == agent.Id
                        && i.Kind == AgentIncidentKind.BackoffEscalated
                        && i.Severity == AlertSeverity.Critical)
                    .ToListAsync();
                critical.Count.ShouldBe(1);
            }
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Healthy_uptime_resets_the_ladder()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot, []);
            var agent = await CreateAlwaysOnAgentAsync(harness, tempRoot);
            var now = harness.Clock.GetUtcNow().UtcDateTime;

            await using (var db = CreateContext())
            {
                var session = new AgentSession
                {
                    Id = Guid.NewGuid(),
                    DefinitionName = "fake",
                    AgentKind = AgentKind.Raw,
                    Status = SessionStatus.Running,
                    Cwd = tempRoot,
                    Cols = 100,
                    Rows = 25,
                    CreatedAt = now.AddMinutes(-30),
                    StartedAt = now.AddMinutes(-30),
                    InteractiveLaunchCompletedAt = now.AddMinutes(-30),
                    LastSeenAt = now,
                };
                db.AgentSessions.Add(session);
                db.AgentSupervisionStates.Add(new AgentSupervisionState
                {
                    AgentId = agent.Id,
                    ConsecutiveFailures = 7,
                    LastEscalationTier = 1,
                    UpdatedAt = now,
                });
                var dbAgent = await db.Agents.SingleAsync(a => a.Id == agent.Id);
                dbAgent.PersistentSessionId = session.Id.ToString("D");
                await db.SaveChangesAsync();
            }

            await harness.Supervisor().TickAsync(CancellationToken.None);

            await using var verify = CreateContext();
            var state = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
            state.ConsecutiveFailures.ShouldBe(0);
            state.LastEscalationTier.ShouldBe(0);
            (await verify.AgentIncidents.AnyAsync(
                i => i.AgentId == agent.Id && i.Kind == AgentIncidentKind.Recovered)).ShouldBeTrue();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Supervisor_incidents_raise_matching_alerts()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot, []);
            var agent = await CreateAlwaysOnAgentAsync(harness, tempRoot);

            // Tick schedules a restart (RestartScheduled incident) => a Warning alert row +
            // an AlertRaised SignalR event must exist with the supervisor dedup key.
            await harness.Supervisor().TickAsync(CancellationToken.None);

            await using var verify = CreateContext();
            var alert = await verify.Alerts
                .Where(a => a.AgentId == agent.Id && a.Source == "supervisor")
                .OrderBy(a => a.CreatedAt)
                .FirstOrDefaultAsync();
            alert.ShouldNotBeNull();
            alert.Severity.ShouldBe(AlertSeverity.Warning);
            alert.DedupKey.ShouldContain("RestartScheduled");
            harness.EventBus.PublishedEvents.ShouldContain(e => e.EventName == "AlertRaised");
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Non_always_on_and_healthy_agents_are_untouched()
    {
        var tempRoot = NewTempRoot();
        try
        {
            await using var harness = BuildHarness(tempRoot, []);

            // Non-always-on agent: ignored entirely.
            var workspace = Path.Combine(tempRoot, "plain-agent");
            Directory.CreateDirectory(workspace);
            var plain = await harness.Scope.ServiceProvider.GetRequiredService<AgentService>()
                .CreateAsync(new CreateAgentRequest("Plain", workspace), CancellationToken.None);

            await harness.Supervisor().TickAsync(CancellationToken.None);

            // "Ignored entirely" is asserted against this agent, not the global tick count: another
            // test's always-on agent legitimately makes that count non-zero.
            await using var verify = CreateContext();
            (await verify.AgentSupervisionStates.AnyAsync(s => s.AgentId == plain.Id)).ShouldBeFalse();
            (await verify.AgentIncidents.AnyAsync(i => i.AgentId == plain.Id)).ShouldBeFalse();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Supervised_repeated_resume_preserves_TabLabel_and_native_identity()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var boot = new FakeAgentProtocolAdapter();
            var resume = new FakeAgentProtocolAdapter();
            var fresh = new FakeAgentProtocolAdapter();
            await using var harness = BuildHarness(tempRoot, [boot, resume, fresh], definitionKind: "ClaudeCode");
            var agent = await CreateNamedAlwaysOnHerdrAgentAsync(harness, tempRoot);

            await harness.Supervisor().TickAsync(CancellationToken.None);
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await harness.Supervisor().TickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            boot.StartedHerdr.ShouldNotBeNull();
            boot.StartedHerdr!.TabLabel.ShouldBe("Orch");
            var firstId = await WaitForPersistentSessionAsync(harness, agent.Id);

            var runtime = harness.Provider.GetRequiredService<AgentSessionRuntime>();
            await SessionExitObservation.ObserveMatchingAsync(
                runtime, firstId, 1, AgentExitReason.ProcessExited, CreateContext);
            await harness.Supervisor().TickAsync(CancellationToken.None);
            harness.Clock.Advance(TimeSpan.FromMinutes(1));
            await harness.Supervisor().TickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            resume.StartedHerdr.ShouldNotBeNull();
            resume.StartedHerdr!.TabLabel.ShouldBe("Orch");
            resume.StartedSessionId.ShouldBe(firstId);

            var resumedId = await WaitForPersistentSessionAsync(harness, agent.Id);
            await SessionExitObservation.ObserveMatchingAsync(
                runtime, resumedId, 1, AgentExitReason.ProcessExited, CreateContext);
            await harness.Supervisor().TickAsync(CancellationToken.None);
            harness.Clock.Advance(TimeSpan.FromMinutes(1));
            await harness.Supervisor().TickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            fresh.StartedHerdr.ShouldNotBeNull();
            fresh.StartedHerdr!.TabLabel.ShouldBe("Orch");
            fresh.StartedHerdr.ReusePaneOfSessionId.ShouldBeNull();
            fresh.StartedSessionId.ShouldBe(resumedId);
            fresh.StartedArgs.ShouldContain("--resume");
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Supervisor_preflight_refusal_records_failure_and_backoff_without_enqueue()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var adapter = new FakeAgentProtocolAdapter();
            await using var harness = BuildHarness(tempRoot, [adapter], definitionKind: "ClaudeCode");
            harness.Runner.PlacementCheck = _ =>
                throw new ConflictException("pane occupied", HerdrProblemTypes.PaneOccupied);
            var agent = await CreateNamedAlwaysOnHerdrAgentAsync(harness, tempRoot);

            await harness.Supervisor().TickAsync(CancellationToken.None);
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await harness.Supervisor().TickAsync(CancellationToken.None);
            try
            {
                await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch
            {
                // preflight throws before enqueue; idle wait should be a no-op
            }

            adapter.StartedHerdr.ShouldBeNull();
            harness.Runner.CheckCalls.Count.ShouldBeGreaterThanOrEqualTo(1);
            await using var verify = CreateContext();
            var state = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
            state.RestartBackoffFailures.ShouldBeGreaterThanOrEqualTo(1);
            state.NextRestartAt.ShouldNotBeNull();
            (await verify.AgentSessions.CountAsync(s => s.Cwd.StartsWith(tempRoot))).ShouldBe(0);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    // ---------- helpers ----------

    /// <summary>
    /// Waits for supervision to have actually booted the agent, rather than assuming two ticks and
    /// an idle launch queue guarantee it. The supervisor sweeps the whole shared database, and
    /// other suites register their own (SessionHealthTests, BridgeQueueHarness) — one of them can
    /// consume this agent's scheduled restart, so this harness's queue launches nothing and the
    /// session id is still null. That surfaced as an ArgumentNullException from Guid.Parse with
    /// nothing to say why.
    /// </summary>
    private static async Task<Guid> WaitForPersistentSessionAsync(Harness harness, Guid agentId)
    {
        var service = harness.Scope.ServiceProvider.GetRequiredService<AgentService>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        string? sessionId = null;
        while (DateTime.UtcNow < deadline)
        {
            sessionId = (await service.GetByIdAsync(agentId, CancellationToken.None)).PersistentSessionId;
            if (!string.IsNullOrWhiteSpace(sessionId))
                return Guid.Parse(sessionId);

            await Task.Delay(100);
        }

        throw new TimeoutException(
            $"Agent {agentId} never got a persistent session: supervision did not boot it within 15s.");
    }

    internal static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    internal static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), $"antiphon-supervision-tests-{Guid.NewGuid():N}");

    private static async Task<AgentDetailDto> CreateNamedAlwaysOnHerdrAgentAsync(Harness harness, string tempRoot)
    {
        var workspace = Path.Combine(tempRoot, $"agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var agent = await harness.Scope.ServiceProvider.GetRequiredService<AgentService>()
            .CreateAsync(
                new CreateAgentRequest(
                    "Supervised Named",
                    workspace,
                    SessionBackend: SessionBackend.Herdr,
                    AlwaysOn: true,
                    HerdrWorkspaceLabel: "PredictionMarkets",
                    HerdrTabLabel: "Orch"),
                CancellationToken.None);
        var db = harness.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var entity = await db.Agents.SingleAsync(a => a.Id == agent.Id);
        entity.AlwaysOn = true;
        entity.SessionBackend = SessionBackend.Herdr;
        entity.Kind = AgentKind.ClaudeCode;
        await db.SaveChangesAsync();
        return agent;
    }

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

    private sealed class StubRunnerClient : ISessionRunnerClient
    {
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, 0));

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

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, 0));

        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct)
            => throw new NotSupportedException();
    }
}