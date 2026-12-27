using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2805. The table of the shared rule. What its callers do with an answer is pinned with them.</summary>
[Category("Integration")]
public sealed class TaskSessionOwnershipTests
{
    private const TaskSessionUser Owner = TaskSessionUser.Owner, Others = TaskSessionUser.Others, Unknown = TaskSessionUser.Unknown;

    [Test]
    // A pool session: only another open task counts.
    [Arguments("pool", "Succeeded", "", Owner)]
    [Arguments("pool", "Failed", "", Owner)]
    [Arguments("pool", "Working", "", Owner)]
    [Arguments("pool", "Succeeded", "restarted", Owner)]
    [Arguments("pool", "Working", "no dispatch time", Owner)]
    [Arguments("pool", "Succeeded", "other open task", Others)]
    [Arguments("pool", "Succeeded", "other finished task", Owner)]
    // A standing agent goes on after its task, and after a restart in the middle of it.
    [Arguments("standing", "Succeeded", "", Others)]
    [Arguments("standing", "Canceled", "no dispatch time", Others)]
    [Arguments("standing", "Working", "", Owner)]
    [Arguments("standing", "Blocked", "restarted", Others)]
    [Arguments("standing", "Working", "other open task", Others)]
    [Arguments("standing", "Working", "no dispatch time", Unknown)]
    // The data does not decide it.
    [Arguments("deleted", "Succeeded", "", Unknown)]
    [Arguments("deleted", "Succeeded", "other open task", Others)]
    [Arguments("none", "Working", "", Unknown)]
    [Arguments("pool", "Succeeded", "another session", Unknown)]
    [Arguments("pool", "Working", "Stopping", Unknown)]
    [Arguments("pool", "Succeeded", "Stopped", Unknown)]
    [Arguments("pool", "Succeeded", "Starting", Owner)]
    public async Task A_session_belongs_to(string agent, string status, string special, TaskSessionUser expected)
    {
        var started = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        var agentId = Guid.NewGuid();
        var name = "use-" + agentId.ToString("N")[..8];
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode, Cwd = "/", Cols = 80, Rows = 24,
            Status = Enum.TryParse<SessionStatus>(special, out var row) ? row : SessionStatus.Running,
            CreatedAt = started, StartedAt = started, LastSeenAt = started,
        };
        var task = Task(Enum.Parse<AgentTaskStatus>(status));
        task.AgentId = agent == "none" ? null : agentId;
        task.DispatchedAt = special switch
        {
            "restarted" => started.AddMinutes(-5),
            "no dispatch time" => null,
            _ => started,
        };

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        // Never committed, so that no dispatcher of another test finds these tasks.
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.AgentSessions.Add(session);
        db.AgentTasks.Add(task);
        if (agent is "pool" or "standing")
            db.Agents.Add(new Agent
            {
                Id = agentId, Name = name, Slug = name, WorkingDirectory = "/", Details = "", IsPoolDelegate = agent == "pool",
                Kind = AgentKind.ClaudeCode, CreatedAt = started, UpdatedAt = started,
            });
        if (special.StartsWith("other ", StringComparison.Ordinal))
            db.AgentTasks.Add(Task(special == "other open task" ? AgentTaskStatus.Blocked : AgentTaskStatus.Succeeded));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        if (special == "another session")
            task.AgentSessionId = Guid.NewGuid();

        var answer = await TaskSessionOwnership.AskAsync(new AgentTaskStore(db), task, session, default);

        answer.User.ShouldBe(expected, answer.Why);
        answer.Why.ShouldNotBeNullOrWhiteSpace();
        db.ChangeTracker.HasChanges().ShouldBeFalse();

        AgentTask Task(AgentTaskStatus state)
        {
            var id = Guid.NewGuid();
            return new AgentTask
            {
                Id = id, RootTaskId = id, Title = name, Goal = name, Role = AgentTaskRole.Code, Kind = AgentTaskKind.Worker,
                AgentKind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Shared,
                WorkingDirectory = "/", Status = state, Attempt = 1, MaxAttempts = 3, AgentSessionId = session.Id, CreatedAt = started,
            };
        }
    }
}
