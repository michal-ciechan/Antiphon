using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ChainAndDiagnoseStoreTests
{
    [Test]
    public async Task Chain_store_sweeps_only_the_requested_cell_and_recognizes_a_competing_insert()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var work = new EfUnitOfWork(db);
        var store = new ComplexityChainStore(db, work);
        var now = DateTime.UtcNow;
        var expired = new ComplexityChain
        {
            Id = Guid.NewGuid(), Complexity = TaskComplexity.Hard, Role = AgentTaskRole.TestDesign,
            CreatedAt = now.AddDays(-2), UpdatedAt = now.AddDays(-2), NotAfter = now.AddDays(-1),
        };
        var active = new ComplexityChain
        {
            Id = Guid.NewGuid(), Complexity = TaskComplexity.Hard, CreatedAt = now, UpdatedAt = now,
        };
        var oldToken = expired.ConcurrencyToken;
        store.Add(expired);
        store.Add(active);
        (await store.TrySaveChainAsync(default)).ShouldBeNull();

        (await store.FindActiveAsync(null, TaskComplexity.Hard, TimeProvider.System, default))!.Id.ShouldBe(active.Id);
        expired.ClearedAt.ShouldBeNull();
        (await store.ListActiveRoleCellsAsync(TimeProvider.System, default)).ShouldBeEmpty();
        expired.ClearedAt.ShouldNotBeNull();
        expired.ConcurrencyToken.ShouldNotBe(oldToken);

        store.Add(new ComplexityChain
        {
            Id = Guid.NewGuid(), Complexity = TaskComplexity.Hard, CreatedAt = now, UpdatedAt = now,
        });
        (await store.TrySaveChainAsync(default)).ShouldNotBeNull();
        work.Discard();
        (await db.ComplexityChains.AsNoTracking().CountAsync(c => c.ClearedAt == null)).ShouldBe(1);
    }

    [Test]
    public async Task Diagnosis_store_reads_filtered_ledger_rows_with_the_card_identifier_and_respects_rollback()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9127");
        var work = new EfUnitOfWork(db);
        var store = new DiagnoseStore(db, work);
        var now = DateTime.UtcNow;
        store.AddDiagnosis(Row(DiagnosisOutcome.Unclear));
        await work.SaveAsync(default);

        await using (var transaction = await work.BeginAsync(default))
        {
            store.AddDiagnosis(Row(DiagnosisOutcome.Applied));
            await work.SaveAsync(default);
            var current = await store.ListAsync(cardId, null, now.AddHours(-1), DiagnosisOutcome.Applied,
                DiagnosisKind.Labels, 10, default);
            current.Rows.ShouldHaveSingleItem().Outcome.ShouldBe(DiagnosisOutcome.Applied);
            current.Cards[cardId].ShouldBe("CARD-9127");
            await transaction.RollbackAsync(default);
        }

        var surviving = await store.ListForStatsAsync(now.AddHours(-1), default);
        surviving.ShouldHaveSingleItem().Outcome.ShouldBe(DiagnosisOutcome.Unclear);

        DiagnosisRecord Row(DiagnosisOutcome outcome) => new()
        {
            Id = Guid.NewGuid(), CardId = cardId, CreatedAt = now, Kind = DiagnosisKind.Labels, Outcome = outcome,
            BundleStamp = "diagnose test",
        };
    }
}
