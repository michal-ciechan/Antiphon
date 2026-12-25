using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ReviewEvidenceCorrectionStoreTests
{
    [Test]
    public async Task Committed_correction_resolves_both_link_directions_and_supersedes_the_predecessor()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3800");
        var subject = Phase9Rows.Task(now, cardId: cardId, role: AgentTaskRole.Code);
        var review = Phase9Rows.Task(now, cardId: cardId, role: AgentTaskRole.Review);
        db.AddRange(subject, review);
        await db.SaveChangesAsync();
        var before = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Source = StageOutcomeSource.Delegate,
            StageTaskId = review.Id, SubjectTaskId = subject.Id, CardId = cardId, RecordedAt = now,
        };
        db.StageOutcomes.Add(before);
        await db.SaveChangesAsync();

        var store = new ReviewEvidenceCorrectionStore(db);
        (await store.GetBoardIdAsync(cardId, default)).ShouldBe(boardId);
        (await store.FindActiveReviewOutcomeAsync(review.Id, default)).ShouldNotBeNull().Id.ShouldBe(before.Id);

        var after = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Source = StageOutcomeSource.Orchestrator,
            StageTaskId = review.Id, SubjectTaskId = subject.Id, CardId = cardId, RecordedAt = now.AddMinutes(1),
            Outcome = StageOutcomeKind.Clean, SupersedesId = before.Id,
        };
        var correction = new ReviewEvidenceCorrection
        {
            Id = Guid.NewGuid(), ReviewTaskId = review.Id, SubjectTaskId = subject.Id, BoardId = boardId,
            CardId = cardId, PredecessorOutcomeId = before.Id, SuccessorOutcomeId = after.Id,
            CanonicalBundleDigest = new string('a', 64), RecordedAt = after.RecordedAt,
        };
        var audit = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = review.Id, Type = AgentTaskEventType.FindingRecorded,
            At = after.RecordedAt, Detail = "Correction audit",
        };
        var work = new EfUnitOfWork(db);
        await using var tx = await work.BeginAsync(default, joinExisting: false);
        store.AddCorrection(correction);
        store.AddOutcome(after);
        store.AddAudit(audit);
        await work.SaveAsync(default);

        await using var reader = new AppDbContext(options);
        var observed = new ReviewEvidenceCorrectionStore(reader);
        (await observed.FindLinksAsync(after.Id, default)).ShouldBeEmpty();
        await tx.CommitAsync(default);

        (await observed.FindCorrectionAsync(before.Id, correction.CanonicalBundleDigest, default))
            .ShouldNotBeNull().Id.ShouldBe(correction.Id);
        (await observed.FindLinksAsync(after.Id, default)).ShouldHaveSingleItem().Id.ShouldBe(correction.Id);
        (await observed.FindActiveReviewOutcomeAsync(review.Id, default)).ShouldNotBeNull().Id.ShouldBe(after.Id);
        (await reader.AgentTaskEvents.AnyAsync(e => e.Id == audit.Id)).ShouldBeTrue();
    }
}
