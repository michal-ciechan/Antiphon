using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RunnerAlarmStoreTests
{
    [Test]
    public async Task Alarm_reads_filter_open_non_specialist_tasks_live_sessions_queued_rows_and_repository_paths()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var at = DateTime.UnixEpoch.AddDays(1);
        var parent = Guid.NewGuid();
        var open = Task(at, "server2", AgentTaskStatus.Working, AgentTaskRole.Code, parent, "C:/repo/open");
        var check = Task(at, "server2", AgentTaskStatus.Working, AgentTaskRole.Check, parent, "C:/repo/check");
        var done = Task(at, "server2", AgentTaskStatus.Succeeded, AgentTaskRole.Code, parent, "C:/repo/done");
        var other = Task(at, "other", AgentTaskStatus.Queued, AgentTaskRole.Code, parent, "");
        var landing = Task(at, null, AgentTaskStatus.Succeeded, AgentTaskRole.Code, parent, "C:/repo/landing");
        var running = Session(at, "server2", SessionStatus.Running);
        var stopping = Session(at, "server2", SessionStatus.Stopping);
        var stopped = Session(at, "server2", SessionStatus.Stopped);
        var waiting = Message(running.Id, QueuedMessageStatus.Pending, 0);
        var tried = Message(running.Id, QueuedMessageStatus.Pending, 1);
        var sent = Message(stopping.Id, QueuedMessageStatus.Sent, 0);
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.AddRange(running, stopping, stopped);
            seed.AgentTasks.AddRange(open, check, done, other, landing);
            seed.Projects.AddRange(
                new Project { Id = Guid.NewGuid(), Name = "live " + Guid.NewGuid().ToString("N"), GitRepositoryUrl = "https://example.test/a.git",
                    LocalRepositoryPath = "C:/repo/project", CreatedAt = at, UpdatedAt = at },
                new Project { Id = Guid.NewGuid(), Name = "archived " + Guid.NewGuid().ToString("N"), GitRepositoryUrl = "https://example.test/b.git",
                    LocalRepositoryPath = "C:/repo/archived", ArchivedAt = at, CreatedAt = at, UpdatedAt = at });
            seed.AgentTaskLandRequests.Add(new AgentTaskLandRequest
            {
                Id = Guid.NewGuid(), TaskId = landing.Id, State = LandRequestState.Queued, IsPending = true, RequestedAt = at,
                LastEvaluatedAt = at, LastProgressAt = at,
            });
            seed.SessionQueuedMessages.AddRange(waiting, tried, sent);
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new RunnerAlarmStore(db);
        (await store.ListRepositoryPathsAsync(default)).ShouldBe(["C:/repo/project", "C:/repo/open", "C:/repo/landing"]);
        (await store.ListPinnedTasksAsync("server2", default))
            .ShouldBe([new RunnerAlarmPinnedTask(open.Id, parent, AgentTaskReplyTo.Session)]);
        (await store.CountLiveSessionsAsync("server2", default)).ShouldBe(2);
        (await store.FindQueuedMessageAsync(tried.Id, default)).ShouldBe(new RunnerAlarmQueuedMessage(QueuedMessageStatus.Pending, 1));
        (await store.FindQueuedMessageAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.ListUnattemptedPendingSessionsAsync([waiting.Id, tried.Id, sent.Id], default)).ShouldBe([running.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static AgentTask Task(DateTime at, string? runnerId, AgentTaskStatus status, AgentTaskRole role, Guid parent, string repoPath)
    {
        var task = Phase9Rows.Task(at, role: role, status: status);
        task.RunnerId = runnerId;
        task.ParentSessionId = parent;
        task.ReplyTo = AgentTaskReplyTo.Session;
        task.RepoPath = repoPath;
        return task;
    }

    private static AgentSession Session(DateTime at, string runnerId, SessionStatus status)
    {
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, status, at);
        session.RunnerId = runnerId;
        session.RunnerStoreId = Guid.NewGuid();
        session.RunnerCwd = "/work";
        return session;
    }

    private static SessionQueuedMessage Message(Guid sessionId, QueuedMessageStatus status, int attempts) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Body = "note", Status = status, DeliveryAttempts = attempts,
    };
}
