using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9PublishedBranchDeletionStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 13, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Candidates_are_tracked_filtered_and_ordered_and_the_runner_read_is_distinct()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var cutoff = At.AddDays(-10);
        AgentTaskLanding Landing(DateTime? confirmed, LandBranchDeletionState state = LandBranchDeletionState.None,
            LandPublicationOutcome publication = LandPublicationOutcome.Landed, bool active = true)
        {
            var task = Phase9Rows.Task(At.AddDays(-20));
            var op = Phase9Rows.Landing(task.Id, LandPhase.Complete, At.AddDays(-20));
            op.RemoteConfirmedAt = confirmed;
            op.BranchDeletionState = state;
            op.Publication = publication;
            op.Active = active;
            db.AddRange(task, op);
            return op;
        }
        var later = Landing(At.AddDays(-1));
        var earlier = Landing(At.AddDays(-2), LandBranchDeletionState.Deferred);
        var deleting = Landing(At.AddDays(-1), LandBranchDeletionState.Deleting, LandPublicationOutcome.AlreadyPresent);
        Landing(At.AddDays(-1), LandBranchDeletionState.Kept);
        Landing(At.AddDays(-1), LandBranchDeletionState.Deleted);
        Landing(At.AddDays(-1), publication: LandPublicationOutcome.Unconfirmed);
        Landing(At.AddDays(-1), active: false);
        Landing(cutoff);
        Landing(null);

        var owner = Phase9Rows.Task(At);
        owner.RunnerId = "runner-a";
        var sibling = Phase9Rows.Task(At);
        sibling.WorktreeBranch = "origin/feat/x";
        sibling.RunnerId = "runner-b";
        var twin = Phase9Rows.Task(At);
        twin.WorktreeBranch = "feat/x";
        twin.RunnerId = "runner-a";
        var noRunner = Phase9Rows.Task(At);
        noRunner.WorktreeBranch = "feat/x";
        var stranger = Phase9Rows.Task(At);
        stranger.WorktreeBranch = "feat/y";
        stranger.RunnerId = "runner-c";
        db.AgentTasks.AddRange(owner, sibling, twin, noRunner, stranger);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new PublishedBranchDeletionStore(db);

        var candidates = await store.ListCandidatesAsync(cutoff, default);
        var expected = new[] { earlier, later, deleting }
            .OrderBy(o => o.RemoteConfirmedAt).ThenBy(o => o.Id).Select(o => o.Id).ToList();
        candidates.Select(o => o.Id).ShouldBe(expected);
        db.Entry(candidates[0]).State.ShouldBe(EntityState.Unchanged, "the sweep saves the rows it settles");
        db.ChangeTracker.Clear();

        (await store.ListRunnerIdsAsync(owner.Id, ["feat/x", "refs/heads/feat/x", "origin/feat/x"], default)).Order()
            .ShouldBe(["runner-a", "runner-b"]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = owner.Id, Type = AgentTaskEventType.LandingBranchDeletion, Detail = "d", At = At,
        });
        await db.SaveChangesAsync();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == owner.Id)).ShouldBe(1);
    }
}
