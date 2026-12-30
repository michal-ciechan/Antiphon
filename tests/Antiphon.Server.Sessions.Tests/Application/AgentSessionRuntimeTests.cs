using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
public partial class AgentSessionRuntimeTests
{
    [Test]
    public async Task SignalR_AgentTextDelta_routes_to_session_group_only_and_chunks_output()
    {
        var eventBus = new MockEventBus();
        var logPath = Path.Combine(Path.GetTempPath(), $"antiphon-runtime-tests-{Guid.NewGuid():N}");
        await using var provider = BuildProvider();
        var runtime = new AgentSessionRuntime(
            eventBus,
            Options.Create(new AgentSessionSettings
            {
                SignalRMaxChunkChars = 4,
                ReplayBufferMaxChars = 8,
                SessionLogPath = logPath
            }),
            provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<AgentSessionRuntime>.Instance);
        var sessionId = Guid.NewGuid();
        var otherSessionId = Guid.NewGuid();
        var adapter = new FakeAgentProtocolAdapter();
        runtime.Register(sessionId, adapter);
        runtime.Register(otherSessionId, new FakeAgentProtocolAdapter());

        adapter.Emit("ABCDEFGHIJ");

        await WaitUntilAsync(() => eventBus.PublishedEvents.Count >= 3);

        var events = eventBus.PublishedEvents;
        events.Count.ShouldBe(3);
        events.Select(e => e.Group).ShouldAllBe(g => g == AgentSessionGroups.Session(sessionId));
        events.Select(e => e.EventName).ShouldAllBe(e => e == "AgentTextDelta");
        runtime.GetBufferSnapshot(sessionId).Buffer.ShouldBe("ABCDEFGHIJ");
        runtime.GetBufferSnapshot(sessionId).LastSequence.ShouldBe(1);
        GetPayloadValue<long>(events[0].Payload, "sequence").ShouldBe(1);
        GetPayloadValue<long>(events[1].Payload, "sequence").ShouldBe(1);
        GetPayloadValue<long>(events[2].Payload, "sequence").ShouldBe(1);
        GetPayloadValue<string>(events[0].Payload, "text").ShouldBe("ABCD");
        GetPayloadValue<string>(events[2].Payload, "text").ShouldBe("IJ");

        DeleteDirectoryBestEffort(logPath);
    }

    [Test]
    public async Task Buffer_snapshot_reads_from_session_runner_after_backend_runtime_restart()
    {
        var eventBus = new MockEventBus();
        var sessionId = Guid.NewGuid();
        var runnerClient = new StaticSessionRunnerClient(
            new SessionRunnerBufferDto(sessionId, "0123456789ABCDE", 7));

        await using (var provider = BuildProvider())
        {
            var runtime = new AgentSessionRuntime(
                runnerClient,
                eventBus,
                Options.Create(new AgentSessionSettings
                {
                    SignalRMaxChunkChars = 16,
                    ReplayBufferMaxChars = 10
                }),
                provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                NullLogger<AgentSessionRuntime>.Instance);

            runtime.GetBufferSnapshot(sessionId).Buffer.ShouldBe("0123456789ABCDE");
        }

        await using (var provider = BuildProvider())
        {
            var restartedRuntime = new AgentSessionRuntime(
                runnerClient,
                eventBus,
                Options.Create(new AgentSessionSettings
                {
                    SignalRMaxChunkChars = 16,
                    ReplayBufferMaxChars = 10
                }),
                provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                NullLogger<AgentSessionRuntime>.Instance);

            restartedRuntime.GetBufferSnapshot(sessionId).Buffer.ShouldBe("0123456789ABCDE");
            restartedRuntime.GetBufferSnapshot(sessionId).LastSequence.ShouldBe(7);
        }
    }

