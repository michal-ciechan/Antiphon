using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9WorkspaceUseAdmissionStoreTests
{
    [Test]
    public async Task Live_task_census_keeps_only_live_statuses_and_excludes_the_retiring_task()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        var retiring = Live(AgentTaskStatus.Working);
        var queued = Live(AgentTaskStatus.Queued);
        var dispatched = Live(AgentTaskStatus.Dispatched);
        var blocked = Live(AgentTaskStatus.Blocked);
        blocked.WorktreePath = "/trees/blocked";
        blocked.WorktreeBranch = "refs/heads/feat/blocked";
        var finished = Phase9Rows.Task(now, status: AgentTaskStatus.Succeeded);
        writer.AgentTasks.AddRange(retiring, queued, dispatched, blocked, finished);
        await writer.SaveChangesAsync();

        var rows = await new WorkspaceUseAdmissionStore(reader).ListLiveTaskWorkspacesAsync(retiring.Id, default);

        rows.Select(r => r.Id).ShouldBe(new[] { queued.Id, dispatched.Id, blocked.Id }, ignoreOrder: true);
        var projected = rows.Single(r => r.Id == blocked.Id);
        projected.WorktreePath.ShouldBe("/trees/blocked");
        projected.WorkingDirectory.ShouldBe(blocked.WorkingDirectory);
        projected.WorktreeBranch.ShouldBe("refs/heads/feat/blocked");
        reader.ChangeTracker.Entries().ShouldBeEmpty("the census is an untracked read");

        AgentTask Live(AgentTaskStatus status)
        {
            var task = Phase9Rows.Task(now, status: status);
            task.CompletedAt = null;
            return task;
        }
    }

    [Test]
    public async Task Owner_paths_list_live_session_cwds_then_running_or_pooled_agent_directories()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        writer.AgentSessions.AddRange(
            Session(SessionStatus.Starting, "/s/starting"), Session(SessionStatus.Running, "/s/running"),
            Session(SessionStatus.Stopping, "/s/stopping"), Session(SessionStatus.Failed, "/s/failed"));
        writer.Agents.AddRange(
            Agent("running", AgentStatus.Running, null, "/a/running"),
            Agent("pooled", AgentStatus.Ready, now, "/a/pooled"),
            Agent("idle", AgentStatus.Idle, null, "/a/idle"));
        await writer.SaveChangesAsync();

        var paths = await new WorkspaceUseAdmissionStore(reader).ListLiveOwnerPathsAsync(default);

        paths.Take(3).ShouldBe(new[] { "/s/starting", "/s/running", "/s/stopping" }, ignoreOrder: true);
        paths.Skip(3).ShouldBe(new[] { "/a/running", "/a/pooled" }, ignoreOrder: true);

        AgentSession Session(SessionStatus status, string cwd)
        {
            var session = Phase9Rows.Session(AgentKind.ClaudeCode, status, now);
            session.Cwd = cwd;
            return session;
        }

        Agent Agent(string name, AgentStatus status, DateTime? poolIdleSince, string directory) => new()
        {
            Id = Guid.NewGuid(), Name = "admission " + name, Slug = "admission-" + name,
            Status = status, PoolIdleSince = poolIdleSince, WorkingDirectory = directory,
        };
    }
}
