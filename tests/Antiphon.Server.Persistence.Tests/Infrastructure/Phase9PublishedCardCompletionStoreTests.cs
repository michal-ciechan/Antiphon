using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9PublishedCardCompletionStoreTests
{
    [Test]
    public async Task Evidence_reads_are_untracked_and_the_shadow_event_is_saved_once()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var companion = await Phase9Rows.AddCardAsync(db, boardId, "CARD-0002");
        var done = await Phase9Rows.AddCardAsync(db, boardId, "CARD-0003");
        await db.Cards.Where(c => c.Id == done).ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, CardStatus.Done));
        var projectId = await db.Boards.Where(b => b.Id == boardId).Select(b => b.ProjectId).SingleAsync();
        var at = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
        var owner = Phase9Rows.Task(at, cardId: cardId, role: AgentTaskRole.Code, status: AgentTaskStatus.Succeeded);
        var sibling = Phase9Rows.Task(at, cardId: cardId, role: AgentTaskRole.Code, status: AgentTaskStatus.Succeeded);
        var review = Phase9Rows.Task(at, cardId: cardId, role: AgentTaskRole.Review, status: AgentTaskStatus.Succeeded);
        var failedCode = Phase9Rows.Task(at, cardId: cardId, role: AgentTaskRole.Code, status: AgentTaskStatus.Failed);
        db.AgentTasks.AddRange(owner, sibling, review, failedCode);
        var landing = Phase9Rows.Landing(owner.Id, LandPhase.Complete, at);
        var siblingLanding = Phase9Rows.Landing(sibling.Id, LandPhase.Complete, at);
        db.AgentTaskLandings.AddRange(landing, siblingLanding);
        var acceptance = new CardCompletionAcceptance
        {
            Id = Guid.NewGuid(), CardId = cardId, BoardId = boardId, ProjectId = projectId, Revision = 1,
            Actor = "operator", RecordedAt = at, OperationId = landing.Id, ImplementationTaskId = owner.Id,
        };
        db.CardCompletionAcceptances.Add(acceptance);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new PublishedCardCompletionStore(db);
        store.ContextIdentity.ShouldBeSameAs(db);
        (await store.ReadAcceptanceAsync(acceptance.Id, default))!.OperationId.ShouldBe(landing.Id);
        (await store.ReadLandingAsync(landing.Id, default))!.TaskId.ShouldBe(owner.Id);
        (await store.ReadLandingAsync(null, default)).ShouldBeNull();
        (await store.ReadTaskAsync(review.Id, default))!.Role.ShouldBe(AgentTaskRole.Review);
        (await store.ReadStageOutcomeAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.HasOpenTaskAsync(cardId, default)).ShouldBeFalse();
        (await store.ListSucceededSiblingCodeTaskIdsAsync(cardId, owner.Id, default)).ShouldBe([sibling.Id]);
        (await store.ListLandingsAsync([sibling.Id], default)).Select(l => l.Id).ShouldBe([siblingLanding.Id]);
        (await store.IsOpenCompanionAsync(companion, boardId, default)).ShouldBeTrue();
        (await store.IsOpenCompanionAsync(done, boardId, default)).ShouldBeFalse();
        (await store.IsOpenCompanionAsync(companion, Guid.NewGuid(), default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        await db.AgentTasks.Where(t => t.Id == failedCode.Id).ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, AgentTaskStatus.Blocked));
        (await store.HasOpenTaskAsync(cardId, default)).ShouldBeTrue();

        (await store.HasShadowEventAsync(acceptance.Id, default)).ShouldBeFalse();
        store.AddShadowEvent(new CardCompletionShadowEvent
        {
            Id = Guid.NewGuid(), CardId = cardId, AcceptanceId = acceptance.Id, OperationId = landing.Id, ProposedClose = true,
            Actor = "operator", RecordedAt = at,
        });
        await db.SaveChangesAsync();
        (await store.HasShadowEventAsync(acceptance.Id, default)).ShouldBeTrue();
        (await store.ListAdjudicatedShadowEventsAsync(default)).ShouldBeEmpty("an unadjudicated proposal does not count");
        await db.CardCompletionShadowEvents.ExecuteUpdateAsync(u => u
            .SetProperty(e => e.ExpectedClose, true).SetProperty(e => e.Adjudicator, "reviewer").SetProperty(e => e.AdjudicatedAt, at));
        db.ChangeTracker.Clear();
        (await store.ListAdjudicatedShadowEventsAsync(default)).ShouldHaveSingleItem().Adjudicator.ShouldBe("reviewer");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