    [Test]
    [NotInParallel("Pty")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Backend_runtime_can_send_input_to_live_runner_session_after_restart()
    {
        var eventBus = new MockEventBus();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-runtime-runner-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var runnerClient = new DirectSessionRunnerClient(Path.Combine(tempRoot, "session-runner-logs"));
        try
        {
            var sessionId = Guid.NewGuid();
            var startedAt = SessionGeneration.Normalize(DateTime.UtcNow);
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            {
                db.AgentSessions.Add(new AgentSession
                {
                    Id = sessionId, DefinitionName = "raw-shell", AgentKind = AgentKind.Raw,
                    Status = SessionStatus.Running, Cwd = tempRoot, Cols = 120, Rows = 30,
                    CreatedAt = startedAt, StartedAt = startedAt, LastSeenAt = startedAt,
                });
                await db.SaveChangesAsync();
            }
            var launchSpec = new AgentLaunchSpec(
                "raw-shell",
                AgentKind.Raw,
                OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh",
                OperatingSystem.IsWindows() ? ["/d", "/q", "/k", "@echo off & prompt $G"] : ["-i"],
                new Dictionary<string, string>(),
                tempRoot,
                120,
                30,
                SessionId: sessionId,
                AcceptedStartedAt: startedAt);
            await runnerClient.StartAsync(sessionId, launchSpec, CancellationToken.None);

            await using (var provider = BuildProvider(schema.ConnectionString))
            {
                var firstRuntime = new AgentSessionRuntime(
                    runnerClient,
                    eventBus,
                    Options.Create(new AgentSessionSettings()),
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    TimeProvider.System,
                    NullLogger<AgentSessionRuntime>.Instance);
                firstRuntime.ListLiveSessions().ShouldContain(sessionId);
            }

            await using (var provider = BuildProvider(schema.ConnectionString))
            {
                var restartedRuntime = new AgentSessionRuntime(
                    runnerClient,
                    eventBus,
                    Options.Create(new AgentSessionSettings { FirstDeltaTimeoutMs = 100 }),
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    TimeProvider.System,
                    NullLogger<AgentSessionRuntime>.Instance);

                restartedRuntime.ListLiveSessions().ShouldContain(sessionId);
                await restartedRuntime.SendInputAsync(sessionId, "echo AFTER_BACKEND_RESTART\r", CancellationToken.None);

                await WaitUntilAsync(() =>
                    restartedRuntime.GetBufferSnapshot(sessionId).Buffer.Contains(
                        "AFTER_BACKEND_RESTART",
                        StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    // The 2026-07-23 relaunch bug: the runner tailer numbers entries per tailer LIFETIME, so after
    // a session relaunch (same session id, fresh tailer, forked transcript) the new generation
    // re-issues low sequences. Sequence-keyed dedup dropped every new entry — reply routing went
    // silent. Dedup must key on the transcript line uuid, and stored sequences must be rebased to
    // stay session-monotonic so "latest turn" queries keep working.
    [Test]
    public async Task Transcript_entries_from_a_new_tailer_generation_survive_a_sequence_restart()
    {
        var sessionId = Guid.NewGuid();
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
        {
            db.AgentSessions.Add(new Antiphon.Server.Domain.Entities.AgentSession
            {
                Id = sessionId,
                DefinitionName = "claude",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = Path.GetTempPath(),
                Cols = 120,
                Rows = 30,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var logPath = Path.Combine(Path.GetTempPath(), $"antiphon-runtime-tests-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
            npgsql.SetPostgresVersion(16, 0);
        }));
        // CARD-1259 (dd039a405): transcript ingestion persists through SessionStateStore and hints
        // the action coordinator; without them every row is dropped as a persist failure.
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new SessionStateSettings()));
        services.AddSingleton<SessionStateCommandMetrics>();
        services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
        services.AddSingleton<SessionStateStore>();
        services.TryAddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<SessionRuntimeActionCoordinator>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        await using var provider = services.BuildServiceProvider();
        var runtime = new AgentSessionRuntime(
            new MockEventBus(),
            Options.Create(new AgentSessionSettings { SessionLogPath = logPath }),
            provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<AgentSessionRuntime>.Instance,
            states: provider.GetRequiredService<SessionStateStore>());

        try
        {
            // Generation 1 (original tailer).
            await runtime.ObserveTranscriptAsync(TranscriptEvent(sessionId, 1, "UserPrompt", "uuid-g1-a", "hello"), CancellationToken.None);
            await runtime.ObserveTranscriptAsync(TranscriptEvent(sessionId, 2, "AssistantText", "uuid-g1-b", "hi"), CancellationToken.None);

            // Generation 2 (relaunch): numbering restarts at 1, but the line is genuinely new.
            await runtime.ObserveTranscriptAsync(TranscriptEvent(sessionId, 1, "UserPrompt", "uuid-g2-a", "after relaunch"), CancellationToken.None);

            // Replayed history (same uuid, re-numbered) must dedup, not duplicate.
            await runtime.ObserveTranscriptAsync(TranscriptEvent(sessionId, 7, "UserPrompt", "uuid-g1-a", "hello"), CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var rows = await verify.TranscriptEntries
                .Where(t => t.AgentSessionId == sessionId)
                .OrderBy(t => t.Sequence)
                .ToListAsync();

            rows.Select(r => r.Text).ShouldBe(["hello", "hi", "after relaunch"]);
            rows.Select(r => r.Sequence).ShouldBe([1L, 2L, 3L], "the new generation's entry must be rebased past the session max");
        }
        finally
        {
            await using var cleanup = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            await cleanup.SessionRuntimeActions.Where(a => a.AgentSessionId == sessionId).ExecuteDeleteAsync();
            await cleanup.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).ExecuteDeleteAsync();
            await cleanup.AgentSessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync();
            DeleteDirectoryBestEffort(logPath);
        }
    }

    [Test]
    public async Task a_clean_process_exit_records_ProcessExit_when_no_prior_source()
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync();
        try
        {
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, 0, AgentExitReason.ProcessExited, 0, startedAt),
                CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var session = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            session.Status.ShouldBe(SessionStatus.Stopped);
            session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
        }
        finally
        {
            await CleanupSessionAsync(sessionId, agentId);
            DeleteDirectoryBestEffort(logPath);
        }
    }

    [Test]
    public async Task an_exit_event_does_not_overwrite_an_OperatorRequest_source()
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync(
            SessionTerminationSource.OperatorRequest);
        try
        {
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, 0, AgentExitReason.ProcessExited, 0, startedAt),
                CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var session = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            session.Status.ShouldBe(SessionStatus.Stopped);
            session.TerminationSource.ShouldBe(SessionTerminationSource.OperatorRequest);
        }
        finally
        {
            await CleanupSessionAsync(sessionId, agentId);
            DeleteDirectoryBestEffort(logPath);
        }
    }

    [Test]
    public async Task an_exit_event_backfills_ProcessExit_onto_an_already_closed_row_with_no_source()
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync(
            status: SessionStatus.Stopped);
        try
        {
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, 0, AgentExitReason.ProcessExited, 0, startedAt),
                CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var session = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            session.Status.ShouldBe(SessionStatus.Stopped);
            session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
            session.ExitCode.ShouldBe(0);
        }
        finally
        {
            await CleanupSessionAsync(sessionId, agentId);
            DeleteDirectoryBestEffort(logPath);
        }
    }

    [Test]
    public async Task a_cpu_spin_watchdog_exit_records_SystemRequest()
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync();
        try
        {
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, -1, AgentExitReason.CpuSpinKilled, 0, startedAt),
                CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var session = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            session.Status.ShouldBe(SessionStatus.Stopped);
            session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        }
        finally
        {
            await CleanupSessionAsync(sessionId, agentId);
            DeleteDirectoryBestEffort(logPath);
        }
    }

    [Test]
    public async Task HerdrPaneClosed_exit_is_Failed_not_a_clean_stop()
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync();
        try
        {
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, null, AgentExitReason.HerdrPaneClosed, 0, startedAt),
                CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var session = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            session.Status.ShouldBe(SessionStatus.Failed, "pane-closed is not operator Stopped");
            session.FailureReason.ShouldNotBeNull();
            session.FailureReason.ShouldContain("HerdrPaneClosed");
            session.HerdrSupervisionFailureKind.ShouldBe(HerdrSupervisionFailureKind.PaneClosed);
            (await verify.Agents.SingleAsync(a => a.Id == agentId)).Status.ShouldBe(AgentStatus.Failed);
        }
        finally
        {
            await CleanupSessionAsync(sessionId, agentId);
            DeleteDirectoryBestEffort(logPath);
        }
    }

    [Test]
    public async Task HerdrPaneLeftOpen_exit_is_Failed_and_records_the_warning_incident()
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync();
        try
        {
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, null, AgentExitReason.HerdrPaneLeftOpen, 0, startedAt),
                CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var session = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            session.Status.ShouldBe(SessionStatus.Failed);
            session.FailureReason.ShouldNotBeNull();
            session.FailureReason.ShouldContain("HerdrPaneLeftOpen");
            var incident = await verify.AgentIncidents.SingleAsync(
                i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.HerdrPaneLeftOpen);
            incident.Severity.ShouldBe(AlertSeverity.Warning);
            incident.AgentId.ShouldBe(agentId);
        }
        finally
        {
            await CleanupSessionAsync(sessionId, agentId);
            DeleteDirectoryBestEffort(logPath);
        }
    }

    [Test]
    public async Task HerdrLaunchDetectTimeout_exit_is_Failed_and_does_not_record_HerdrPaneLeftOpen()
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync();
        try
        {
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, null, AgentExitReason.HerdrLaunchDetectTimeout, 0, startedAt),
                CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var session = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            session.Status.ShouldBe(SessionStatus.Failed);
            session.FailureReason.ShouldNotBeNull();
            session.FailureReason.ShouldContain("HerdrLaunchDetectTimeout");
            session.HerdrSupervisionFailureKind.ShouldBe(HerdrSupervisionFailureKind.DetectTimeout);
            (await verify.AgentIncidents.CountAsync(
                i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.HerdrPaneLeftOpen))
                .ShouldBe(0, "idle-shell keep-pane is not a foreign-process warning; closing the pane recreates CARD-0383");
            (await verify.AgentIncidents.CountAsync(i => i.SessionId == sessionId))
                .ShouldBe(0, "detect-timeout keep-pane is a Failed launch, not an incident badge");
        }
        finally
        {
            await CleanupSessionAsync(sessionId, agentId);
            DeleteDirectoryBestEffort(logPath);
        }
    }

    [Test]
    [Arguments(AgentExitReason.HerdrChildGone, HerdrSupervisionFailureKind.ChildGone)]
    [Arguments(AgentExitReason.ProcessExited, HerdrSupervisionFailureKind.NonQualifying)]
    public async Task Terminal_exit_stamps_the_typed_evidence(AgentExitReason reason, HerdrSupervisionFailureKind expected)
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync();
        try
        {
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, null, reason, 0, startedAt), CancellationToken.None);
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            (await db.AgentSessions.SingleAsync(s => s.Id == sessionId)).HerdrSupervisionFailureKind.ShouldBe(expected);
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    [Test]
    public async Task A_pane_closed_exit_after_DetectTimeout_evidence_keeps_DetectTimeout()
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync();
        try
        {
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, null, AgentExitReason.HerdrLaunchDetectTimeout, 0, startedAt),
                CancellationToken.None);
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, null, AgentExitReason.HerdrPaneClosed, 0, startedAt),
                CancellationToken.None);
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            (await db.AgentSessions.SingleAsync(s => s.Id == sessionId)).HerdrSupervisionFailureKind.ShouldBe(HerdrSupervisionFailureKind.DetectTimeout);
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    /// <summary>CARD-2787: an end without code or signal is on the row, whoever closed it first.</summary>
    [Test]
    [Arguments(SessionStatus.Running, AgentExitReason.Unknown, null, true)]
    [Arguments(SessionStatus.Stopped, AgentExitReason.Unknown, null, true)]
    [Arguments(SessionStatus.Running, AgentExitReason.HerdrPaneLeftOpen, null, false)]
    [Arguments(SessionStatus.Running, AgentExitReason.ProcessExited, 1, false)]
    public async Task An_exit_without_evidence_is_recorded_as_a_confirmed_end(
        SessionStatus status, AgentExitReason reason, int? code, bool recorded)
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync(SessionTerminationSource.OperatorRequest, status);
        try
        {
            await using (var seed = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
                await seed.AgentSessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.StandingAgentId, agentId).SetProperty(s => s.RunnerId, "runner-a")
                    .SetProperty(s => s.RunnerStoreId, Guid.NewGuid()).SetProperty(s => s.RunnerCwd, "/work"));

            await runtime.ObserveExitAsync(new SessionRunnerExitedEvent(sessionId, code, reason, 0, startedAt), CancellationToken.None);

            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var row = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
            (row.FailureReason?.EndsWith(SessionEndProof.Runner) == true).ShouldBe(recorded);
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    [Test]
    public async Task An_operator_stopped_row_gets_no_evidence()
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync(SessionTerminationSource.OperatorRequest, SessionStatus.Stopped);
        try
        {
            await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, null, AgentExitReason.HerdrPaneClosed, 0, startedAt),
                CancellationToken.None);
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var row = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
            row.HerdrSupervisionFailureKind.ShouldBeNull();
            row.TerminationSource.ShouldBe(SessionTerminationSource.OperatorRequest);
            row.Status.ShouldBe(SessionStatus.Stopped);
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    [Test]
    [Arguments(SessionStatus.Starting, AgentExitReason.ProcessExited, 0)]
    [Arguments(SessionStatus.Running, AgentExitReason.KilledByRequest, 1)]
    [Arguments(SessionStatus.Stopping, AgentExitReason.CpuSpinKilled, -1)]
    [Arguments(SessionStatus.Running, AgentExitReason.HerdrPaneClosed, null)]
    [Arguments(SessionStatus.Running, AgentExitReason.HerdrPaneLeftOpen, null)]
    [Arguments(SessionStatus.Running, AgentExitReason.HerdrLaunchDetectTimeout, null)]
    public async Task An_exit_event_with_a_stale_generation_is_a_no_op_disposition(
        SessionStatus status, AgentExitReason reason, int? code)
    {
        var generationA = SessionGeneration.Normalize(DateTime.UtcNow.AddMinutes(-5));
        var generationB = SessionGeneration.Next(generationA, DateTime.UtcNow);
        var (sessionId, agentId, logPath, runtime, _) = await SeedRunningSessionAsync(status: status, acceptedGeneration: generationB);
        try
        {
            var disposition = await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, code, reason, 0, generationA), CancellationToken.None);
            disposition.ShouldBe(SessionExitDisposition.Stale);
            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var row = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            row.Status.ShouldBe(status);
            row.StartedAt.ShouldBe(generationB);
            row.ExitCode.ShouldBeNull();
            (await verify.Agents.SingleAsync(a => a.Id == agentId)).Status.ShouldBe(AgentStatus.Running);
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    [Test]
    public async Task An_exit_event_newer_than_the_row_is_Unknown_and_changes_nothing()
    {
        var generationA = SessionGeneration.Normalize(DateTime.UtcNow.AddMinutes(-5));
        var generationB = SessionGeneration.Next(generationA, DateTime.UtcNow);
        var (sessionId, agentId, logPath, runtime, _) = await SeedRunningSessionAsync(acceptedGeneration: generationA);
        try
        {
            var disposition = await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, 1, AgentExitReason.KilledByRequest, 0, generationB),
                CancellationToken.None);
            disposition.ShouldBe(SessionExitDisposition.Unknown);
            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    [Test]
    public async Task A_legacy_exit_event_without_a_generation_is_declined_and_reported_once()
    {
        var (sessionId, agentId, logPath, runtime, _) = await SeedRunningSessionAsync();
        try
        {
            for (var i = 0; i < 10; i++)
            {
                var disposition = await runtime.ObserveExitAsync(
                    new SessionRunnerExitedEvent(sessionId, 1, AgentExitReason.KilledByRequest, 0),
                    CancellationToken.None);
                disposition.ShouldBe(SessionExitDisposition.Missing);
            }

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    [Test]
    public async Task A_direct_overload_without_generation_cannot_close_a_reused_session()
    {
        var generationA = SessionGeneration.Normalize(DateTime.UtcNow.AddMinutes(-5));
        var generationB = SessionGeneration.Next(generationA, DateTime.UtcNow);
        var bus = new MockEventBus();
        var (sessionId, agentId, logPath, runtime, _) = await SeedRunningSessionAsync(
            acceptedGeneration: generationB, eventBus: bus);
        try
        {
            var disposition = await runtime.ObserveExitAsync(
                sessionId, 1, AgentExitReason.ProcessExited, CancellationToken.None);
            disposition.ShouldBe(SessionExitDisposition.Missing);
            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var row = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            row.Status.ShouldBe(SessionStatus.Running);
            row.StartedAt.ShouldBe(generationB);
            row.ExitCode.ShouldBeNull();
            row.EndedAt.ShouldBeNull();
            row.FailureReason.ShouldBeNull();
            (await verify.Agents.SingleAsync(a => a.Id == agentId)).Status.ShouldBe(AgentStatus.Running);
            bus.PublishedEvents.ShouldNotContain(e => e.EventName == "SessionExited");
            bus.PublishedEvents.ShouldNotContain(e => e.EventName == "AgentChanged");
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    [Test]
    public async Task A_stale_exit_never_backfills_an_already_closed_row()
    {
        var generationA = SessionGeneration.Normalize(DateTime.UtcNow.AddMinutes(-5));
        var generationB = SessionGeneration.Next(generationA, DateTime.UtcNow);
        var (sessionId, agentId, logPath, runtime, _) = await SeedRunningSessionAsync(
            SessionTerminationSource.Unknown, SessionStatus.Stopped, generationB);
        try
        {
            var disposition = await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, 1, AgentExitReason.KilledByRequest, 0, generationA),
                CancellationToken.None);
            disposition.ShouldBe(SessionExitDisposition.Stale);
            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var row = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            row.ExitCode.ShouldBeNull();
            row.TerminationSource.ShouldBe(SessionTerminationSource.Unknown);
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    [Test]
    public async Task A_matching_exit_still_backfills_an_already_closed_row()
    {
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync(
            status: SessionStatus.Stopped);
        try
        {
            var disposition = await runtime.ObserveExitAsync(
                new SessionRunnerExitedEvent(sessionId, 0, AgentExitReason.ProcessExited, 0, startedAt),
                CancellationToken.None);
            disposition.ShouldBe(SessionExitDisposition.Applied);
            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var session = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            session.Status.ShouldBe(SessionStatus.Stopped);
            session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
            session.ExitCode.ShouldBe(0);
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    [Test]
    public async Task A_persistence_failure_during_exit_close_publishes_nothing_and_a_matching_snapshot_recovers()
    {
        var interceptor = new ThrowOnceSaveInterceptor();
        var bus = new MockEventBus();
        var (sessionId, agentId, logPath, runtime, startedAt) = await SeedRunningSessionAsync(interceptor: interceptor, eventBus: bus);
        try
        {
            var evt = new SessionRunnerExitedEvent(sessionId, 1, AgentExitReason.KilledByRequest, 0, startedAt);
            var disposition = await runtime.ObserveExitAsync(evt, CancellationToken.None);
            disposition.ShouldBe(SessionExitDisposition.PersistenceFailed);
            bus.PublishedEvents.ShouldNotContain(e => e.EventName == "SessionExited");
            await using (var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
            }

            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext>(o => o.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
            services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            await using var provider = services.BuildServiceProvider();
            var recover = new AgentSessionRuntime(
                bus,
                Options.Create(new AgentSessionSettings { SessionLogPath = logPath }),
                provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                NullLogger<AgentSessionRuntime>.Instance);
            (await recover.ObserveExitAsync(evt, CancellationToken.None)).ShouldBe(SessionExitDisposition.Applied);
            await using var closed = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var row = await closed.AgentSessions.SingleAsync(s => s.Id == sessionId);
            row.Status.ShouldBe(SessionStatus.Failed);
            row.FailureReason.ShouldStartWith("Process exited (KilledByRequest, code 1)");
        }
        finally { await CleanupSessionAsync(sessionId, agentId); DeleteDirectoryBestEffort(logPath); }
    }

    private static async Task<(Guid SessionId, Guid AgentId, string LogPath, AgentSessionRuntime Runtime, DateTime StartedAt)> SeedRunningSessionAsync(
        SessionTerminationSource terminationSource = SessionTerminationSource.Unknown,
        SessionStatus status = SessionStatus.Running,
        DateTime? acceptedGeneration = null,
        ThrowOnceSaveInterceptor? interceptor = null,
        MockEventBus? eventBus = null)
    {
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var now = acceptedGeneration ?? DateTime.UtcNow;
        now = SessionGeneration.Normalize(now);
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId,
                DefinitionName = "claude",
                AgentKind = AgentKind.ClaudeCode,
                Status = status,
                TerminationSource = terminationSource,
                Cwd = Path.GetTempPath(),
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
            });
            db.Agents.Add(new Agent
            {
                Id = agentId,
                Name = $"herdr-exit-{sessionId:N}"[..40],
                Slug = $"herdr-exit-{sessionId:N}",
                WorkingDirectory = Path.GetTempPath(),
                Status = AgentStatus.Running,
                PersistentSessionId = sessionId.ToString("D"),
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var logPath = Path.Combine(Path.GetTempPath(), $"antiphon-runtime-herdr-exit-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o =>
        {
            o.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            });
            if (interceptor is not null)
                o.AddInterceptors(interceptor);
        });
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        var provider = services.BuildServiceProvider();
        var runtime = new AgentSessionRuntime(
            eventBus ?? new MockEventBus(),
            Options.Create(new AgentSessionSettings { SessionLogPath = logPath }),
            provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<AgentSessionRuntime>.Instance);
        return (sessionId, agentId, logPath, runtime, now);
    }

    private static async Task CleanupSessionAsync(Guid sessionId, Guid agentId)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        await db.AgentIncidents.Where(i => i.SessionId == sessionId || i.AgentId == agentId).ExecuteDeleteAsync();
        await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).ExecuteDeleteAsync();
        await db.Agents.Where(a => a.Id == agentId).ExecuteDeleteAsync();
        await db.AgentSessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync();
    }

    [Test]
    public void Error_stop_reason_is_an_idle_boundary_stop_sequence_is_not()
    {
        // CARD-0281: Grok's API-error TurnEnd is an idle boundary so dispatch runs on the
        // tailer poll. Claude's stubs are stop_sequence and must not gain this arm.
        AgentSessionRuntime.IsTurnBoundary(TurnEndEvent(TranscriptKinds.StopReasons.Error))
            .ShouldBeTrue();
        AgentSessionRuntime.IsTurnBoundary(TurnEndEvent(TranscriptKinds.StopReasons.EndTurn))
            .ShouldBeTrue();
        AgentSessionRuntime.IsTurnBoundary(TurnEndEvent(TranscriptKinds.StopReasons.Cancelled))
            .ShouldBeTrue();
        AgentSessionRuntime.IsTurnBoundary(TurnEndEvent("stop_sequence"))
            .ShouldBeFalse("Claude API-error stubs stay on the AssistantText arrival path");
    }

    [Test]
    public async Task Error_turn_end_is_acted_on_once_replay_dedups()
    {
        await using var f = await PersistFixture.CreateAsync();
        var first = TurnEndEvent(TranscriptKinds.StopReasons.Error, f.SessionId, uuid: "error-uuid-1");
        await f.Runtime.ObserveTranscriptAsync(first, CancellationToken.None);
        await f.Runtime.ObserveTranscriptAsync(first with { Sequence = 99 }, CancellationToken.None);
        var rows = await f.RowsAsync();
        rows.ShouldHaveSingleItem("replay of the same uuid must not persist a second TurnEnd");
        rows[0].StopReason.ShouldBe(TranscriptKinds.StopReasons.Error);
        await using var verify = f.Db();
        (await verify.SessionRuntimeActions.CountAsync(a => a.AgentSessionId == f.SessionId)).ShouldBe(1);
    }

    private static SessionRunnerTranscriptEvent TurnEndEvent(
        string stopReason, Guid? sessionId = null, string? uuid = null) =>
        new(
            sessionId ?? Guid.NewGuid(),
            Sequence: 1,
            Kind: TranscriptKinds.TurnEnd,
            Uuid: uuid ?? Guid.NewGuid().ToString("N"),
            ParentUuid: null,
            Timestamp: DateTimeOffset.UtcNow,
            Role: "assistant",
            Text: null,
            ToolName: null,
            ToolInput: null,
            ToolUseId: null,
            ToolIsError: null,
            StopReason: stopReason);

    private static SessionRunnerTranscriptEvent TranscriptEvent(
        Guid sessionId, long sequence, string kind, string uuid, string text) =>
        new(sessionId, sequence, kind, uuid, null, DateTimeOffset.UtcNow, "user", text, null, null, null, null, null);

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
                return;

            await Task.Delay(25);
        }

        predicate().ShouldBeTrue();
    }

    private static T GetPayloadValue<T>(object payload, string propertyName)
    {
        var value = payload.GetType().GetProperty(propertyName)!.GetValue(payload);
        return value.ShouldBeOfType<T>();
    }

    private static void DeleteDirectoryBestEffort(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return;

            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);

            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for PTY/session runner test directories.
        }
    }

    private static ServiceProvider BuildProvider(string? connectionString = null)
    {
        var services = new ServiceCollection();
        if (connectionString is not null)
            services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        return services.BuildServiceProvider();
    }

    private sealed class StaticSessionRunnerClient : ISessionRunnerClient
    {
        private readonly SessionRunnerBufferDto _buffer;

        public StaticSessionRunnerClient(SessionRunnerBufferDto buffer)
        {
            _buffer = buffer;
        }

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(_buffer);

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerTranscriptDto(sessionId, [], 0));

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }
}