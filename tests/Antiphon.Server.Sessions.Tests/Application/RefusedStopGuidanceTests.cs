using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// A refused stop stays refused until the runner no longer lists the process.
/// The stored reason is the sentence the operator follows.
/// </summary>
[Category("Integration")]
public class RefusedStopGuidanceTests
{
    private const string DesktopMismatch =
        "The process has no matching start time for this session. To avoid closing someone else's work, close only that process, then run scripts/antiphon restart-session-runner from the main checkout on the desktop, then retry.";

    private const string DesktopLegacy =
        "The desktop runner is too old to tell this session's process from another. From the main checkout on the desktop, run scripts/antiphon restart-session-runner, then retry.";

    private const string DesktopDelete =
        "If the desktop runner is too old to tell this session's process from another, run scripts/antiphon restart-session-runner from the main checkout on the desktop, then retry. If the process has no matching start time, close only that process, then run scripts/antiphon restart-session-runner from the main checkout on the desktop, then retry. Otherwise check the runner is connected, and retry.";

    private const string ConfirmStop =
        "Antiphon could not confirm the stop. Check the runner is connected, and retry.";

    private static string RemoteMismatch(string runnerId) =>
        "The process has no matching start time for this session. To avoid closing someone else's work, close only that process, then restart the "
        + runnerId + " session runner, then retry.";

    private static string RemoteDelete(string runnerId) =>
        "If the " + runnerId + " runner is too old to tell this session's process from another, restart the "
        + runnerId + " session runner, then retry. If the process has no matching start time, close only that process, then restart the "
        + runnerId + " session runner, then retry. Otherwise check the runner is connected, and retry.";

    [Before(Test)]
    public void Texts_stay_short_and_plain()
    {
        foreach (var text in new[] { DesktopMismatch, DesktopLegacy, DesktopDelete, ConfirmStop, RemoteMismatch("server2"), RemoteDelete("server2") })
        {
            Words(text).ShouldBeLessThan(60, text);
            text.Contains("generation", StringComparison.OrdinalIgnoreCase).ShouldBeFalse(text);
            text.Contains("cannot restore", StringComparison.Ordinal).ShouldBeFalse(text);
        }
    }

