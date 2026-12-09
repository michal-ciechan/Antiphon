using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardReviewStoreTests
{
    [Test]
    public async Task Review_card_reads_untracked_with_project_worktree_sessions_and_attempts()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9221");
        var now = DateTime.UtcNow;
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        session.CardId = cardId;
        var attempt = new RunAttempt
        {
            Id = Guid.NewGuid(), CardId = cardId, AttemptNumber = 1, Phase = RunPhase.Succeeded, StartedAt = now,
            LastEventAt = now, PhaseStartedAt = now,
            CreatedAt = now,
        };
        db.AddRange(session, attempt);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new CardReviewStore(db);
        var card = (await store.FindCardForReviewAsync(cardId, default)).ShouldNotBeNull();

        card.Board.ShouldNotBeNull().Project.ShouldNotBeNull().Name.ShouldStartWith("phase9 ");
        card.CurrentWorktree.ShouldBeNull();
        card.AgentSessions.Select(s => s.Id).ShouldBe([session.Id]);
        card.RunAttempts.Select(a => a.Id).ShouldBe([attempt.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
        (await store.FindCardForReviewAsync(Guid.NewGuid(), default)).ShouldBeNull();
    }
}
