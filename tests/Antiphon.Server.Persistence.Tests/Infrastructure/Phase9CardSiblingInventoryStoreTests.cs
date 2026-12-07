using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardSiblingInventoryStoreTests
{
    [Test]
    public async Task Sibling_pending_request_landing_event_and_debt_reads_filter_as_the_inventory_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9101");
        var otherCard = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9102");
        var now = DateTime.UtcNow;
        AgentTask Worktree(Guid? card, AgentTaskStatus status, string? branch = "feat/x")
        {
            var task = Phase9Rows.Task(now, cardId: card, status: status);
            task.Workspace = WorkspaceMode.Worktree;
            task.WorktreeBranch = branch;
            return task;
        }
        var self = Worktree(cardId, AgentTaskStatus.Working);
        var succeeded = Worktree(cardId, AgentTaskStatus.Succeeded);
        var working = Worktree(cardId, AgentTaskStatus.Working);
        var noBranch = Worktree(cardId, AgentTaskStatus.Succeeded, branch: null);
        var elsewhere = Worktree(otherCard, AgentTaskStatus.Succeeded);
        var shared = Worktree(cardId, AgentTaskStatus.Blocked);
        shared.Workspace = WorkspaceMode.Shared;
        db.AgentTasks.AddRange(self, succeeded, working, noBranch, elsewhere, shared);
        var landing = Phase9Rows.Landing(succeeded.Id, LandPhase.Verified, now);
        db.AgentTaskLandings.Add(landing);
        AgentTaskLandRequest Request(AgentTask task, LandRequestState state, bool pending)
        {
            var request = new AgentTaskLandRequest
            {
                Id = Guid.NewGuid(), TaskId = task.Id, State = state, IsPending = pending,
                RequestedAt = now, LastEvaluatedAt = now, LastProgressAt = now,
            };
            task.CurrentLandRequestId = request.Id;
            return request;
        }
        var succeededRequest = Request(succeeded, LandRequestState.Running, pending: true);
        succeededRequest.LandingOperationId = landing.Id;
        var workingRequest = Request(working, LandRequestState.NeedsResolution, pending: true);
        db.AgentTaskLandRequests.AddRange(succeededRequest, workingRequest);
        await db.SaveChangesAsync();
        db.AgentTaskEvents.AddRange(
            new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = succeeded.Id, Type = AgentTaskEventType.Landed, Detail = "l", At = now },
            new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = succeeded.Id, Type = AgentTaskEventType.LandedWithResidue, Detail = "r", At = now },
            new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = working.Id, Type = AgentTaskEventType.Warning, Detail = "w", At = now });
        db.AgentTaskSyncDebts.AddRange(Phase9Rows.Debt(succeeded.Id, AgentTaskSyncDebtState.Pending),
            Phase9Rows.Debt(working.Id, AgentTaskSyncDebtState.Ready));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CardSiblingInventoryStore(db);

        (await store.ListSiblingsAsync(self.Id, cardId, false, 10, default)).Select(t => t.Id)
            .ShouldBe(new[] { succeeded.Id, working.Id }.Order());
        (await store.ListSiblingsAsync(self.Id, cardId, true, 10, default)).Select(t => t.Id).ShouldBe([succeeded.Id]);
        (await store.ListSiblingsAsync(self.Id, cardId, false, 1, default)).Count.ShouldBe(1);
        var pending = await store.ListPendingAsync(self.Id, cardId, false, 10, default);
        pending.Select(p => (p.Task.Id, p.Request.Id)).ShouldBe([(succeeded.Id, succeededRequest.Id)]);
        (await store.ListPendingAsync(self.Id, cardId, true, 10, default)).Count.ShouldBe(1);
        (await store.MapOriginalSourceShasAsync([landing.Id, Guid.NewGuid()], default))
            .ShouldBe(new Dictionary<Guid, string> { [landing.Id] = landing.OriginalSourceSha });
        (await store.MapRequestsAsync([workingRequest.Id], default)).Keys.ShouldBe([workingRequest.Id]);
        (await store.ListLandedAsync([succeeded.Id, working.Id], default)).ShouldBe([succeeded.Id]);
        (await store.ListUnpaidSyncDebtsAsync([succeeded.Id, working.Id], default)).Select(d => d.TaskId)
            .ShouldBe([succeeded.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
