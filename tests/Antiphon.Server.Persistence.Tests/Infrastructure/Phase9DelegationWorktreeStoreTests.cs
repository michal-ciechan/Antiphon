using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DelegationWorktreeStoreTests
{
    [Test]
    public async Task Project_branch_card_identifier_and_park_reads_answer_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3921");
        var project = db.Projects.Single(p => p.Id == db.Boards.Single(b => b.Id == boardId).ProjectId);
        project.BaseBranch = "trunk";
        var parked = Phase9Rows.Task(now, status: AgentTaskStatus.Blocked);
        var free = Phase9Rows.Task(now, status: AgentTaskStatus.Queued);
        parked.WorktreeBranch = "feat/card-task-deadbeef";
        db.AgentTasks.AddRange(parked, free);
        db.AgentTaskParks.Add(new AgentTaskPark
        {
            Id = Guid.NewGuid(), TaskId = parked.Id, Attempt = parked.Attempt, BlockEventId = Guid.NewGuid(),
            State = AgentTaskParkState.Requested, CreatedAt = now, UpdatedAt = now, BlockedAt = now,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new DelegationWorktreeStore(db);

        (await store.FindProjectBaseBranchAsync(project.Id, default)).ShouldBe("trunk");
        (await store.FindProjectBaseBranchAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindCardIdentifierAsync(cardId, default)).ShouldBe("CARD-3921");
        (await store.FindCardIdentifierAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.IsParkedAsync(parked.Id, default)).ShouldBeTrue();
        (await store.IsParkedAsync(free.Id, default)).ShouldBeFalse();
        (await store.FindOtherBranchOwnerAsync(free.Id, "feat/card-task-deadbeef", default)).ShouldBe(parked.Id);
        (await store.FindOtherBranchOwnerAsync(parked.Id, "feat/card-task-deadbeef", default)).ShouldBeNull("its own row is no other owner");
        (await store.FindOtherBranchOwnerAsync(free.Id, "feat/card-task-cafebabe", default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
