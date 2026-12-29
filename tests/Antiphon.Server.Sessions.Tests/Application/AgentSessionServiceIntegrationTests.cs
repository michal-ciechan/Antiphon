using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Tests.Application;

[Category("GitIntegration")]
[NotInParallel("Pty")]
[ParallelLimiter<ProcessSpawnLimit>]
[Category("Integration")]
[Category("Slow")]
public class AgentSessionServiceIntegrationTests
{
    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Test]
    public async Task Cancellation_during_claude_minimum_floor_kills_the_started_runner_session()
    {
        await using var db = CreateContext();
        var scratch = Directory.CreateTempSubdirectory("c449-floor-");
        var graph = CreateGraph(scratch.FullName);
        db.Add(graph.Project);
        await db.SaveChangesAsync();
        var screen = new Antiphon.Agents.Pty.Tests.EffortTestScreen { Dialog = false };
        var atFloor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Two visible-output snapshots precede quiet; the third is the early trust check.
        screen.AfterSnapshot = f => { if (f.Snapshots == 3) atFloor.TrySetResult(); };
        var client = new ClaudeEffortRunner.Client(screen);
        var settings = ClaudeEffortRunner.Settings();
        settings.ClaudeReadyMinTotalWaitMs = 30_000;
        await using var adapter = new RunnerClaudeAdapter(client, Options.Create(settings));
        await using var provider = BuildProvider();
        var (service, _) = BuildServiceWithFakes(db, new MockEventBus(), provider, adapter,
            Path.Combine(scratch.FullName, "worktree"), new AgentSessionSettings
            { KillGraceMs = 100, SessionLogPath = Path.Combine(scratch.FullName, "logs") });
        using var cancel = new CancellationTokenSource();
        var launch = service.StartAsync(new StartAgentSessionRequest(graph.Card.Id, "claude", AgentKind.ClaudeCode, "do not send"),
            // No generation in the spec, as in production: the service takes it from the session row.
            ClaudeEffortRunner.Spec() with { Cwd = scratch.FullName, AcceptedStartedAt = null }, cancel.Token);
        try
        {
            await atFloor.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(50); // Cancel inside the standing floor, after the early check returned.
            launch.IsCompleted.ShouldBeFalse();
            screen.Snapshots.ShouldBe(3);
            await cancel.CancelAsync();
            var failure = await Should.ThrowAsync<InvalidOperationException>(() => launch);
            failure.Message.ShouldContain(AgentSessionService.NotReadyBase);
            var (stoppedId, stoppedGeneration) = client.GenerationKills.ShouldHaveSingleItem(
                "the real session-service failure path must kill the started runner session");
            client.KillCalls.ShouldBe(0, "cleanup names the generation it started, never only the session id");
            client.KillTokenWasCanceled.ShouldBeFalse("cleanup must not inherit the canceled launch token");
            await adapter.Exited.WaitAsync(TimeSpan.FromSeconds(30));
            screen.Writes.ShouldBeEmpty("neither the probe nor the boot prompt belongs before the floor");
            var session = await db.AgentSessions.SingleAsync(s => s.CardId == graph.Card.Id);
            stoppedId.ShouldBe(session.Id);
            SessionGeneration.Normalize(stoppedGeneration).ShouldBe(SessionGeneration.Normalize(session.StartedAt));
            session.Status.ShouldBe(SessionStatus.Failed);
            session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        }
        finally
        {
            await cancel.CancelAsync();
            try { await launch; } catch (Exception) { }
            await adapter.KillAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
            await adapter.Exited.WaitAsync(TimeSpan.FromSeconds(30));
            DeleteDirectoryBestEffort(scratch.FullName);
        }
    }

    [Test]
    public async Task AgentSessionService_start_to_first_text_delta_with_real_worktree_and_raw_pty()
    {
        SkipIfNotWindows();
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        await using var db = CreateContext();
        using var git = await GitTestEnvironment.CreateAsync();
        var graph = CreateGraph(git.RepoPath);
        db.Add(graph.Project);
        await db.SaveChangesAsync();

        var eventBus = new MockEventBus();
        await using var provider = BuildProvider();
        var service = BuildService(db, git.WorktreeRoot, eventBus, provider);
        var request = new StartAgentSessionRequest(
            graph.Card.Id,
            "raw-cmd",
            AgentKind.Raw,
            "echo HELLO_E05",
            Cols: 120,
            Rows: 30);
        var spec = new AgentLaunchSpec(
            "raw-cmd",
            AgentKind.Raw,
            Cmd,
            ["/d", "/q", "/k", "@echo off & prompt $G"],
            new Dictionary<string, string>(),
            git.RepoPath,
            120,
            30);

        var result = await service.StartAsync(request, spec, CancellationToken.None);

        result.FirstDeltaReceived.ShouldBeTrue();
        await WaitUntilAsync(() =>
            eventBus.PublishedEvents.Any(e =>
                e.Group == AgentSessionGroups.Session(result.SessionId)
                && e.EventName == "AgentTextDelta"
                && GetPayloadValue<string>(e.Payload, "text").Contains("HELLO_E05", StringComparison.OrdinalIgnoreCase)));
        service.GetBuffer(result.SessionId).ShouldContain("HELLO_E05", Case.Insensitive);

        var session = await db.AgentSessions.SingleAsync(s => s.Id == result.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        session.Cwd.ShouldBe(Path.GetFullPath(Path.Combine(git.WorktreeRoot, $"card-{graph.Card.Identifier}")));
        var attempt = await db.RunAttempts.SingleAsync(a => a.Id == result.RunAttemptId);
        attempt.Phase.ShouldBe(RunPhase.Succeeded);
        attempt.CompletedAt.ShouldNotBeNull();
        attempt.WorktreeId.ShouldBe(result.WorktreeId);
        var card = await db.Cards.SingleAsync(c => c.Id == graph.Card.Id);
        card.OwnerSessionId.ShouldBe(result.SessionId);
        card.CurrentWorktreeId.ShouldBe(result.WorktreeId);

        await service.KillAsync(result.SessionId, CancellationToken.None);
    }

    [Test]
    public async Task AgentSessionService_first_delta_timeout_ignores_startup_output_before_prompt()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-fake-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);

        try
        {
            var graph = CreateGraph(repoPath);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter
            {
                StartupOutput = "READY_BEFORE_PROMPT",
                NoiseDuringSendPrompt = "LATE_STARTUP_NOISE"
            };
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                new AgentSessionSettings
                {
                    FirstDeltaTimeoutMs = 100,
                    KillGraceMs = 100,
                    SignalRMaxChunkChars = 16 * 1024,
                    ReplayBufferMaxChars = 128 * 1024,
                    SessionLogPath = Path.Combine(tempRoot, "session-logs")
                });
            var request = new StartAgentSessionRequest(
                graph.Card.Id,
                "fake",
                AgentKind.Raw,
                "produce output after prompt",
                Cols: 120,
                Rows: 30);
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.Raw,
                "fake",
                [],
                new Dictionary<string, string>(),
                repoPath,
                120,
                30);

            var result = await service.StartAsync(request, spec, CancellationToken.None);

            result.FirstDeltaReceived.ShouldBeFalse();
            adapter.SentPrompt.ShouldBe("produce output after prompt");
            adapter.Killed.ShouldBeTrue();
            adapter.Disposed.ShouldBeTrue();
            service.GetBuffer(result.SessionId).ShouldContain("READY_BEFORE_PROMPT");
            service.GetBuffer(result.SessionId).ShouldContain("LATE_STARTUP_NOISE");
            var attempt = await db.RunAttempts.SingleAsync(a => a.Id == result.RunAttemptId);
            attempt.Phase.ShouldBe(RunPhase.TimedOut);
            attempt.CompletedAt.ShouldNotBeNull();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == result.SessionId);
            session.Status.ShouldBe(SessionStatus.Failed);
            session.FailureReason.ShouldBe("Timed out waiting for first agent output.");
            adapter.KillGenerationCalls.ShouldBe([SessionGeneration.Normalize(session.StartedAt)]);
            session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task AgentSessionService_start_reuses_existing_worktree_when_touch_rejects_legacy_path()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-legacy-worktree-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var legacyWorktreePath = Path.Combine(tempRoot, "legacy-root", "card-CARD-0001");
        Directory.CreateDirectory(repoPath);
        Directory.CreateDirectory(legacyWorktreePath);

        try
        {
            var graph = CreateGraph(repoPath);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var now = DateTime.UtcNow;
            var worktree = new Worktree
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                RepoPath = repoPath,
                Path = legacyWorktreePath,
                Branch = $"feat/card-{graph.Card.Identifier}",
                BaseRef = "main",
                Status = WorktreeStatus.Active,
                CreatedAt = now,
                LastTouchedAt = now,
                Card = graph.Card
            };
            graph.Card.CurrentWorktreeId = worktree.Id;
            graph.Card.CurrentWorktree = worktree;
            graph.Card.Worktrees.Add(worktree);
            db.Worktrees.Add(worktree);
            await db.SaveChangesAsync();

            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter { SynchronousPromptOutput = true, PromptOutput = "LEGACY_WORKTREE_OK" };
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                legacyWorktreePath,
                CreateSessionSettings(tempRoot),
                new TouchRejectingWorktreeManager());
            var request = new StartAgentSessionRequest(
                graph.Card.Id,
                "fake",
                AgentKind.Raw,
                "reuse legacy worktree",
                Cols: 120,
                Rows: 30);
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.Raw,
                "fake",
                [],
                new Dictionary<string, string>(),
                repoPath,
                120,
                30);

            var result = await service.StartAsync(request, spec, CancellationToken.None);

            result.FirstDeltaReceived.ShouldBeTrue();
            var attempt = await db.RunAttempts.SingleAsync(a => a.Id == result.RunAttemptId);
            attempt.WorktreeId.ShouldBe(worktree.Id);
            attempt.Phase.ShouldBe(RunPhase.Succeeded);
            var session = await db.AgentSessions.SingleAsync(s => s.Id == result.SessionId);
            session.Cwd.ShouldBe(legacyWorktreePath);
            session.Status.ShouldBe(SessionStatus.Running);

            await service.KillAsync(result.SessionId, CancellationToken.None);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Claude_start_uses_antiphon_session_id_as_claude_session_id()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-claude-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);

        try
        {
            var graph = CreateGraph(repoPath);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter { SynchronousPromptOutput = true, PromptOutput = "CLAUDE_READY" };
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                new AgentSessionSettings
                {
                    FirstDeltaTimeoutMs = 1_000,
                    KillGraceMs = 100,
                    SignalRMaxChunkChars = 16 * 1024,
                    ReplayBufferMaxChars = 128 * 1024,
                    SessionLogPath = Path.Combine(tempRoot, "session-logs")
                });
            var request = new StartAgentSessionRequest(
                graph.Card.Id,
                "fake",
                AgentKind.ClaudeCode,
                "start claude",
                Cols: 120,
                Rows: 30);
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.ClaudeCode,
                "fake",
                [],
                new Dictionary<string, string>(),
                repoPath,
                120,
                30);

            var result = await service.StartAsync(request, spec, CancellationToken.None);

            adapter.StartedArgs.ShouldContain("--session-id");
            adapter.StartedArgs.ShouldContain(result.SessionId.ToString("D"));
            adapter.StartedArgs.ShouldNotContain("--resume");

            await service.KillAsync(result.SessionId, CancellationToken.None);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Grok_start_uses_antiphon_session_id_as_grok_session_id()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-grok-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);

        try
        {
            var graph = CreateGraph(repoPath);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter { SynchronousPromptOutput = true, PromptOutput = "GROK_READY" };
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                new AgentSessionSettings
                {
                    FirstDeltaTimeoutMs = 1_000,
                    KillGraceMs = 100,
                    SignalRMaxChunkChars = 16 * 1024,
                    ReplayBufferMaxChars = 128 * 1024,
                    SessionLogPath = Path.Combine(tempRoot, "session-logs")
                });
            var request = new StartAgentSessionRequest(
                graph.Card.Id,
                "fake",
                AgentKind.Grok,
                "start grok",
                Cols: 120,
                Rows: 30);
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.Grok,
                "fake",
                ["--always-approve", "--no-alt-screen"],
                new Dictionary<string, string>(),
                repoPath,
                120,
                30);

            var result = await service.StartAsync(request, spec, CancellationToken.None);

            adapter.StartedArgs.ShouldContain("--session-id");
            adapter.StartedArgs.ShouldContain(result.SessionId.ToString("D"));
            adapter.StartedArgs.ShouldContain("--always-approve");
            adapter.StartedArgs.ShouldNotContain("--resume");

            await service.KillAsync(result.SessionId, CancellationToken.None);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Claude_resume_starts_existing_session_with_resume_argument()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-resume-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);
        Directory.CreateDirectory(worktreePath);

        try
        {
            var (graph, session) = await AddStoppedClaudeSessionAsync(db, repoPath, worktreePath);

            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter();
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                new AgentSessionSettings
                {
                    FirstDeltaTimeoutMs = 1_000,
                    KillGraceMs = 100,
                    SignalRMaxChunkChars = 16 * 1024,
                    ReplayBufferMaxChars = 128 * 1024,
                    SessionLogPath = Path.Combine(tempRoot, "session-logs")
                });
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.ClaudeCode,
                "fake",
                ["--session-id", Guid.NewGuid().ToString("D")],
                new Dictionary<string, string>(),
                repoPath,
                100,
                25);

            var result = await service.ResumeAsync(session.Id, spec, AgentSessionResumeMode.Resume, CancellationToken.None);

            result.SessionId.ShouldBe(session.Id);
            adapter.Started.ShouldBeTrue();
            adapter.StartedArgs.ShouldContain("--resume");
            adapter.StartedArgs.ShouldContain(session.Id.ToString("D"));
            adapter.StartedArgs.ShouldNotContain("--session-id");
            adapter.SentPrompt.ShouldBeEmpty();

            var refreshedSession = await db.AgentSessions.SingleAsync(s => s.Id == session.Id);
            refreshedSession.Status.ShouldBe(SessionStatus.Running);
            var refreshedCard = await db.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            refreshedCard.OwnerSessionId.ShouldBe(session.Id);

            await service.KillAsync(session.Id, CancellationToken.None);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Claude_resume_continue_uses_continue_argument_without_session_id()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-continue-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);
        Directory.CreateDirectory(worktreePath);

        try
        {
            var (_, session) = await AddStoppedClaudeSessionAsync(db, repoPath, worktreePath);
            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter();
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                CreateSessionSettings(tempRoot));
            var staleSessionId = Guid.NewGuid().ToString("D");
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.ClaudeCode,
                "fake",
                ["--resume", staleSessionId, "--session-id", Guid.NewGuid().ToString("D")],
                new Dictionary<string, string>(),
                repoPath,
                100,
                25);

            await service.ResumeAsync(session.Id, spec, AgentSessionResumeMode.Continue, CancellationToken.None);

            adapter.StartedArgs.ShouldContain("--continue");
            adapter.StartedArgs.ShouldNotContain("--resume");
            adapter.StartedArgs.ShouldNotContain("--session-id");
            adapter.StartedArgs.ShouldNotContain(staleSessionId);
            adapter.StartedArgs.ShouldNotContain(session.Id.ToString("D"));

            await service.KillAsync(session.Id, CancellationToken.None);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Claude_resume_new_starts_fresh_session_with_antiphon_session_id()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-new-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);
        Directory.CreateDirectory(worktreePath);

        try
        {
            var (_, session) = await AddStoppedClaudeSessionAsync(db, repoPath, worktreePath);
            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter();
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                CreateSessionSettings(tempRoot));
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.ClaudeCode,
                "fake",
                ["--resume", Guid.NewGuid().ToString("D"), "--continue"],
                new Dictionary<string, string>(),
                repoPath,
                100,
                25);

            await service.ResumeAsync(session.Id, spec, AgentSessionResumeMode.New, CancellationToken.None);

            adapter.StartedArgs.ShouldContain("--session-id");
            adapter.StartedArgs.ShouldContain(session.Id.ToString("D"));
            adapter.StartedArgs.ShouldNotContain("--resume");
            adapter.StartedArgs.ShouldNotContain("--continue");

            await service.KillAsync(session.Id, CancellationToken.None);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Claude_resume_missing_conversation_fails_with_recovery_prompt()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-missing-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);
        Directory.CreateDirectory(worktreePath);

        try
        {
            var (graph, session) = await AddStoppedClaudeSessionAsync(db, repoPath, worktreePath);
            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter
            {
                ReadyResult = false,
                StartupOutput = $"No conversation found with session ID: {session.Id}"
            };
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                CreateSessionSettings(tempRoot));
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.ClaudeCode,
                "fake",
                [],
                new Dictionary<string, string>(),
                repoPath,
                100,
                25);

            var ex = await Should.ThrowAsync<ConflictException>(() =>
                service.ResumeAsync(session.Id, spec, AgentSessionResumeMode.Resume, CancellationToken.None));

            ex.Message.ShouldBe(AgentSessionService.ClaudeSessionNotFoundFailureReason);
            adapter.Disposed.ShouldBeTrue();
            var refreshedSession = await db.AgentSessions.SingleAsync(s => s.Id == session.Id);
            refreshedSession.Status.ShouldBe(SessionStatus.Failed);
            refreshedSession.FailureReason.ShouldBe(AgentSessionService.ClaudeSessionNotFoundFailureReason);
            refreshedSession.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
            var refreshedCard = await db.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            refreshedCard.OwnerSessionId.ShouldBeNull();
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task RunAttempt_records_memory_killed_exit_reason()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-memory-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);

        try
        {
            var graph = CreateGraph(repoPath);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter
            {
                SynchronousPromptOutput = true,
                PromptOutput = "ALLOCATING",
                ExitReason = AgentExitReason.MemoryKilled,
                ExitCode = 137
            };
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                new AgentSessionSettings
                {
                    FirstDeltaTimeoutMs = 1_000,
                    KillGraceMs = 100,
                    SignalRMaxChunkChars = 16 * 1024,
                    ReplayBufferMaxChars = 128 * 1024,
                    SessionLogPath = Path.Combine(tempRoot, "session-logs"),
                    MemoryLimitMb = 128
                });
            var request = new StartAgentSessionRequest(
                graph.Card.Id,
                "fake",
                AgentKind.Raw,
                "allocate memory",
                Cols: 120,
                Rows: 30);
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.Raw,
                "fake",
                [],
                new Dictionary<string, string>(),
                repoPath,
                120,
                30);

            var result = await service.StartAsync(request, spec, CancellationToken.None);

            adapter.MemoryLimitMb.ShouldBe(128);
            adapter.Disposed.ShouldBeTrue();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == result.SessionId);
            session.Status.ShouldBe(SessionStatus.Failed);
            session.FailureReason.ShouldNotBeNull();
            session.FailureReason.ShouldContain("MemoryKilled");
            session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
            session.ExitCode.ShouldBe(137);
            var attempt = await db.RunAttempts.SingleAsync(a => a.Id == result.RunAttemptId);
            attempt.Phase.ShouldBe(RunPhase.Failed);
            attempt.ErrorDetails.ShouldNotBeNull();
            attempt.ErrorDetails.ShouldContain("MemoryKilled");
            attempt.ExitCode.ShouldBe(137);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task RunAttempt_uses_definition_version_at_launch_not_current()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-pin-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);

        try
        {
            var graph = CreateGraph(repoPath);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var pinnedDefinition = await db.BoardWorkflowDefinitions.SingleAsync(d => d.BoardId == graph.Card.BoardId);
            pinnedDefinition.Name = "Pinned V1";
            pinnedDefinition.Content = """
                ---
                name: Pinned V1
                ---
                V1 prompt for {{ issue.title }} on {{ workspace.branch }}
                """;
            pinnedDefinition.IsActive = false;
            var currentDefinition = new BoardWorkflowDefinition
            {
                Id = Guid.NewGuid(),
                BoardId = graph.Card.BoardId,
                Version = 2,
                Name = "Current V2",
                Content = """
                    ---
                    name: Current V2
                    ---
                    V2 prompt for {{ issue.title }}
                    """,
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                Board = graph.Card.Board
            };
            db.BoardWorkflowDefinitions.Add(currentDefinition);
            await db.SaveChangesAsync();

            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter { SynchronousPromptOutput = true, PromptOutput = "PIN_OK" };
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                new AgentSessionSettings
                {
                    FirstDeltaTimeoutMs = 1_000,
                    KillGraceMs = 100,
                    SignalRMaxChunkChars = 16 * 1024,
                    ReplayBufferMaxChars = 128 * 1024,
                    SessionLogPath = Path.Combine(tempRoot, "session-logs")
                });
            var request = new StartAgentSessionRequest(
                graph.Card.Id,
                "fake",
                AgentKind.Raw,
                "fallback prompt",
                Cols: 120,
                Rows: 30,
                BoardWorkflowDefinitionId: pinnedDefinition.Id,
                UseWorkflowPrompt: true);
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.Raw,
                "fake",
                [],
                new Dictionary<string, string>(),
                repoPath,
                120,
                30);

            var result = await service.StartAsync(request, spec, CancellationToken.None);

            adapter.SentPrompt.ShouldContain("V1 prompt");
            adapter.SentPrompt.ShouldContain($"feat/card-{graph.Card.Identifier}");
            adapter.SentPrompt.ShouldNotContain("V2 prompt");
            var attempt = await db.RunAttempts.SingleAsync(a => a.Id == result.RunAttemptId);
            attempt.BoardWorkflowDefinitionId.ShouldBe(pinnedDefinition.Id);
            attempt.Prompt.ShouldBe(adapter.SentPrompt);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task AgentSessionService_kill_marks_active_attempt_canceled_and_disposes_adapter()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-kill-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);
        Directory.CreateDirectory(worktreePath);

        try
        {
            var graph = CreateGraph(repoPath);
            db.Add(graph.Project);
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            var worktree = new Worktree
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                RepoPath = repoPath,
                Path = worktreePath,
                Branch = $"feat/card-{graph.Card.Identifier}",
                BaseRef = "main",
                Status = WorktreeStatus.Active,
                CreatedAt = now,
                LastTouchedAt = now,
                Card = graph.Card
            };
            var session = new AgentSession
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                WorktreeId = worktree.Id,
                DefinitionName = "fake",
                AgentKind = AgentKind.Raw,
                Status = SessionStatus.Running,
                Cwd = worktreePath,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
                Card = graph.Card,
                Worktree = worktree
            };
            var attempt = new RunAttempt
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                AgentSessionId = session.Id,
                WorktreeId = worktree.Id,
                AttemptNumber = 1,
                Phase = RunPhase.StreamingTurn,
                CreatedAt = now,
                StartedAt = now,
                LastEventAt = now,
                PhaseStartedAt = now,
                Prompt = "long running",
                Card = graph.Card,
                AgentSession = session,
                Worktree = worktree
            };
            db.AddRange(worktree, session, attempt);
            await db.SaveChangesAsync();

            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter();
            await using var provider = BuildProvider();
            var (service, runtime) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                new AgentSessionSettings
                {
                    FirstDeltaTimeoutMs = 100,
                    KillGraceMs = 100,
                    SignalRMaxChunkChars = 16 * 1024,
                    ReplayBufferMaxChars = 128 * 1024,
                    SessionLogPath = Path.Combine(tempRoot, "session-logs")
                });
            runtime.Register(session.Id, adapter);

            await service.KillAsync(session.Id, CancellationToken.None);

            adapter.Killed.ShouldBeTrue();
            adapter.Disposed.ShouldBeTrue();
            session.Status.ShouldBe(SessionStatus.Stopped);
            session.EndedAt.ShouldNotBeNull();
            attempt.Phase.ShouldBe(RunPhase.Canceled);
            attempt.CompletedAt.ShouldNotBeNull();
            eventBus.PublishedEvents.Single(e => e.EventName == "SessionExited")
                .Group.ShouldBe(AgentSessionGroups.Session(session.Id));
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task C691_kill_that_does_not_exit_keeps_the_runtime_and_attempt_owned()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-kill-timeout-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);
        Directory.CreateDirectory(worktreePath);

        try
        {
            var graph = CreateGraph(repoPath);
            db.Add(graph.Project);
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            var worktree = new Worktree
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                RepoPath = repoPath,
                Path = worktreePath,
                Branch = $"feat/card-{graph.Card.Identifier}",
                BaseRef = "main",
                Status = WorktreeStatus.Active,
                CreatedAt = now,
                LastTouchedAt = now,
                Card = graph.Card
            };
            var session = new AgentSession
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                WorktreeId = worktree.Id,
                DefinitionName = "fake",
                AgentKind = AgentKind.Raw,
                Status = SessionStatus.Running,
                Cwd = worktreePath,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
                Card = graph.Card,
                Worktree = worktree
            };
            var attempt = new RunAttempt
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                AgentSessionId = session.Id,
                WorktreeId = worktree.Id,
                AttemptNumber = 1,
                Phase = RunPhase.StreamingTurn,
                CreatedAt = now,
                StartedAt = now,
                LastEventAt = now,
                PhaseStartedAt = now,
                Prompt = "long running",
                Card = graph.Card,
                AgentSession = session,
                Worktree = worktree
            };
            db.AddRange(worktree, session, attempt);
            await db.SaveChangesAsync();

            var eventBus = new MockEventBus();
            var adapter = new FakeAgentProtocolAdapter { KillResult = false };
            await using var provider = BuildProvider();
            var (service, runtime) = BuildServiceWithFakes(
                db,
                eventBus,
                provider,
                adapter,
                worktreePath,
                new AgentSessionSettings
                {
                    FirstDeltaTimeoutMs = 100,
                    KillGraceMs = 100,
                    SignalRMaxChunkChars = 16 * 1024,
                    ReplayBufferMaxChars = 128 * 1024,
                    SessionLogPath = Path.Combine(tempRoot, "session-logs")
                });
            runtime.Register(session.Id, adapter);

            await service.KillAsync(session.Id, CancellationToken.None);

            adapter.Killed.ShouldBeTrue();
            adapter.Disposed.ShouldBeFalse("a failed kill must retain the live adapter for a retry");
            session.Status.ShouldBe(SessionStatus.Stopping);
            session.EndedAt.ShouldBeNull();
            session.FailureReason.ShouldContain("did not exit");
            attempt.Phase.ShouldBe(RunPhase.StreamingTurn);
            runtime.IsLiveOrUnknown(session.Id, null).ShouldBeTrue();
            eventBus.PublishedEvents.ShouldNotContain(e => e.EventName == "SessionExited");
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task AgentSessionService_turn_completion_timeout_marks_session_failed_and_retry_reuses_worktree()
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-retry-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);

        try
        {
            var graph = CreateGraph(repoPath);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var settings = new AgentSessionSettings
            {
                FirstDeltaTimeoutMs = 1_000,
                KillGraceMs = 100,
                SignalRMaxChunkChars = 16 * 1024,
                ReplayBufferMaxChars = 128 * 1024,
                SessionLogPath = Path.Combine(tempRoot, "session-logs")
            };
            var eventBus = new MockEventBus();
            await using var firstProvider = BuildProvider();
            var firstAdapter = new FakeAgentProtocolAdapter
            {
                SynchronousPromptOutput = true,
                PromptOutput = "FIRST_DELTA",
                TurnCompleted = false
            };
            var (firstService, _) = BuildServiceWithFakes(
                db,
                eventBus,
                firstProvider,
                firstAdapter,
                worktreePath,
                settings);
            var request = new StartAgentSessionRequest(
                graph.Card.Id,
                "fake",
                AgentKind.Raw,
                "first attempt",
                Cols: 120,
                Rows: 30);
            var spec = new AgentLaunchSpec(
                "fake",
                AgentKind.Raw,
                "fake",
                [],
                new Dictionary<string, string>(),
                repoPath,
                120,
                30);

            var firstResult = await firstService.StartAsync(request, spec, CancellationToken.None);

            firstResult.FirstDeltaReceived.ShouldBeTrue();
            firstAdapter.Killed.ShouldBeTrue();
            firstAdapter.Disposed.ShouldBeTrue();
            var firstSession = await db.AgentSessions.SingleAsync(s => s.Id == firstResult.SessionId);
            firstSession.Status.ShouldBe(SessionStatus.Failed);
            firstSession.FailureReason.ShouldBe("Timed out waiting for the agent turn to complete.");
            firstAdapter.KillGenerationCalls.ShouldBe([SessionGeneration.Normalize(firstSession.StartedAt)]);
            firstSession.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
            var firstAttempt = await db.RunAttempts.SingleAsync(a => a.Id == firstResult.RunAttemptId);
            firstAttempt.Phase.ShouldBe(RunPhase.TimedOut);

            await using var secondProvider = BuildProvider();
            var secondAdapter = new FakeAgentProtocolAdapter { SynchronousPromptOutput = true, PromptOutput = "SECOND_DELTA" };
            var (secondService, _) = BuildServiceWithFakes(
                db,
                eventBus,
                secondProvider,
                secondAdapter,
                worktreePath,
                settings);

            var secondResult = await secondService.StartAsync(
                request with { Prompt = "second attempt" },
                spec,
                CancellationToken.None);

            secondResult.FirstDeltaReceived.ShouldBeTrue();
            secondResult.WorktreeId.ShouldBe(firstResult.WorktreeId);
            var secondAttempt = await db.RunAttempts.SingleAsync(a => a.Id == secondResult.RunAttemptId);
            secondAttempt.Phase.ShouldBe(RunPhase.Succeeded);
            secondAttempt.AttemptNumber.ShouldBe(2);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    // ---- CARD-0691 D-4: a kill that cannot be delivered keeps its stop intent on record -------

    [Test]
    public async Task a_kill_whose_runner_call_throws_keeps_Stopping_and_names_the_reason()
    {
        var (sessionId, incidents) = await KillWithThrowingRunnerAsync(runnerId: null);

        await using var verify = CreateContext();
        var row = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
        row.Status.ShouldBe(SessionStatus.Stopping, "the stop intent is real (CARD-0256); the kill just did not land");
        row.FailureReason.ShouldBe("kill not delivered: runner unreachable (c691)");
        row.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        incidents.ShouldBeEmpty("a local session has no phone-home ledger to defer to");
    }

    [Test]
    public async Task a_kill_whose_runner_call_throws_records_a_deferred_kill_for_a_remote_session()
    {
        var runnerId = $"c691-{Guid.NewGuid():N}"[..13];
        var (sessionId, incidents) = await KillWithThrowingRunnerAsync(runnerId);

        await using var verify = CreateContext();
        var row = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
        row.Status.ShouldBe(SessionStatus.Stopping);
        var generation = SessionGeneration.Normalize(row.StartedAt);
        // The CARD-0679 D-7 ledger shape PhoneHomeDeferredKillTests asserts; RunnerSlotReconcileJob drains it.
        var intent = incidents.ShouldHaveSingleItem();
        intent.Kind.ShouldBe(AgentIncidentKind.RunnerSlotReleaseIntent);
        intent.FailureReason.ShouldBe($"pending:kill-generation:{runnerId}:{generation.Ticks}");
        intent.Message.ShouldContain("runner unreachable (c691)");
    }

    [Test]
    [Arguments("unconfirmed")]
    [Arguments("legacy")]
    [Arguments("unbound")]
    [Arguments("replaced")]
    [Arguments("conditional")]
    public async Task C2857_Failed_stop_survives_reconciliation_until_its_generation_exits(string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = schema.CreateDbContext();
        var cwd = Directory.GetCurrentDirectory();
        var (_, session) = await AddStoppedClaudeSessionAsync(db, cwd, cwd);
        session.Status = SessionStatus.Failed;
        session.FailureReason = "launch verification failed";
        session.TerminationSource = SessionTerminationSource.ProcessExit;
        await db.SaveChangesAsync();
        var id = session.Id;
        var generation = SessionGeneration.Normalize(session.StartedAt);
        var runner = new SessionReconciliationFixture.FakeRunnerClient
        {
            Sessions = [new(id, 123, generation, "Running", null, AgentExitReason.Unknown, 0,
                AcceptedStartedAt: generation)],
            KillGenerationResult = new(id, false, KillGenerationOutcomes.ExitUnconfirmed, generation),
        };
        await using var provider = BuildProvider(schema.ConnectionString);
        var log = new ListLogger<AgentSessionService>();
        var (service, _) = BuildServiceWithFakes(db, new MockEventBus(), provider, new FakeAgentProtocolAdapter(),
            cwd, CreateSessionSettings(cwd), runner: runner, directory: new LocalRunnerDirectory(runner), logger: log);
        if (scenario == "legacy") runner.Features = null;
        if (scenario == "unbound") runner.KillGenerationResult = new(id, false, KillGenerationOutcomes.Mismatch);
        if (scenario == "conditional")
            (await service.KillGenerationAsync(id, generation, SessionTerminationSource.SystemRequest, default)).ShouldBeFalse();
        else
            await service.KillAsync(id, SessionTerminationSource.OperatorRequest, default);

        runner.KillGenerationCalls.Count.ShouldBe(scenario == "legacy" ? 0 : 1);
        if (scenario is "legacy" or "unbound")
        {
            var warning = log.Entries.Single(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                && e.Message.Contains(id.ToString()));
            warning.Message.ShouldContain("Failed");
            if (scenario == "legacy")
            {
                warning.Message.ShouldContain("too old to tell this session's process from another");
                warning.Message.ShouldContain("scripts/antiphon restart-session-runner");
                warning.Message.ShouldNotContain("sessionGenerationV1");
            }
            else
            {
                warning.Message.ShouldContain("no matching start time");
                warning.Message.ShouldContain("close only that process");
                warning.Message.ShouldContain("scripts/antiphon restart-session-runner");
                warning.Message.ShouldNotContain("cannot restore");
            }
        }
        await using var scan = schema.CreateDbContext();
        var intent = (await scan.AgentIncidents.AsNoTracking().Where(i => i.SessionId == id &&
            i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent).ToListAsync()).ShouldHaveSingleItem();
        intent.Severity.ShouldBe(AlertSeverity.Warning);
        intent.FailureReason.ShouldBe($"pending:kill-generation:local:{generation.Ticks}");
        await SessionReconciliationFixture.BuildService(scan, runner, new MockEventBus()).ScanAsync(default);
        var stored = await scan.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id);
        stored.Status.ShouldBe(SessionStatus.Failed);
        stored.FailureReason.ShouldBe("launch verification failed");
        stored.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
        stored.EndedAt.ShouldBe(SessionGeneration.Normalize(session.EndedAt!.Value));

        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        async Task RetryAsync()
        {
            await using var tick = schema.CreateDbContext();
            await RunnerSlotService.ReconcilePendingReleasesAsync(new LocalRunnerDirectory(runner),
                new RunnerSlotStore(tick), new EfUnitOfWork(tick), default, clock, localCustodyOnly: scenario == "legacy");
        }
        await RetryAsync();
        runner.KillGenerationCalls.Count.ShouldBe(scenario == "legacy" ? 0 : 1, "an immediate scan respects the retry deadline");
        clock.Advance(TimeSpan.FromMinutes(3));
        if (scenario == "legacy")
        {
            await RetryAsync();
            runner.KillGenerationCalls.ShouldBeEmpty();
            runner.Features = [RunnerCapabilityFeatures.SessionGenerationV1];
            clock.Advance(TimeSpan.FromMinutes(3));
        }
        if (scenario == "replaced")
        {
            var next = generation.AddMinutes(1);
            await db.AgentSessions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.StartedAt, next).SetProperty(s => s.Status, SessionStatus.Running)
                .SetProperty(s => s.FailureReason, (string?)null).SetProperty(s => s.EndedAt, (DateTime?)null));
            runner.Sessions = [runner.Sessions.Single() with { AcceptedStartedAt = next }];
            runner.KillGenerationResult = null;
        }
        else
        {
            runner.KillGenerationResult = new(id, false, KillGenerationOutcomes.AlreadyExited, generation.AddSeconds(1));
            await RetryAsync();
            (await scan.AgentIncidents.AsNoTracking().SingleAsync(i => i.Id == intent.Id))
                .FailureReason.ShouldBe(intent.FailureReason);
            clock.Advance(TimeSpan.FromMinutes(3));
            runner.KillGenerationResult = new(id, false, KillGenerationOutcomes.AlreadyExited, generation);
        }
        var before = runner.KillGenerationCalls.Count;
        await RetryAsync();
        clock.Advance(TimeSpan.FromMinutes(3));
        await RetryAsync();
        runner.KillGenerationCalls.Count.ShouldBe(before + 1);
        runner.KillGenerationCalls.ShouldAllBe(call => call.Expected == generation && call.SessionId == id);
        runner.Killed.ShouldBeEmpty();
        // A probe begun before the stop can still carry the old Running sample.
        await using var stale = schema.CreateDbContext();
        await SessionReconciliationFixture.BuildService(stale, runner, new MockEventBus()).ScanAsync(default);
        var final = await scan.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id);
        final.Status.ShouldBe(scenario == "replaced" ? SessionStatus.Running : SessionStatus.Failed);
        final.FailureReason.ShouldBe(scenario == "replaced" ? null : "launch verification failed");
    }

    // ---- CARD-2438: a kill of a finished session must not reopen it as Stopping ---------------

    [Test]
    [Arguments(SessionStatus.Stopped)]
    [Arguments(SessionStatus.Failed)]
    public async Task C2438_kill_of_a_terminal_row_leaves_it_terminal_even_when_the_runner_is_gone(SessionStatus terminal)
    {
        await using var db = CreateContext();
        var workspace = Directory.CreateTempSubdirectory("c2438-kill-");
        try
        {
            var startedAt = DateTime.UtcNow.AddMinutes(-10);
            var endedAt = startedAt.AddMinutes(5);
            var session = new AgentSession
            {
                Id = Guid.NewGuid(), DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode,
                Status = terminal, Cwd = workspace.FullName, Cols = 120, Rows = 30,
                CreatedAt = startedAt, StartedAt = startedAt, LastSeenAt = endedAt, EndedAt = endedAt,
                FailureReason = terminal == SessionStatus.Failed ? "exited before the kill (c2438)" : null,
                TerminationSource = SessionTerminationSource.ProcessExit,
                RunnerId = $"c2438-{Guid.NewGuid():N}"[..14], RunnerStoreId = Guid.NewGuid(), RunnerCwd = "/work",
            };
            db.AgentSessions.Add(session);
            await db.SaveChangesAsync();
            // The runner that owned the session is gone: any kill call would fail, as on a retired runner.
            var adapter = new FakeAgentProtocolAdapter { ThrowOnKill = new HttpRequestException("runner retired (c2438)") };
            await using var provider = BuildProvider();
            var (service, runtime) = BuildServiceWithFakes(db, new MockEventBus(), provider, adapter,
                workspace.FullName, CreateSessionSettings(workspace.FullName));
            runtime.Register(session.Id, adapter);

            await service.KillAsync(session.Id, SessionTerminationSource.OperatorRequest, CancellationToken.None);

            adapter.Killed.ShouldBeTrue("a process the runtime may still hold is still reaped best-effort");
            adapter.Disposed.ShouldBeFalse("the failed kill confirmed no exit");
            await using var verify = CreateContext();
            var stored = await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id);
            stored.Status.ShouldBe(terminal, "a kill must never move a finished row back to Stopping");
            stored.EndedAt.ShouldNotBeNull().ShouldBe(endedAt, TimeSpan.FromMilliseconds(1));
            stored.LastSeenAt.ShouldBe(endedAt, TimeSpan.FromMilliseconds(1));
            stored.FailureReason.ShouldBe(session.FailureReason);
            stored.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
            (await verify.AgentIncidents.AnyAsync(i => i.SessionId == session.Id))
                .ShouldBeFalse("no deferred kill is recorded for a finished session");
        }
        finally
        {
            DeleteDirectoryBestEffort(workspace.FullName);
        }
    }

    private static async Task<(Guid SessionId, List<AgentIncident> Incidents)> KillWithThrowingRunnerAsync(string? runnerId)
    {
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-c691-kill-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var sessionId = Guid.NewGuid();
        try
        {
            var startedAt = DateTime.UtcNow.AddMinutes(-5);
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running, Cwd = tempRoot, Cols = 120, Rows = 30,
                CreatedAt = startedAt, StartedAt = startedAt, LastSeenAt = startedAt, RunnerId = runnerId,
                // CK_AgentSessions_RunnerBinding_AllOrNone: a runner binding is all three or none.
                RunnerStoreId = runnerId is null ? null : Guid.NewGuid(),
                RunnerCwd = runnerId is null ? null : "/work",
            });
            await db.SaveChangesAsync();
            var adapter = new FakeAgentProtocolAdapter { ThrowOnKill = new HttpRequestException("runner unreachable (c691)") };
            await using var provider = BuildProvider();
            var (service, runtime) = BuildServiceWithFakes(
                db, new MockEventBus(), provider, adapter, tempRoot, CreateSessionSettings(tempRoot));
            runtime.Register(sessionId, adapter);

            var thrown = await Should.ThrowAsync<HttpRequestException>(() => service.KillAsync(sessionId, CancellationToken.None));
            thrown.Message.ShouldBe("runner unreachable (c691)", "callers already catch and log the failed kill");
            adapter.Killed.ShouldBeTrue();

            await using var verify = CreateContext();
            var incidents = await verify.AgentIncidents.AsNoTracking()
                .Where(i => i.SessionId == sessionId).ToListAsync();
            return (sessionId, incidents);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task C691_delete_through_the_real_session_service_refuses_a_false_kill()
    {
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = false,
            ConfigureServices = services => services.AddScoped<IDelegateSessionStopper>(
                sp => sp.GetRequiredService<AgentSessionService>()),
        });
        h.Adapter.KillResult = false;
        using var scope = h.Provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<AgentService>();

        var refusal = await Should.ThrowAsync<ConflictException>(() => service.DeleteAsync(h.AgentId, CancellationToken.None));

        refusal.Code.ShouldBe("agent_delete_session_live");
        refusal.Message.ShouldContain(h.SessionId.ToString());
        refusal.Message.ShouldContain("close only that process");
        refusal.Message.ShouldContain("scripts/antiphon restart-session-runner");
        refusal.Message.ShouldContain("Otherwise check the runner is connected, and retry.");
        refusal.Message.ShouldNotContain("sessionGenerationV1");
        refusal.Message.ShouldNotContain("cannot restore");
        refusal.Message.ShouldNotContain("--hard");
        refusal.Message.ShouldNotContain("--kill-sessions");
        refusal.Message.ShouldNotContain("Stop the session, then delete the agent");
        await using var verify = CreateContext();
        (await verify.Agents.AnyAsync(a => a.Id == h.AgentId)).ShouldBeTrue();
        (await verify.AgentSessions.SingleAsync(s => s.Id == h.SessionId)).Status.ShouldBe(SessionStatus.Stopping);
        h.Adapter.KillGenerationCalls.ShouldHaveSingleItem();
        h.Adapter.KillCount.ShouldBe(0);
        h.Adapter.Disposed.ShouldBeFalse();
    }

    [Test]
    public async Task C691_cancellation_after_Stopping_records_the_remote_deferred_kill()
    {
        await using var db = CreateContext();
        var workspace = Directory.CreateTempSubdirectory("c691-cancel-");
        try
        {
            var now = DateTime.UtcNow.AddMinutes(-5);
            var session = new AgentSession
            {
                Id = Guid.NewGuid(), DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running, Cwd = workspace.FullName, CreatedAt = now, StartedAt = now,
                LastSeenAt = now, RunnerId = $"c691-{Guid.NewGuid():N}"[..13],
                RunnerStoreId = Guid.NewGuid(), RunnerCwd = workspace.FullName,
            };
            db.Add(session);
            await db.SaveChangesAsync();
            using var cancel = new CancellationTokenSource();
            var adapter = new FakeAgentProtocolAdapter
            {
                BeforeKill = () => cancel.Cancel(),
                ThrowOnKill = new OperationCanceledException(cancel.Token),
            };
            await using var provider = BuildProvider();
            var (service, runtime) = BuildServiceWithFakes(db, new MockEventBus(), provider, adapter,
                workspace.FullName, CreateSessionSettings(workspace.FullName));
            runtime.Register(session.Id, adapter);

            await Should.ThrowAsync<OperationCanceledException>(() => service.KillAsync(session.Id, cancel.Token));

            await using var verify = CreateContext();
            var stored = await verify.AgentSessions.SingleAsync(s => s.Id == session.Id);
            stored.Status.ShouldBe(SessionStatus.Stopping);
            var intent = (await verify.AgentIncidents.Where(i => i.SessionId == session.Id
                && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent).ToListAsync()).ShouldHaveSingleItem();
            intent.FailureReason.ShouldBe($"pending:kill-generation:{session.RunnerId}:{SessionGeneration.Normalize(stored.StartedAt).Ticks}");
            stored.FailureReason.ShouldContain("kill not delivered");
            adapter.Disposed.ShouldBeFalse();
        }
        finally { DeleteDirectoryBestEffort(workspace.FullName); }
    }

    [Test]
    [Arguments(SessionStatus.Failed)]
    [Arguments(SessionStatus.Stopped)]
    public async Task C691_delete_keeps_a_terminal_row_whose_remote_process_is_unknown(SessionStatus status)
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = false,
            ConfigureServices = services =>
            {
                services.AddSingleton<ISessionRunnerDirectory>(host.Directory);
                services.AddScoped<IDelegateSessionStopper>(sp => sp.GetRequiredService<AgentSessionService>());
            },
        });
        await h.Runtime.DisposeSessionAsync(h.SessionId);
        await using (var db = CreateContext())
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, status).SetProperty(s => s.RunnerId, host.AllowedRunnerId)
                .SetProperty(s => s.RunnerStoreId, host.StoreId).SetProperty(s => s.RunnerCwd, h.TempRoot));
        h.Runtime.ListLiveSessions().ShouldNotContain(h.SessionId);
        h.Runtime.IsLiveOrUnknown(h.SessionId, host.AllowedRunnerId).ShouldBeTrue();

        using var scope = h.Provider.CreateScope();
        var refusal = await Should.ThrowAsync<ConflictException>(() =>
            scope.ServiceProvider.GetRequiredService<AgentService>().DeleteAsync(h.AgentId, CancellationToken.None));

        refusal.Code.ShouldBe("agent_delete_session_live");
        await using var verify = CreateContext();
        (await verify.Agents.AnyAsync(a => a.Id == h.AgentId)).ShouldBeTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C1502_card_spawn_never_adopts_an_incomplete_worktree(bool incomplete)
    {
        // CARD-1448 D-1 / CARD-1502 (B): after a create conflict the card-spawn adopt skips a listed
        // worktree whose creation never completed; a complete one is still adopted (control).
        await using var db = CreateContext();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-c1502-{Guid.NewGuid():N}");
        var repoPath = Path.Combine(tempRoot, "repo");
        var worktreePath = Path.Combine(tempRoot, "worktree");
        Directory.CreateDirectory(repoPath);
        Directory.CreateDirectory(worktreePath);

        try
        {
            var graph = CreateGraph(repoPath);
            db.Add(graph.Project);
            await db.SaveChangesAsync();
            var settings = CreateSessionSettings(tempRoot);
            settings.FirstDeltaTimeoutMs = 100;
            await using var provider = BuildProvider();
            var (service, _) = BuildServiceWithFakes(
                db,
                new MockEventBus(),
                provider,
                new FakeAgentProtocolAdapter(),
                worktreePath,
                settings,
                new ConflictingWorktreeManager(graph.Card.Identifier, worktreePath, incomplete));
            var request = new StartAgentSessionRequest(graph.Card.Id, "fake", AgentKind.Raw, "prompt", Cols: 120, Rows: 30);
            var spec = new AgentLaunchSpec("fake", AgentKind.Raw, "fake", [], new Dictionary<string, string>(), repoPath, 120, 30);

            if (incomplete)
            {
                await Should.ThrowAsync<ConflictException>(() => service.StartAsync(request, spec, CancellationToken.None));
                (await db.Worktrees.AnyAsync(w => w.CardId == graph.Card.Id)).ShouldBeFalse("incomplete-not-adopted");
            }
            else
            {
                await service.StartAsync(request, spec, CancellationToken.None);
                (await db.Worktrees.SingleAsync(w => w.CardId == graph.Card.Id)).Path.ShouldBe(worktreePath, "complete-adopted");
            }
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    private static void SkipIfNotWindows()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new SkipTestException("Raw PTY integration uses Windows ConPTY in this test.");
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private static AgentSessionSettings CreateSessionSettings(string tempRoot) => new()
    {
        FirstDeltaTimeoutMs = 1_000,
        KillGraceMs = 100,
        SignalRMaxChunkChars = 16 * 1024,
        ReplayBufferMaxChars = 128 * 1024,
        SessionLogPath = Path.Combine(tempRoot, "session-logs")
    };

    private static async Task<(Graph Graph, AgentSession Session)> AddStoppedClaudeSessionAsync(
        AppDbContext db,
        string repoPath,
        string worktreePath)
    {
        var graph = CreateGraph(repoPath);
        db.Add(graph.Project);
        await db.SaveChangesAsync();

        var now = DateTime.UtcNow;
        var worktree = new Worktree
        {
            Id = Guid.NewGuid(),
            CardId = graph.Card.Id,
            RepoPath = repoPath,
            Path = worktreePath,
            Branch = $"feat/card-{graph.Card.Identifier}",
            BaseRef = "main",
            Status = WorktreeStatus.Active,
            CreatedAt = now,
            LastTouchedAt = now,
            Card = graph.Card
        };
        graph.Card.CurrentWorktreeId = worktree.Id;
        graph.Card.Worktrees.Add(worktree);
        db.Worktrees.Add(worktree);
        await db.SaveChangesAsync();

        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            CardId = graph.Card.Id,
            WorktreeId = worktree.Id,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Stopped,
            Cwd = worktreePath,
            Cols = 100,
            Rows = 25,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
            EndedAt = now,
            Card = graph.Card,
            Worktree = worktree
        };
        graph.Card.AgentSessions.Add(session);
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync();

        return (graph, session);
    }

    [Test]
    [Arguments(SessionStatus.Stopped, "arrival")]
    [Arguments(SessionStatus.Running, "arrival")]
    [Arguments(SessionStatus.Stopped, "ack")]
    [Arguments(SessionStatus.Running, "ack")]
    [Arguments(SessionStatus.Running, "error")]
    public async Task C2834_Delayed_first_stop_leaves_the_resumed_session_alone(SessionStatus initial, string delay)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = schema.CreateDbContext();
        var cwd = Directory.GetCurrentDirectory();
        var (_, session) = await AddStoppedClaudeSessionAsync(db, cwd, cwd);
        var original = SessionGeneration.Normalize(session.StartedAt);
        session.Status = initial;
        if (initial == SessionStatus.Running) session.EndedAt = null;
        await db.SaveChangesAsync();
        var runner = new FakeSessionRunnerClient();
        var replacement = new FakeAgentProtocolAdapter();
        var events = new MockEventBus();
        await using var provider = BuildProvider(schema.ConnectionString);
        var (service, runtime) = BuildServiceWithFakes(db, events, provider, replacement, cwd,
            CreateSessionSettings(cwd), runner: runner);
        runner.StopOverride = async (id, expected) =>
        {
            // G1 exits while the request (or its reply) is in transit. The real resume
            // publishes a new StartedAt and registers the replacement under the same id.
            await ResumeAfterExitAsync(db, service, session);
            if (delay == "error") throw new HttpRequestException("late stop error");
            if (delay == "arrival")
            {
                if (expected is null)
                    await replacement.KillAsync(TimeSpan.Zero, default);
                else if (!SessionGeneration.Equal(expected, replacement.StartedAcceptedGeneration))
                    return new(id, false, KillGenerationOutcomes.Mismatch, replacement.StartedAcceptedGeneration);
                else
                    await replacement.KillGenerationAsync(expected.Value, TimeSpan.Zero, default);
            }
            return new(id, true, KillGenerationOutcomes.Killed, original);
        };

        var stop = service.KillAsync(session.Id, SessionTerminationSource.OperatorRequest, default);
        if (delay == "error") await Should.ThrowAsync<HttpRequestException>(() => stop);
        else await stop;

        await AssertReplacementAsync(db, session.Id, original, replacement, runtime);
        runner.KillCalls.ShouldBe(0);
        runner.KillGenerationCalls.ShouldBe([(session.Id, original)]);
        events.PublishedEvents.ShouldNotContain(e => e.EventName == "SessionExited");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2834_Stall_scan_spares_a_resumed_later_entry(bool duringEarlierStop)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = schema.CreateDbContext();
        var cwd = Directory.GetCurrentDirectory();
        var (_, first) = await AddStoppedClaudeSessionAsync(db, cwd, Path.Combine(cwd, "first"));
        var (_, later) = await AddStoppedClaudeSessionAsync(db, cwd, cwd);
        var now = DateTime.UtcNow;
        foreach (var session in new[] { first, later })
        {
            var at = now.AddMinutes(session == first ? -10 : -5);
            session.StartedAt = at;
            session.Status = SessionStatus.Running;
            session.EndedAt = null;
            db.RunAttempts.Add(new RunAttempt
            {
                Id = Guid.NewGuid(), CardId = session.CardId!.Value, AgentSessionId = session.Id,
                AttemptNumber = 1, Phase = RunPhase.StreamingTurn, CreatedAt = at, StartedAt = at,
                LastEventAt = at, PhaseStartedAt = at, Prompt = "stall"
            });
        }
        await db.SaveChangesAsync();
        var original = SessionGeneration.Normalize(later.StartedAt);
        var runner = new FakeSessionRunnerClient();
        var replacement = new FakeAgentProtocolAdapter();
        var events = new MockEventBus();
        await using var provider = BuildProvider(schema.ConnectionString);
        var settings = CreateSessionSettings(cwd);
        settings.StallTimeoutMs = 1000;
        var (service, runtime) = BuildServiceWithFakes(db, events, provider, replacement, cwd, settings, runner: runner);
        runner.StopOverride = async (id, expected) =>
        {
            // Block either the earlier RPC, or G1's successful response, until G2 is live.
            if (id == (duringEarlierStop ? first.Id : later.Id))
                await ResumeAfterExitAsync(db, service, later);
            return new(id, true, KillGenerationOutcomes.Killed, expected);
        };
        await using var scan = schema.CreateDbContext();
        var detector = new RunAttemptStallDetector(new RunAttemptStallStore(scan), new EfUnitOfWork(scan),
            runtime, events, Options.Create(settings), new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now),
            NullLogger<RunAttemptStallDetector>.Instance);

        var count = await detector.ScanAsync(default);

        await AssertReplacementAsync(db, later.Id, original, replacement, runtime);
        runner.KillCalls.ShouldBe(0);
        runner.KillGenerationCalls.First().ShouldBe((first.Id, SessionGeneration.Normalize(first.StartedAt)));
        if (duringEarlierStop)
            replacement.KillGenerationCalls.ShouldBe([original]);
        else
            runner.KillGenerationCalls.Last().ShouldBe((later.Id, original));
        count.ShouldBe(1);
        events.PublishedEvents.Single(e => e.EventName == "RunAttemptStalled")
            .Group.ShouldBe(AgentSessionGroups.Session(first.Id));
        (await db.RunAttempts.AsNoTracking().SingleAsync(a => a.AgentSessionId == later.Id))
            .Phase.ShouldBe(RunPhase.StreamingTurn);
        scan.ChangeTracker.Clear();
        (await detector.ScanAsync(default)).ShouldBe(0);
        replacement.Killed.ShouldBeFalse();
    }

    private static async Task ResumeAfterExitAsync(AppDbContext db, AgentSessionService service, AgentSession session)
    {
        await db.Entry(session).ReloadAsync();
        session.Status = SessionStatus.Stopped;
        session.EndedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        var spec = new AgentLaunchSpec("fake", AgentKind.ClaudeCode, "fake", [],
            new Dictionary<string, string>(), session.Cwd, 100, 25);
        await service.ResumeAsync(session.Id, spec, AgentSessionResumeMode.Resume, default);
    }

    private static async Task AssertReplacementAsync(AppDbContext db, Guid id, DateTime original,
        FakeAgentProtocolAdapter replacement, AgentSessionRuntime runtime)
    {
        replacement.Started.ShouldBeTrue();
        replacement.StartedAcceptedGeneration.ShouldNotBeNull().ShouldBeGreaterThan(original);
        replacement.Killed.ShouldBeFalse("the delayed G1 stop ended G2");
        replacement.Disposed.ShouldBeFalse();
        runtime.ListLiveSessions().ShouldContain(id);
        var current = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id);
        current.StartedAt.ShouldBe(replacement.StartedAcceptedGeneration.Value);
        current.Status.ShouldBe(SessionStatus.Running);
        current.TerminationSource.ShouldBe(SessionTerminationSource.Unknown);
        current.FailureReason.ShouldBeNull();
        current.EndedAt.ShouldBeNull();
    }

    [Test]
    public async Task C2834_Legacy_runner_gets_neither_kill_and_one_visible_notice()
    {
        await using var db = CreateContext();
        var cwd = Directory.GetCurrentDirectory();
        var (_, session) = await AddStoppedClaudeSessionAsync(db, cwd, cwd);
        var runner = new FakeSessionRunnerClient { AdvertiseSessionGeneration = false };
        var alerts = new StopAlerts();
        await using var provider = BuildProvider(alerts: alerts);
        var (service, _) = BuildServiceWithFakes(db, new MockEventBus(), provider, new FakeAgentProtocolAdapter(),
            cwd, CreateSessionSettings(cwd), runner: runner);

        await service.KillAsync(session.Id, default);
        await service.KillAsync(session.Id, default);

        runner.KillCalls.ShouldBe(0);
        runner.KillGenerationCalls.ShouldBeEmpty();
        var warning = alerts.Items.ShouldHaveSingleItem();
        warning.SessionId.ShouldBe(session.Id);
        warning.Severity.ShouldBe(AlertSeverity.Warning);
        var legacy = warning.Detail.ShouldNotBeNull();
        legacy.ShouldContain("too old to tell this session's process from another");
        legacy.ShouldContain("scripts/antiphon restart-session-runner");
        legacy.ShouldNotContain("sessionGenerationV1");
    }

    [Test]
    public async Task Stop_without_a_matching_process_explains_how_to_recover()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = schema.CreateDbContext();
        var cwd = Directory.GetCurrentDirectory();
        var (_, session) = await AddStoppedClaudeSessionAsync(db, cwd, cwd);
        session.Status = SessionStatus.Running;
        session.EndedAt = null;
        await db.SaveChangesAsync();
        var runner = new FakeSessionRunnerClient
        {
            StopOverride = (id, _) => Task.FromResult(new RunnerKillGenerationResult(id, false, KillGenerationOutcomes.Mismatch))
        };
        var alerts = new StopAlerts();
        await using var provider = BuildProvider(schema.ConnectionString, alerts);
        var (service, _) = BuildServiceWithFakes(db, new MockEventBus(), provider, new FakeAgentProtocolAdapter(),
            cwd, CreateSessionSettings(cwd), runner: runner);

        await service.KillAsync(session.Id, SessionTerminationSource.OperatorRequest, default);

        runner.KillCalls.ShouldBe(0);
        runner.KillGenerationCalls.ShouldBe([(session.Id, SessionGeneration.Normalize(session.StartedAt))]);
        var warning = alerts.Items.ShouldHaveSingleItem();
        warning.SessionId.ShouldBe(session.Id);
        var detail = warning.Detail.ShouldNotBeNull();
        detail.ShouldContain("no matching start time");
        detail.ShouldContain("close only that process");
        detail.ShouldContain("scripts/antiphon restart-session-runner");
        detail.ShouldContain("main checkout");
        detail.ShouldNotContain("cannot restore");
        detail.ShouldNotContain("generation");
        var row = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id);
        row.Status.ShouldBe(SessionStatus.Stopping);
        row.FailureReason.ShouldBe(
            "The process has no matching start time for this session. To avoid closing someone else's work, close only that process, then run scripts/antiphon restart-session-runner from the main checkout on the desktop, then retry.");
    }

    [Test]
    public async Task C2834_Unreachable_runner_propagates_the_error_and_preserves_the_legacy_notice()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = schema.CreateDbContext();
        var cwd = Directory.GetCurrentDirectory();
        var (_, session) = await AddStoppedClaudeSessionAsync(db, cwd, cwd);
        session.Status = SessionStatus.Running;
        session.EndedAt = null;
        await db.SaveChangesAsync();
        var runner = new FakeSessionRunnerClient { CapabilityFailure = new(null, "transport", Definite: false) };
        var alerts = new StopAlerts();
        await using var provider = BuildProvider(schema.ConnectionString, alerts);
        var (service, _) = BuildServiceWithFakes(db, new MockEventBus(), provider, new FakeAgentProtocolAdapter(),
            cwd, CreateSessionSettings(cwd), runner: runner);

        var failure = await Should.ThrowAsync<RunnerLaunchDeferredException>(() =>
            service.KillAsync(session.Id, SessionTerminationSource.OperatorRequest, default));
        failure.Reason.ShouldBe("transport");
        alerts.Items.ShouldBeEmpty();
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id)).Status.ShouldBe(SessionStatus.Stopping);

        runner.CapabilityFailure = null;
        runner.AdvertiseSessionGeneration = false;
        await service.KillAsync(session.Id, SessionTerminationSource.OperatorRequest, default);
        var preserved = alerts.Items.ShouldHaveSingleItem().Detail.ShouldNotBeNull();
        preserved.ShouldContain("too old to tell this session's process from another");
        preserved.ShouldNotContain("sessionGenerationV1");
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id)).FailureReason
            .ShouldBe("The desktop runner is too old to tell this session's process from another. From the main checkout on the desktop, run scripts/antiphon restart-session-runner, then retry.");
        runner.KillCalls.ShouldBe(0);
        runner.KillGenerationCalls.ShouldBeEmpty();
    }

    private sealed class StopAlerts : IAlertService
    {
        public List<AlertRaise> Items { get; } = [];
        public Task RaiseAsync(AlertRaise alert, CancellationToken ct)
        {
            Items.Add(alert);
            return Task.CompletedTask;
        }
    }

    private static ServiceProvider BuildProvider(string? connectionString = null, IAlertService? alerts = null)
    {
        var services = new ServiceCollection();
        if (alerts is not null) services.AddSingleton(alerts);
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(connectionString ?? TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        return services.BuildServiceProvider();
    }

    private static AgentSessionService BuildService(
        AppDbContext db,
        string worktreeRoot,
        MockEventBus eventBus,
        ServiceProvider provider)
    {
        var sessionSettings = Options.Create(new AgentSessionSettings
        {
            FirstDeltaTimeoutMs = 5_000,
            KillGraceMs = 2_000,
            SignalRMaxChunkChars = 16 * 1024,
            ReplayBufferMaxChars = 128 * 1024,
            SessionLogPath = Path.Combine(worktreeRoot, "session-logs")
        });
        var runnerClient = new DirectSessionRunnerClient(Path.Combine(worktreeRoot, "session-runner-logs"));
        var runtime = new AgentSessionRuntime(
            runnerClient,
            eventBus,
            sessionSettings,
            provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<AgentSessionRuntime>.Instance);
        StartEventBridge(runnerClient, runtime);
        var hookRunner = new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance);
        var hookService = new WorkspaceHookService(hookRunner, NullLogger<WorkspaceHookService>.Instance);
        var worktreeManager = new WorktreeManager(
            Options.Create(new GitSettings
            {
                WorktreeBasePath = worktreeRoot,
                WorktreeStaleAfterDays = 7,
                WorktreeJanitorIntervalHours = 24
            }),
            TimeProvider.System,
            NullLogger<WorktreeManager>.Instance);
        var adapterFactory = new AgentProtocolAdapterFactory(Options.Create(new AgentRegistrySettings
        {
            DefaultDefinition = "raw-cmd",
            Definitions = { ["raw-cmd"] = new AgentDefinition { Kind = "Raw", Exe = Cmd } }
        }),
        runnerClient);

        return new AgentSessionService(
            new AgentSessionStore(db),
            worktreeManager,
            hookService,
            adapterFactory,
            runtime,
            eventBus,
            BuildMessageQueue(provider, runtime, eventBus),
            provider.GetRequiredService<IServiceScopeFactory>(),
            sessionSettings,
            BootPromptSettings,
            TimeProvider.System,
            NullLogger<AgentSessionService>.Instance);
    }

    /// <summary>
    /// Production boot-prompt retry count, with the 2s pause between attempts compressed away —
    /// these suites assert what a launch does, not how long it waits between typings.
    /// </summary>
    private static IOptions<SupervisionSettings> BootPromptSettings => Options.Create(
        new SupervisionSettings
        {
            DeliveryVerification = new DeliveryVerificationSettings { BootPromptRetryDelaySeconds = 0 },
        });

    private static SessionMessageQueueService BuildMessageQueue(
        ServiceProvider provider, AgentSessionRuntime runtime, MockEventBus eventBus) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            runtime,
            eventBus,
            TimeProvider.System,
            NullLogger<SessionMessageQueueService>.Instance);

    private static (AgentSessionService Service, AgentSessionRuntime Runtime) BuildServiceWithFakes(
        AppDbContext db,
        MockEventBus eventBus,
        ServiceProvider provider,
        IAgentProtocolAdapter adapter,
        string worktreePath,
        AgentSessionSettings settings,
        IWorktreeManager? worktreeManager = null,
        ISessionRunnerClient? runner = null,
        ISessionRunnerDirectory? directory = null,
        Microsoft.Extensions.Logging.ILogger<AgentSessionService>? logger = null)
    {
        var sessionSettings = Options.Create(settings);
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var runtime = runner is null
            ? new AgentSessionRuntime(eventBus, sessionSettings, scopes, TimeProvider.System, NullLogger<AgentSessionRuntime>.Instance)
            : new AgentSessionRuntime(runner, eventBus, sessionSettings, scopes, TimeProvider.System, NullLogger<AgentSessionRuntime>.Instance);
        var hookRunner = new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance);
        var hookService = new WorkspaceHookService(hookRunner, NullLogger<WorkspaceHookService>.Instance);
        var service = new AgentSessionService(
            new AgentSessionStore(db),
            worktreeManager ?? new FakeWorktreeManager(worktreePath),
            hookService,
            new FakeAdapterFactory(adapter, runtime),
            runtime,
            eventBus,
            BuildMessageQueue(provider, runtime, eventBus),
            provider.GetRequiredService<IServiceScopeFactory>(),
            sessionSettings,
            BootPromptSettings,
            TimeProvider.System,
            logger ?? NullLogger<AgentSessionService>.Instance, directory: directory);

        return (service, runtime);
    }

    private static void StartEventBridge(ISessionRunnerClient runnerClient, AgentSessionRuntime runtime)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var evt in runnerClient.StreamEventsAsync(CancellationToken.None))
                {
                    if (evt.Output is not null)
                    {
                        await runtime.ObserveOutputAsync(
                            evt.Output.SessionId,
                            evt.Output.Sequence,
                            evt.Output.Text,
                            CancellationToken.None);
                    }
                    else if (evt.Exited is not null)
                    {
                        await runtime.ObserveExitAsync(evt.Exited, CancellationToken.None);
                    }
                }
            }
            catch
            {
                // Test bridge exits when the direct runner event stream is closed.
            }
        });
    }

    private static Graph CreateGraph(string repoPath)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"Project {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            LocalRepositoryPath = repoPath,
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now
        };
        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = $"Board {Guid.NewGuid():N}",
            CreatedAt = now,
            UpdatedAt = now,
            Project = project
        };
        project.Boards.Add(board);
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            StateKey = "backlog",
            Name = "Backlog",
            ColumnOrder = 0,
            CardStatus = CardStatus.Backlog,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board
        };
        board.Columns.Add(column);
        var definition = new BoardWorkflowDefinition
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            Version = 1,
            Name = "Default",
            Content = """
                name: E05
                stages:
                  - name: Run
                    executorType: raw
                """,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board
        };
        board.WorkflowDefinitions.Add(definition);
        var card = new Card
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            BoardColumnId = column.Id,
            Identifier = $"E05-{Guid.NewGuid():N}"[..20],
            Title = "Start raw PTY",
            Status = CardStatus.Backlog,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board,
            BoardColumn = column
        };
        board.Cards.Add(card);
        column.Cards.Add(card);
        return new Graph(project, card);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
                return;

            await Task.Delay(50);
        }

        predicate().ShouldBeTrue();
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
            // Best-effort cleanup for temp worktree/session directories.
        }
    }

    private static T GetPayloadValue<T>(object payload, string propertyName)
    {
        var value = payload.GetType().GetProperty(propertyName)!.GetValue(payload);
        return value.ShouldBeOfType<T>();
    }

    private sealed record Graph(Project Project, Card Card);

    private sealed class FakeAdapterFactory : IAgentProtocolAdapterFactory
    {
        private readonly IAgentProtocolAdapter _adapter;
        private readonly AgentSessionRuntime _runtime;

        public FakeAdapterFactory(IAgentProtocolAdapter adapter, AgentSessionRuntime runtime)
        {
            _adapter = adapter;
            _runtime = runtime;
        }

        public IAgentProtocolAdapter Create(AgentKind kind)
        {
            if (kind == AgentKind.ClaudeCode && _adapter is FakeAgentProtocolAdapter fake)
                fake.WithClaudeDialogObservation();
            return new RuntimeRegisteringAdapter(_adapter, _runtime);
        }
    }

    private sealed class RuntimeRegisteringAdapter : IAgentProtocolAdapter
    {
        private readonly IAgentProtocolAdapter _inner;
        private readonly AgentSessionRuntime _runtime;
        private bool _registered;

        public RuntimeRegisteringAdapter(IAgentProtocolAdapter inner, AgentSessionRuntime runtime)
        {
            _inner = inner;
            _runtime = runtime;
        }

        public Task<int> Exited => _inner.Exited;
        public int? Pid => _inner.Pid;
        public AgentExitReason ExitReason => _inner.ExitReason;
        public string? AuditDirectory => _inner.AuditDirectory;
        public event Action<string>? OnTextDelta
        {
            add => _inner.OnTextDelta += value;
            remove => _inner.OnTextDelta -= value;
        }

        public async Task StartAsync(AgentLaunchSpec spec, CancellationToken ct)
        {
            if (!_registered && spec.SessionId is Guid sessionId)
            {
                _runtime.Register(sessionId, _inner);
                _registered = true;
            }

            await _inner.StartAsync(spec, ct);
        }

        public Task<bool> KillAsync(TimeSpan timeout, CancellationToken ct) => _inner.KillAsync(timeout, ct);
        public Task<AdapterGenerationKill> KillGenerationAsync(DateTime expectedAcceptedStartedAt, TimeSpan timeout, CancellationToken ct)
            => _inner.KillGenerationAsync(expectedAcceptedStartedAt, timeout, ct);
        public Task SendPromptAsync(string prompt, CancellationToken ct) => _inner.SendPromptAsync(prompt, ct);
        public Task<bool> WaitForFirstPromptOutputAsync(TimeSpan timeout, CancellationToken ct) => _inner.WaitForFirstPromptOutputAsync(timeout, ct);
        public Task SendInputAsync(string input, CancellationToken ct) => _inner.SendInputAsync(input, ct);
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => _inner.ResizeAsync(cols, rows, ct);
        public Task<bool> WaitForReadyAsync(CancellationToken ct) => _inner.WaitForReadyAsync(ct);
        public AgentLaunchBlock? LaunchBlock => _inner.LaunchBlock;
        public Task<AgentTurnResult> WaitForTurnCompleteAsync(CancellationToken ct) => _inner.WaitForTurnCompleteAsync(ct);
        public string SnapshotRawOutput() => _inner.SnapshotRawOutput();
        public Task<string> SnapshotRawOutputAsync(CancellationToken ct) => _inner.SnapshotRawOutputAsync(ct);
        public string SnapshotRenderedScreen() => _inner.SnapshotRenderedScreen();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class FakeWorktreeManager : IWorktreeManager
    {
        private readonly string _worktreePath;

        public FakeWorktreeManager(string worktreePath)
        {
            _worktreePath = worktreePath;
        }

        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
        {
            Directory.CreateDirectory(_worktreePath);
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new WorktreeInfo(
                cardId,
                repoPath,
                _worktreePath,
                $"feat/card-{cardId}",
                baseRef,
                now,
                now));
        }

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) =>
            Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) =>
            Task.FromResult(0);
    }

    private sealed class ConflictingWorktreeManager(string listedCardId, string listedPath, bool incomplete) : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct) =>
            throw new ConflictException($"Worktree path already exists: {listedPath}");

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult<IReadOnlyList<WorktreeInfo>>(
                [new WorktreeInfo(listedCardId, repoPath, listedPath, $"feat/card-{listedCardId}", "main", now, now)
                    { CreationIncomplete = incomplete }]);
        }

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) =>
            Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) =>
            Task.FromResult(0);
    }

    private sealed class TouchRejectingWorktreeManager : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct) =>
            throw new InvalidOperationException("Existing worktree should be reused.");

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) =>
            Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) =>
            throw new ValidationException(nameof(worktreePath), "Resolved worktree path must stay under Git:WorktreeBasePath.");

        public Task<int> PruneStaleAsync(CancellationToken ct) =>
            Task.FromResult(0);
    }

    private sealed class GitTestEnvironment : IDisposable
    {
        private GitTestEnvironment(string tempRoot, string repoPath, string worktreeRoot)
        {
            TempRoot = tempRoot;
            RepoPath = repoPath;
            WorktreeRoot = worktreeRoot;
        }

        public string TempRoot { get; }
        public string RepoPath { get; }
        public string WorktreeRoot { get; }

        public static async Task SkipIfGitUnavailableAsync()
        {
            try
            {
                await RunProcessAsync(Environment.CurrentDirectory, "git", ["--version"], throwOnError: true);
            }
            catch (Exception ex)
            {
                throw new SkipTestException($"git is required for AgentSessionService integration tests: {ex.Message}");
            }
        }

        public static async Task<GitTestEnvironment> CreateAsync()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-session-tests-{Guid.NewGuid():N}");
            var repoPath = Path.Combine(tempRoot, "repo");
            var worktreeRoot = Path.Combine(tempRoot, "worktrees");
            Directory.CreateDirectory(repoPath);
            Directory.CreateDirectory(worktreeRoot);

            await RunGitAsync(repoPath, "init");
            await RunGitAsync(repoPath, "config", "user.email", "test@antiphon.dev");
            await RunGitAsync(repoPath, "config", "user.name", "Antiphon Test");
            await File.WriteAllTextAsync(Path.Combine(repoPath, "README.md"), "# Test Repo");
            await RunGitAsync(repoPath, "add", "README.md");
            await RunGitAsync(repoPath, "commit", "-m", "Initial commit");
            await RunGitAsync(repoPath, "branch", "-M", "main");

            return new GitTestEnvironment(tempRoot, repoPath, worktreeRoot);
        }

        private static Task<string> RunGitAsync(string workingDirectory, params string[] arguments) =>
            RunProcessAsync(workingDirectory, "git", arguments, throwOnError: true);

        private static async Task<string> RunProcessAsync(
            string workingDirectory,
            string fileName,
            IReadOnlyList<string> arguments,
            bool throwOnError)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start {fileName}.");

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (throwOnError && process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"{fileName} {string.Join(" ", arguments)} failed with exit code {process.ExitCode}: {stderr}");

            return stdout;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(TempRoot))
                {
                    foreach (var file in Directory.EnumerateFiles(TempRoot, "*", SearchOption.AllDirectories))
                        File.SetAttributes(file, FileAttributes.Normal);

                    Directory.Delete(TempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup for PTY/git integration tests.
            }
        }
    }
}