    [Test]
    [Arguments("none")]
    [Arguments("other")]
    public async Task Following_the_text_frees_the_agent_only_after_the_runner_forgets_the_process(string listedStart)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var started = SessionGeneration.Normalize(new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc));
        var clock = new FakeTimeProvider();
        clock.SetUtcNow(started);
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var listed = listedStart == "none" ? (DateTime?)null : SessionGeneration.Next(started, started.AddHours(1));
        var runner = new SessionReconciliationFixture.FakeRunnerClient
        {
            Sessions = [Listed(sessionId, started, "Running", listed)],
        };
        var alerts = new StopAlerts();
        await using var provider = BuildProvider(schema.ConnectionString, alerts);
        await using var db = schema.CreateDbContext();
        await SeedDesktopAsync(db, agentId, sessionId, started, clock);
        var (sessions, runtime) = BuildSessions(db, provider, runner, clock);
        var agents = BuildAgents(db, sessions, runtime, clock);

        await sessions.KillAsync(sessionId, SessionTerminationSource.OperatorRequest, CancellationToken.None);

        var refused = await ReadSessionAsync(schema, sessionId);
        refused.Status.ShouldBe(SessionStatus.Stopping);
        refused.FailureReason.ShouldBe(DesktopMismatch);
        alerts.Items.ShouldHaveSingleItem().Detail.ShouldBe($"Session {sessionId}. {DesktopMismatch}");

        runner.Sessions = [Listed(sessionId, started, "Exited", listed)];
        clock.Advance(TimeSpan.FromHours(2));
        await using (var scan = schema.CreateDbContext())
            await SessionReconciliationFixture.BuildService(scan, runner, new MockEventBus(), time: clock).ScanAsync(CancellationToken.None);

        var still = await ReadSessionAsync(schema, sessionId);
        still.Status.ShouldBe(SessionStatus.Stopping);
        still.FailureReason.ShouldBe(DesktopMismatch);
        var blocked = await Should.ThrowAsync<ConflictException>(() => agents.DeleteAsync(agentId, CancellationToken.None));
        blocked.Code.ShouldBe("agent_delete_session_live");
        blocked.Message.ShouldContain(DesktopDelete);
        blocked.Message.Contains("generation", StringComparison.OrdinalIgnoreCase).ShouldBeFalse();
        (await ReadSessionAsync(schema, sessionId)).Status.ShouldBe(SessionStatus.Stopping);
        (await AgentExistsAsync(schema, agentId)).ShouldBeTrue();

        await sessions.KillAsync(sessionId, SessionTerminationSource.OperatorRequest, CancellationToken.None);
        await using (var scan = schema.CreateDbContext())
            await SessionReconciliationFixture.BuildService(scan, runner, new MockEventBus(), time: clock).ScanAsync(CancellationToken.None);

        var retried = await ReadSessionAsync(schema, sessionId);
        retried.Status.ShouldBe(SessionStatus.Stopping);
        retried.FailureReason.ShouldBe(DesktopMismatch);
        alerts.Items.Count.ShouldBe(1);

        runner.Sessions = [];
        await using (var scan = schema.CreateDbContext())
            await SessionReconciliationFixture.BuildService(scan, runner, new MockEventBus(), time: clock).ScanAsync(CancellationToken.None);

        var freed = await ReadSessionAsync(schema, sessionId);
        freed.Status.ShouldBe(SessionStatus.Failed);
        freed.FailureReason.ShouldBe(SessionReconciliationService.RunnerUnknownSessionReason);
        db.ChangeTracker.Clear();
        await agents.DeleteAsync(agentId, CancellationToken.None);
        (await AgentExistsAsync(schema, agentId)).ShouldBeFalse();
    }

    [Test]
    public async Task Delete_of_a_server2_session_names_that_runner()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var started = SessionGeneration.Normalize(DateTime.UtcNow);
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        await using var db = schema.CreateDbContext();
        await SeedBoundAsync(db, agentId, sessionId, started, "server2");
        var agents = BuildAgents(db, new RecordingSessionStopper(), runtime: null, TimeProvider.System);

        var blocked = await Should.ThrowAsync<ConflictException>(() => agents.DeleteAsync(agentId, CancellationToken.None));

        blocked.Code.ShouldBe("agent_delete_session_live");
        blocked.Message.ShouldContain(RemoteDelete("server2"));
        blocked.Message.ShouldNotContain("main checkout");
        blocked.Message.ShouldNotContain("scripts/antiphon");
    }

    [Test]
    public async Task A_refused_server2_stop_stores_that_runners_sentence()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var started = SessionGeneration.Normalize(new DateTime(2026, 12, 29, 13, 0, 0, DateTimeKind.Utc));
        var clock = new FakeTimeProvider();
        clock.SetUtcNow(started);
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var runner = new SessionReconciliationFixture.FakeRunnerClient
        {
            Sessions = [Listed(sessionId, started, "Running", SessionGeneration.Next(started, started.AddHours(1)))],
        };
        await using var provider = BuildProvider(schema.ConnectionString, new StopAlerts());
        await using var db = schema.CreateDbContext();
        await SeedBoundAsync(db, agentId, sessionId, started, "server2");
        var (sessions, _) = BuildSessions(db, provider, runner, clock, new NamedRunnerDirectory("server2", runner));

        await sessions.KillAsync(sessionId, SessionTerminationSource.OperatorRequest, CancellationToken.None);

        var refused = await ReadSessionAsync(schema, sessionId);
        refused.Status.ShouldBe(SessionStatus.Stopping);
        refused.FailureReason.ShouldBe(RemoteMismatch("server2"));
    }

    [Test]
    public async Task An_unconfirmed_retry_does_not_tell_the_operator_to_close_a_process()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var started = SessionGeneration.Normalize(new DateTime(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc));
        var clock = new FakeTimeProvider();
        clock.SetUtcNow(started.AddHours(2));
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var runner = new SessionReconciliationFixture.FakeRunnerClient
        {
            Sessions = [Listed(sessionId, started, "Running", started)],
            KillGenerationResult = new RunnerKillGenerationResult(
                sessionId, false, KillGenerationOutcomes.ExitUnconfirmed, started),
        };
        var alerts = new StopAlerts();
        await using var db = schema.CreateDbContext();
        db.AgentSessions.Add(SessionRow(sessionId, started, SessionStatus.Stopping));
        db.Agents.Add(AgentRow(agentId, sessionId, "unconfirmed"));
        await db.SaveChangesAsync();

        await SessionReconciliationFixture.BuildService(db, runner, new MockEventBus(), alerts, time: clock)
            .ScanAsync(CancellationToken.None);

        var detail = alerts.Items.ShouldHaveSingleItem().Detail.ShouldNotBeNull();
        detail.ShouldContain(ConfirmStop);
        detail.ShouldNotContain("close only that process");
        (await ReadSessionAsync(schema, sessionId)).Status.ShouldBe(SessionStatus.Stopping);
        runner.KillGenerationCalls.ShouldBe([(sessionId, started)]);
    }

    private static SessionRunnerSessionDto Listed(Guid sessionId, DateTime started, string status, DateTime? accepted) =>
        new(sessionId, 4242, started, status, status == "Exited" ? 0 : null, AgentExitReason.Unknown, 1,
            AcceptedStartedAt: accepted);

    private static async Task SeedDesktopAsync(
        AppDbContext db, Guid agentId, Guid sessionId, DateTime started, TimeProvider clock)
    {
        db.AgentSessions.Add(SessionRow(sessionId, started, SessionStatus.Running));
        db.Agents.Add(AgentRow(agentId, sessionId, "desktop"));
        await db.SaveChangesAsync();
        _ = clock;
    }

    private static async Task SeedBoundAsync(
        AppDbContext db, Guid agentId, Guid sessionId, DateTime started, string runnerId)
    {
        var session = SessionRow(sessionId, started, SessionStatus.Running);
        session.RunnerId = runnerId;
        session.RunnerStoreId = Guid.NewGuid();
        session.RunnerCwd = "/work";
        db.AgentSessions.Add(session);
        db.Agents.Add(AgentRow(agentId, sessionId, runnerId));
        await db.SaveChangesAsync();
    }

    private static AgentSession SessionRow(Guid sessionId, DateTime started, SessionStatus status) => new()
    {
        Id = sessionId,
        DefinitionName = "fake",
        AgentKind = AgentKind.ClaudeCode,
        Status = status,
        Cwd = "/work",
        Cols = 120,
        Rows = 30,
        CreatedAt = started,
        StartedAt = started,
        LastSeenAt = started,
    };

    private static Agent AgentRow(Guid agentId, Guid sessionId, string marker) => new()
    {
        Id = agentId,
        Name = "refusal-" + marker,
        Slug = "refusal-" + marker + "-" + agentId.ToString("N")[..8],
        WorkingDirectory = "/work",
        Details = "Refusal walk.",
        Status = AgentStatus.Idle,
        PersistentSessionId = sessionId.ToString("D"),
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    private static async Task<AgentSession> ReadSessionAsync(IsolatedTestSchema schema, Guid sessionId)
    {
        await using var verify = schema.CreateDbContext();
        return await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
    }

    private static async Task<bool> AgentExistsAsync(IsolatedTestSchema schema, Guid agentId)
    {
        await using var verify = schema.CreateDbContext();
        return await verify.Agents.AsNoTracking().AnyAsync(a => a.Id == agentId);
    }

    private static ServiceProvider BuildProvider(string connectionString, IAlertService alerts)
    {
        var services = new ServiceCollection();
        services.AddSingleton(alerts);
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        return services.BuildServiceProvider();
    }

    private static (AgentSessionService Sessions, AgentSessionRuntime Runtime) BuildSessions(
        AppDbContext db, ServiceProvider provider, ISessionRunnerClient runner, TimeProvider clock,
        ISessionRunnerDirectory? directory = null)
    {
        var settings = Options.Create(new AgentSessionSettings
        {
            FirstDeltaTimeoutMs = 1_000,
            KillGraceMs = 100,
            SignalRMaxChunkChars = 16 * 1024,
            ReplayBufferMaxChars = 128 * 1024,
            SessionLogPath = "/tmp/refusal-walk",
        });
        var runtime = new AgentSessionRuntime(
            runner, new MockEventBus(), settings, provider.GetRequiredService<IServiceScopeFactory>(),
            clock, NullLogger<AgentSessionRuntime>.Instance);
        var sessions = new AgentSessionService(
            new AgentSessionStore(db),
            new UnusedWorktreeManager(),
            new WorkspaceHookService(new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance), NullLogger<WorkspaceHookService>.Instance),
            new UnusedAdapterFactory(),
            runtime,
            new MockEventBus(),
            new SessionMessageQueueService(provider.GetRequiredService<IServiceScopeFactory>(), runtime, new MockEventBus(), clock, NullLogger<SessionMessageQueueService>.Instance),
            provider.GetRequiredService<IServiceScopeFactory>(),
            settings,
            Options.Create(new SupervisionSettings()),
            clock,
            NullLogger<AgentSessionService>.Instance,
            directory: directory);
        return (sessions, runtime);
    }

    private static AgentService BuildAgents(
        AppDbContext db, IDelegateSessionStopper sessions, AgentSessionRuntime? runtime, TimeProvider clock) =>
        new(
            new AgentStore(db),
            new EfUnitOfWork(db),
            new HerdrLaneStore(db),
            new CardWorkflowRunFactory(clock),
            new MockEventBus(),
            clock,
            new NoOpDirectoryWriter(),
            NullLogger<AgentService>.Instance,
            sessions: sessions,
            runtime: runtime);

    private static int Words(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private sealed class StopAlerts : IAlertService
    {
        public List<AlertRaise> Items { get; } = [];

        public Task RaiseAsync(AlertRaise alert, CancellationToken ct)
        {
            Items.Add(alert);
            return Task.CompletedTask;
        }
    }

    private sealed class NamedRunnerDirectory(string runnerId, ISessionRunnerClient client) : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local => client;
        public ISessionRunnerClient Resolve(string? id) => client;
        public IReadOnlyList<string> KnownRunnerIds => [runnerId];
        public Guid? GetLiveStoreId(string? id) => null;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? id, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("unused"));
    }

    private sealed class UnusedAdapterFactory : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) =>
            throw new InvalidOperationException("The refusal walk does not launch a process.");
    }

    private sealed class UnusedWorktreeManager : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct) =>
            throw new InvalidOperationException("The refusal walk does not create a worktree.");

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class NoOpDirectoryWriter : IDirectoryWriter
    {
        public void CreateDirectory(string path) { }
    }
}
