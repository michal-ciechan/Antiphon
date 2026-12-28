using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2145 S3. The non-arm-2 watchdog write must not replace a row whose status, token,
/// session, or attempt moved after the sweep judged it. One isolated database per test, so
/// the sweep sees only the rows this class seeds.
/// </summary>
[Category("Integration")]
public sealed class DeliveryWatchdogConditionalFailTests
{
    [Test]
    public async Task Arm1_lost_ownership_does_not_overwrite_a_newer_attempt()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var root = Directory.CreateTempSubdirectory("c2145-s3-");
        try
        {
            var parentId = Guid.NewGuid();
            var racedSessionId = Guid.NewGuid();
            var statusSessionId = Guid.NewGuid();
            var tokenSessionId = Guid.NewGuid();
            var sessionSessionId = Guid.NewGuid();
            var movedSessionId = Guid.NewGuid();
            var attemptSessionId = Guid.NewGuid();
            var dispatched = DateTime.UtcNow.AddMinutes(-11);
            await SeedSessionsAsync(schema.ConnectionString, root.FullName, dispatched, parentId,
                racedSessionId, statusSessionId, tokenSessionId, sessionSessionId, movedSessionId, attemptSessionId);

            var racedId = await SeedTaskAsync(schema.ConnectionString, root.FullName, parentId, racedSessionId, dispatched, "attempt and token");
            var statusId = await SeedTaskAsync(schema.ConnectionString, root.FullName, parentId, statusSessionId, dispatched, "status only");
            var tokenId = await SeedTaskAsync(schema.ConnectionString, root.FullName, parentId, tokenSessionId, dispatched, "token only");
            var sessionId = await SeedTaskAsync(schema.ConnectionString, root.FullName, parentId, sessionSessionId, dispatched, "session only");
            var attemptId = await SeedTaskAsync(schema.ConnectionString, root.FullName, parentId, attemptSessionId, dispatched, "attempt only");

            var racedAttempt = 0;
            var racedToken = Guid.Empty;
            var replacedToken = Guid.Empty;
            var attemptOnlyAttempt = 0;
            var cleanupCalls = 0;
            await using var sweep = Open(schema.ConnectionString);
            sweep.Dispatcher.BeforeNeverStartedCleanupAsync = (_, _, _) =>
            {
                cleanupCalls++;
                return Task.CompletedTask;
            };
            sweep.Dispatcher.DelayBeforeNeverStartedConditionalWriteAsync = async (id, ct) =>
            {
                await using var other = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
                var row = await other.AgentTasks.SingleAsync(t => t.Id == id, ct);
                if (id == racedId)
                {
                    row.Attempt += 1;
                    row.ConcurrencyToken = Guid.NewGuid();
                    racedAttempt = row.Attempt;
                    racedToken = row.ConcurrencyToken;
                }
                else if (id == statusId)
                {
                    row.Status = AgentTaskStatus.Working;
                }
                else if (id == tokenId)
                {
                    row.ConcurrencyToken = Guid.NewGuid();
                    replacedToken = row.ConcurrencyToken;
                }
                else if (id == sessionId)
                {
                    row.AgentSessionId = movedSessionId;
                }
                else if (id == attemptId)
                {
                    row.Attempt += 1;
                    attemptOnlyAttempt = row.Attempt;
                }

                await other.SaveChangesAsync(ct);
            };

            await sweep.Dispatcher.FailNeverStartedAsync(CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var raced = await verify.AgentTasks.SingleAsync(t => t.Id == racedId);
            var statusOnly = await verify.AgentTasks.SingleAsync(t => t.Id == statusId);
            var tokenOnly = await verify.AgentTasks.SingleAsync(t => t.Id == tokenId);
            var sessionMoved = await verify.AgentTasks.SingleAsync(t => t.Id == sessionId);
            var attemptOnly = await verify.AgentTasks.SingleAsync(t => t.Id == attemptId);
            var ids = new[] { racedId, statusId, tokenId, sessionId, attemptId };

            raced.Status.ShouldBe(AgentTaskStatus.Dispatched);
            raced.Attempt.ShouldBe(racedAttempt);
            raced.ConcurrencyToken.ShouldBe(racedToken);
            statusOnly.Status.ShouldBe(AgentTaskStatus.Working);
            tokenOnly.ConcurrencyToken.ShouldBe(replacedToken);
            tokenOnly.Status.ShouldBe(AgentTaskStatus.Dispatched);
            sessionMoved.AgentSessionId.ShouldBe(movedSessionId);
            sessionMoved.Status.ShouldBe(AgentTaskStatus.Dispatched);
            attemptOnly.Attempt.ShouldBe(attemptOnlyAttempt);
            attemptOnly.Status.ShouldBe(AgentTaskStatus.Dispatched);
            (await verify.AgentTaskEvents.CountAsync(e =>
                ids.Contains(e.AgentTaskId) && e.Type == AgentTaskEventType.Failed)).ShouldBe(0);
            (await verify.AgentTaskLandNotifications.CountAsync(n => ids.Contains(n.TaskId))).ShouldBe(0);
            cleanupCalls.ShouldBe(0);
            sweep.Stopper.Killed.ShouldNotContain(racedSessionId);
            sweep.Stopper.Killed.ShouldNotContain(statusSessionId);
            sweep.Stopper.Killed.ShouldNotContain(tokenSessionId);
            sweep.Stopper.Killed.ShouldNotContain(sessionSessionId);
            sweep.Stopper.Killed.ShouldNotContain(attemptSessionId);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Arm1_current_attempt_still_fails()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var root = Directory.CreateTempSubdirectory("c2145-s3-");
        try
        {
            var parentId = Guid.NewGuid();
            var sessionId = Guid.NewGuid();
            var dispatched = DateTime.UtcNow.AddMinutes(-11);
            await SeedSessionsAsync(schema.ConnectionString, root.FullName, dispatched, parentId, sessionId);
            var taskId = await SeedTaskAsync(schema.ConnectionString, root.FullName, parentId, sessionId, dispatched, "current attempt");
            var cleanupCalls = 0;
            await using var sweep = Open(schema.ConnectionString);
            sweep.Dispatcher.BeforeNeverStartedCleanupAsync = (_, _, _) =>
            {
                cleanupCalls++;
                return Task.CompletedTask;
            };

            await sweep.Dispatcher.FailNeverStartedAsync(CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var stored = await verify.AgentTasks.SingleAsync(t => t.Id == taskId);
            stored.Status.ShouldBe(AgentTaskStatus.Failed);
            (await verify.AgentTaskEvents.CountAsync(e =>
                e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Failed)).ShouldBe(1);
            cleanupCalls.ShouldBe(1);
            sweep.Stopper.Killed.ShouldContain(sessionId);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task SeedSessionsAsync(
        string connection, string cwd, DateTime at, Guid parentId, params Guid[] sessionIds)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        db.AgentSessions.Add(Session(parentId, cwd, at));
        foreach (var id in sessionIds)
            db.AgentSessions.Add(Session(id, cwd, at));
        await db.SaveChangesAsync();
    }

    private static AgentSession Session(Guid id, string cwd, DateTime at) => new()
    {
        Id = id,
        DefinitionName = "fake",
        AgentKind = AgentKind.ClaudeCode,
        Status = SessionStatus.Running,
        Cwd = cwd,
        Cols = 120,
        Rows = 30,
        CreatedAt = at,
        StartedAt = at,
        LastSeenAt = at,
    };

    private static async Task<Guid> SeedTaskAsync(
        string connection, string cwd, Guid parentId, Guid sessionId, DateTime dispatched, string title)
    {
        var id = Guid.NewGuid();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        db.AgentTasks.Add(new AgentTask
        {
            Id = id,
            RootTaskId = id,
            ParentSessionId = parentId,
            ReplyTo = AgentTaskReplyTo.Session,
            Title = "never started fence " + title,
            Goal = "Stay on the attempt the sweep judged.",
            Role = AgentTaskRole.Custom,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Frontier,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = cwd,
            AgentSessionId = sessionId,
            Status = AgentTaskStatus.Dispatched,
            CreatedAt = dispatched,
            DispatchedAt = dispatched,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static Sweep Open(string connection)
    {
        var stopper = new RecordingSessionStopper();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connection));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings()));
        services.AddSingleton<DeferredReportSweepMarks>();
        services.AddOptions<AgentRegistrySettings>();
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
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-c2145-wt"),
        });
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();
        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
        dispatcher.CatchUpOverride = (_, _) => Task.CompletedTask;
        return new Sweep(provider, scope, dispatcher, stopper);
    }

    private sealed class Sweep(
        ServiceProvider provider,
        IServiceScope scope,
        AgentTaskDispatcher dispatcher,
        RecordingSessionStopper stopper) : IAsyncDisposable
    {
        public AgentTaskDispatcher Dispatcher { get; } = dispatcher;
        public RecordingSessionStopper Stopper { get; } = stopper;

        public async ValueTask DisposeAsync()
        {
            scope.Dispose();
            await provider.DisposeAsync();
        }
    }
}
