using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9PublishedBranchDeletionDependentsStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 13, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Names = ["feat/x", "refs/heads/feat/x", "origin/feat/x", "refs/remotes/origin/feat/x"];

    [Test]
    public async Task Each_term_finds_only_open_tasks_other_than_the_owner_where_it_should()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var owner = Phase9Rows.Task(At, status: AgentTaskStatus.Succeeded);
        owner.WorktreeBranch = "feat/x";
        db.AgentTasks.Add(owner);
        await db.SaveChangesAsync();
        var store = new PublishedBranchDeletionDependentsStore(db);

        (await store.FindOpenOwnerAsync(owner.Id, default)).ShouldBeNull("the owner is terminal");
        (await store.FindOpenOnSameBranchAsync(owner.Id, Names, default)).ShouldBeNull("the owner itself never counts");
        (await store.FindCardNotDoneAsync(owner.Id, Names, default)).ShouldBeNull("no card");

        var baseBranch = await AddAsync(db, t => t.WorktreeBaseBranch = "refs/remotes/origin/feat/x");
        var baseTask = await AddAsync(db, t => t.WorktreeBaseTaskId = owner.Id);
        var requested = await AddAsync(db, t => t.RequestedWorktreeBaseTaskId = owner.Id);
        var repair = await AddAsync(db, t => t.RepairSourceTaskId = owner.Id, AgentTaskStatus.Blocked);
        var same = await AddAsync(db, t => t.WorktreeBranch = "origin/feat/x", AgentTaskStatus.Queued);
        await AddAsync(db, t => t.WorktreeBranch = "feat/x", AgentTaskStatus.Failed);

        (await store.FindOpenOnBaseBranchAsync(owner.Id, Names, default)).ShouldBe(baseBranch);
        (await store.FindOpenOnBaseTaskAsync(owner.Id, default)).ShouldBe(baseTask);
        (await store.FindOpenRequestingBaseTaskAsync(owner.Id, default)).ShouldBe(requested);
        (await store.FindOpenRepairAsync(owner.Id, default)).ShouldBe(repair);
        (await store.FindOpenOnSameBranchAsync(owner.Id, Names, default)).ShouldBe(same);

        var subject = Guid.NewGuid();
        var links = await AddAsync(db, t => (t.ParentTaskId, t.FollowUpOfTaskId, t.ReviewSubjectTaskId, t.VerificationSubjectTaskId,
            t.MergeTargetRef, t.WorktreeBaseRequestedRef, t.WorktreeBaseRef, t.WorktreeBaseBranch)
            = (owner.Id, baseTask, repair, subject, "merge", "asked", "used", "base"));
        var open = await store.ListOpenLinksAsync(owner.Id, default);
        open.Select(t => t.Id).ShouldBe([baseBranch, baseTask, requested, repair, same, links], ignoreOrder: true, "not the ended one");
        open.Single(t => t.Id == links).ShouldBe(new(links, owner.Id, baseTask, repair, subject, "merge", "asked", "used", "base"));
        (await store.ListOpenLinksAsync(links, default)).ShouldNotContain(t => t.Id == links, "never the owner itself");

        (await store.FindPendingLandRequestAsync(owner.Id, Names, default)).ShouldBeNull();
        var request = new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = owner.Id, State = LandRequestState.Queued, IsPending = true,
            RequestedAt = At, LastEvaluatedAt = At, LastProgressAt = At,
        };
        db.AgentTaskLandRequests.Add(request);
        await db.SaveChangesAsync();
        (await store.FindPendingLandRequestAsync(owner.Id, Names, default)).ShouldBe(owner.Id);
        request.IsPending = false;
        await db.SaveChangesAsync();
        (await store.FindPendingLandRequestAsync(owner.Id, Names, default)).ShouldBeNull();

        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0824");
        owner.CardId = cardId;
        await db.SaveChangesAsync();
        (await store.FindCardNotDoneAsync(owner.Id, Names, default)).ShouldBe(owner.Id);
        db.Cards.Single(c => c.Id == cardId).Status = CardStatus.Done;
        await db.SaveChangesAsync();
        (await store.FindCardNotDoneAsync(owner.Id, Names, default)).ShouldBeNull();

        owner.Status = AgentTaskStatus.Working;
        await db.SaveChangesAsync();
        (await store.FindOpenOwnerAsync(owner.Id, default)).ShouldBe(owner.Id);
    }

    private static async Task<Guid> AddAsync(AppDbContext db, Action<AgentTask> shape,
        AgentTaskStatus status = AgentTaskStatus.Working)
    {
        var task = Phase9Rows.Task(At, status: status);
        shape(task);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task.Id;
    }
}
