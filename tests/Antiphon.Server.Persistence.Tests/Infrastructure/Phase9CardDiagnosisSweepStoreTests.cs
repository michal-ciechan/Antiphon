using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardDiagnosisSweepStoreTests
{
    private static readonly CardStatus[] Open = [CardStatus.Backlog, CardStatus.InProgress];

    [Test]
    public async Task Candidates_apply_the_status_archive_retry_and_attempt_filters_and_spend_sums_the_day()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, eligible) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9231");
        var done = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9232");
        var archived = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9233");
        var recent = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9234");
        var exhausted = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9235");
        var appliedOnly = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9236");
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var retryAfter = now.AddHours(-24);
        foreach (var card in db.Cards.Local)
        {
            card.UpdatedAt = now.AddDays(-5);
        }
        db.Cards.Local.Single(c => c.Id == done).Status = CardStatus.Done;
        db.Cards.Local.Single(c => c.Id == archived).ArchivedAt = now;
        DiagnosisRecord Diagnosis(Guid cardId, DateTime at, DiagnosisOutcome outcome = DiagnosisOutcome.Unclear) => new()
        {
            Id = Guid.NewGuid(), Kind = DiagnosisKind.Labels, CardId = cardId, Outcome = outcome, CreatedAt = at,
        };
        db.Diagnoses.AddRange(
            Diagnosis(recent, now.AddHours(-1)),
            Diagnosis(exhausted, now.AddDays(-2)), Diagnosis(exhausted, now.AddDays(-3)),
            Diagnosis(appliedOnly, now.AddDays(-2), DiagnosisOutcome.Applied),
            Diagnosis(appliedOnly, now.AddDays(-3), DiagnosisOutcome.Applied),
            Diagnosis(eligible, now.AddDays(-2)));
        AgentTask Diagnose(DateTime created, decimal cost)
        {
            var task = Phase9Rows.Task(created, role: AgentTaskRole.Diagnose);
            task.CostUsd = cost;
            return task;
        }
        var other = Phase9Rows.Task(now.Date.AddHours(1));
        other.CostUsd = 100m;
        db.AgentTasks.AddRange(Diagnose(now.Date, 0.25m), Diagnose(now.Date.AddHours(23), 0.5m),
            Diagnose(now.Date.AddDays(1), 9m), Diagnose(now.Date.AddTicks(-1), 9m), other);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CardDiagnosisSweepStore(db);

        var candidates = await store.ListCandidatesAsync(Open, retryAfter, maxAttempts: 2, default);

        candidates.Select(c => c.Id).Order().ShouldBe(new[] { eligible, appliedOnly }.Order());
        db.ChangeTracker.Entries().ShouldBeEmpty();
        (await store.SumDiagnoseCostAsync(now.Date, now.Date.AddDays(1), default)).ShouldBe(0.75m);
        (await store.SumDiagnoseCostAsync(now.AddYears(-1), now.AddYears(-1).AddDays(1), default)).ShouldBe(0m);
    }
}
