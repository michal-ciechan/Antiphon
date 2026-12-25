using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewTaskGatewayStore"/>, the review task gateway's reads, against PostgreSQL. The
/// superseded-reviewer read is seeded with live and finished tasks whose node was and was not superseded.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewTaskGatewayStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_task_is_read_back_with_its_token_sum()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = Phase9Rows.Task(Now);
        task.TokensIn = 10;
        task.CacheReadTokens = 5;
        task.CacheCreationTokens = 2;
        task.TokensOut = 7;
        task.CostUsd = 1.5m;
        task.Result = "done";
        task.Goal = "Review the pack";
        task.DispatchedAt = Now.AddMinutes(1);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewTaskGatewayStore(db);

        var row = await store.ReadAsync(task.Id, default);

        row.ShouldBe(new ReviewTaskRow(task.Id, AgentTaskStatus.Succeeded, "done", null, null, task.AgentKind, AgentModelLevel.Medium,
            task.RequestedModelAlias, 17, 7, 1.5m, Now, Now.AddMinutes(5), Now.AddMinutes(1), 15));
        (await store.ReadAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task Superseded_reviewers_are_the_live_tasks_of_a_superseded_node_oldest_first_after_the_sweep_position()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/gateway", 1);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running, Stage = ReviewStage.Review,
            StartedAt = Now, UpdatedAt = Now,
        };
        var superseded = Node(run, ReviewNodeStatus.Superseded, null);
        var skipped = Node(run, ReviewNodeStatus.Skipped, ReviewNodeExecution.SupersededOutcome);
        var skippedOther = Node(run, ReviewNodeStatus.Skipped, "other");
        var running = Node(run, ReviewNodeStatus.Running, null);
        run.Nodes.AddRange([superseded, skipped, skippedOther, running]);
        db.ReviewRuns.Add(run);
        var first = Reviewer(run, superseded, AgentTaskStatus.Queued, Now.AddMinutes(1));
        var second = Reviewer(run, skipped, AgentTaskStatus.Blocked, Now.AddMinutes(2));
        var third = Reviewer(run, superseded, AgentTaskStatus.Queued, Now.AddMinutes(3));
        db.AgentTasks.AddRange(first, second, third,
            Reviewer(run, skippedOther, AgentTaskStatus.Queued, Now),
            Reviewer(run, running, AgentTaskStatus.Queued, Now),
            Reviewer(run, superseded, AgentTaskStatus.Succeeded, Now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewTaskGatewayStore(db);

        (await store.SupersededReviewersAsync(run.Id, null, null, default)).Select(p => p.Id).ShouldBe([first.Id, second.Id, third.Id]);
        (await store.SupersededReviewersAsync(Guid.NewGuid(), null, null, default)).ShouldBeEmpty();
        (await store.SupersededReviewersAsync(null, Now.AddMinutes(2), null, default)).Select(p => p.Id).ShouldBe([first.Id, second.Id]);
        (await store.SupersededReviewersAsync(null, Now.AddMinutes(3), new ReviewRetirementPosition(Now.AddMinutes(1), first.Id), default))
            .ShouldBe([new ReviewRetirementPosition(Now.AddMinutes(2), second.Id), new ReviewRetirementPosition(Now.AddMinutes(3), third.Id)]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static ReviewNodeExecution Node(ReviewRun run, ReviewNodeStatus status, string? outcome) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, NodeId = "review", Iteration = 1, Kind = ReviewNodeKind.Agent, ItemKey = "g" + Guid.NewGuid().ToString("N"),
        Status = status, Outcome = outcome,
    };

    private static AgentTask Reviewer(ReviewRun run, ReviewNodeExecution node, AgentTaskStatus status, DateTime created)
    {
        var task = Phase9Rows.Task(created, status: status, role: AgentTaskRole.Review);
        task.ReviewerRunId = run.Id;
        task.ReviewerNodeId = node.Id;
        task.DispatchedAt = null;
        task.CompletedAt = status == AgentTaskStatus.Succeeded ? created : null;
        return task;
    }
}
