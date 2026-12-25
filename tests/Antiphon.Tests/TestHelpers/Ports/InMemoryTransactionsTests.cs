using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): the in-memory transaction and locking fakes do what their documentation promises
/// (TransactionPortsTests pins the same behaviour on Postgres for the EF ports).
/// </summary>
[Category("Unit")]
public sealed class InMemoryTransactionsTests
{
    [Test]
    public async Task Rollback_restores_the_registered_tables_and_a_joined_scope_defers()
    {
        var unit = new InMemoryDatabase().OpenUnitOfWork();
        var store = new InMemoryHostBudgetStore(unit);
        await using (var owned = await unit.BeginAsync(CancellationToken.None))
        {
            store.Add(Budget("rolled-back"));
            await unit.SaveAsync(CancellationToken.None);
            store.Budgets.Snapshot().Count.ShouldBe(1, "visible inside the transaction");
        }
        store.Budgets.Snapshot().ShouldBeEmpty("disposed uncommitted: rolled back");

        await using (var owner = await unit.BeginAsync(CancellationToken.None))
        {
            await using (var joined = await unit.BeginAsync(CancellationToken.None))
            {
                joined.Owned.ShouldBeFalse();
                store.Add(Budget("kept"));
                await unit.SaveAsync(CancellationToken.None);
                await joined.RollbackAsync(CancellationToken.None);
            }
            await owner.CommitAsync(CancellationToken.None);
        }
        store.Budgets.Snapshot().Select(b => b.HostId).ShouldBe(["kept"]);

        store.Add(Budget("kept"));
        (await unit.TrySaveAsync(CancellationToken.None)).ShouldBe(new SaveOutcome.DuplicateKey("PK_HostBudgets"));
    }

    [Test]
    public async Task An_advisory_lock_makes_a_second_unit_of_work_wait_until_the_first_commits()
    {
        var database = new InMemoryDatabase();
        var first = database.OpenUnitOfWork();
        var second = database.OpenUnitOfWork();
        await Should.ThrowAsync<InvalidOperationException>(() => new InMemoryAdvisoryLocks(first).AcquireAsync("x", CancellationToken.None));

        var held = await first.BeginAsync(CancellationToken.None);
        await new InMemoryAdvisoryLocks(first).AcquireAsync("x", CancellationToken.None);
        (await new InMemoryAdvisoryLocks(first).TryAcquireAsync("x", CancellationToken.None)).ShouldBeTrue("re-entrant");
        await using var waiting = await second.BeginAsync(CancellationToken.None);
        (await new InMemoryAdvisoryLocks(second).TryAcquireAsync("x", CancellationToken.None)).ShouldBeFalse();
        var wait = new InMemoryAdvisoryLocks(second).AcquireAsync("x", CancellationToken.None);
        await Task.Delay(50);
        wait.IsCompleted.ShouldBeFalse();
        await held.CommitAsync(CancellationToken.None);
        await wait;
    }

    [Test]
    public async Task A_set_based_compare_and_swap_has_one_winner()
    {
        var unit = new InMemoryDatabase().OpenUnitOfWork();
        var store = new InMemoryHostBudgetStore(unit);
        store.Budgets.Insert(Budget("a"));
        var writer = new InMemorySetBasedWriter(unit.Database);

        (await writer.UpdateAsync<HostBudget>(h => h.HostId == "a" && h.Revision == 1,
            [ColumnValue<HostBudget>.Of(h => h.Revision, 2)], CancellationToken.None)).ShouldBe(1);
        (await writer.UpdateAsync<HostBudget>(h => h.HostId == "a" && h.Revision == 1,
            [ColumnValue<HostBudget>.Of(h => h.Revision, 2)], CancellationToken.None)).ShouldBe(0);
        (await writer.DeleteAsync<HostBudget>(h => h.Revision == 2, CancellationToken.None)).ShouldBe(1);
    }

    private static HostBudget Budget(string host) => new()
    {
        HostId = host, MaxInFlight = 4, Reason = "phase9", UpdatedAt = DateTime.UtcNow, Revision = 1,
    };
}
