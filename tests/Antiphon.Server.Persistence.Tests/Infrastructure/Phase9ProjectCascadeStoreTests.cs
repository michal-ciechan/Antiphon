using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ProjectCascadeStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task The_measure_and_the_cascade_statements_count_detach_and_delete_the_board_subtree()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0002");
        var doneCard = await Phase9Rows.AddCardAsync(db, boardId, "CARD-0003");
        await db.Cards.Where(c => c.Id == doneCard).ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, CardStatus.Done));
        var projectId = await db.Boards.Where(b => b.Id == boardId).Select(b => b.ProjectId).SingleAsync();
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        running.CardId = cardId;
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, At.AddHours(-1));
        stopped.CardId = doneCard;
        var elsewhere = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At.AddHours(-2));
        var pinned = new Agent
        {
            Id = Guid.NewGuid(), Name = "cascade-phase9", Slug = "cascade-phase9", WorkingDirectory = Path.GetTempPath(),
            Details = "phase9", Status = AgentStatus.Running, ModelLevel = AgentModelLevel.High, BoardId = boardId,
            CurrentCardId = cardId, CreatedAt = At, UpdatedAt = At,
        };
        db.AddRange(running, stopped, elsewhere, pinned);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ProjectCascadeStore(db);

        (await store.MeasureAsync(projectId, default)).ShouldBe(new(1, 2, 1, 1, 1, 0));
        var cardIds = await store.ReadCardIdsAsync([boardId], default);
        cardIds.Order().ShouldBe(new[] { cardId, doneCard }.Order());
        (await store.ReadSessionGenerationsAsync([running.Id, elsewhere.Id], default))
            .ShouldBe(new Dictionary<Guid, DateTime> { [running.Id] = At, [elsewhere.Id] = At.AddHours(-2) }, ignoreOrder: true);
        (await store.ReadRunIdsAsync(cardIds, default)).ShouldBeEmpty();
        (await store.ReadAttemptIdsAsync(cardIds, default)).ShouldBeEmpty();

        await using var transaction = await db.Database.BeginTransactionAsync();
        (await store.LockAuditNudgesAsync(cardIds, default)).ShouldBeEmpty();
        await store.DetachCardsAsync(cardIds, default);
        await store.ClearRunStagesAsync([], default);
        await store.UnpinAgentsAsync([boardId], cardIds, default);
        var agent = await db.Agents.AsNoTracking().SingleAsync(a => a.Id == pinned.Id);
        agent.BoardId.ShouldBeNull();
        agent.CurrentCardId.ShouldBeNull();
        await store.DeleteBoardPipelineEvidenceAsync([boardId], cardIds, default);
        await store.DeleteCardLeavesAsync(cardIds, [], [], default);
        (await store.DeleteAuditNudgesAsync(cardIds, default)).ShouldBeEmpty();
        await store.DeleteCardSessionsAndCardsAsync(cardIds, default);
        await store.DeleteBoardRowsAsync([boardId], default);
        await store.DeleteProjectPipelineEvidenceAsync(projectId, default);
        await db.Projects.Where(p => p.Id == projectId).ExecuteDeleteAsync();
        await transaction.CommitAsync();

        (await db.Cards.AnyAsync(c => c.BoardId == boardId)).ShouldBeFalse();
        (await db.Boards.AnyAsync(b => b.Id == boardId)).ShouldBeFalse();
        var seeded = new[] { running.Id, stopped.Id, elsewhere.Id };
        (await db.AgentSessions.Where(s => seeded.Contains(s.Id)).Select(s => s.Id).ToListAsync()).ShouldBe([elsewhere.Id]);
        (await db.Agents.AnyAsync(a => a.Id == pinned.Id)).ShouldBeTrue("agents outlive their board");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
