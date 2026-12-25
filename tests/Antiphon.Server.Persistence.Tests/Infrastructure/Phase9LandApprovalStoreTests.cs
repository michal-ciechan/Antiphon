using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9LandApprovalStoreTests
{
    [Test]
    public async Task Task_outcome_and_supersession_reads_are_untracked_and_the_correction_store_shares_the_context()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3801");
        var subject = Phase9Rows.Task(now, cardId: cardId, role: AgentTaskRole.Code);
        var review = Phase9Rows.Task(now, cardId: cardId, role: AgentTaskRole.Review);
        db.AddRange(subject, review);
        var before = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Source = StageOutcomeSource.Delegate,
            StageTaskId = review.Id, SubjectTaskId = subject.Id, CardId = cardId, RecordedAt = now,
        };
        var after = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Source = StageOutcomeSource.Orchestrator,
            StageTaskId = review.Id, SubjectTaskId = subject.Id, CardId = cardId, RecordedAt = now.AddMinutes(1),
            Outcome = StageOutcomeKind.Clean, SupersedesId = before.Id,
        };
        db.StageOutcomes.Add(before);
        await db.SaveChangesAsync();
        db.StageOutcomes.Add(after);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new LandApprovalStore(db);

        (await store.FindTaskAsync(subject.Id, default)).ShouldNotBeNull().Role.ShouldBe(AgentTaskRole.Code);
        (await store.FindTaskAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindOutcomeAsync(after.Id, default)).ShouldNotBeNull().SupersedesId.ShouldBe(before.Id);
        (await store.FindOutcomeAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.IsSupersededAsync(before.Id, default)).ShouldBeTrue();
        (await store.IsSupersededAsync(after.Id, default)).ShouldBeFalse();
        (await store.Corrections.FindLinksAsync(after.Id, default)).ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
