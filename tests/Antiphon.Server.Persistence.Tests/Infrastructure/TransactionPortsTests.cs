using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d): the EF transaction and locking ports against Postgres. These pin the semantics the
/// in-memory fakes only approximate: a rolled-back transaction leaves nothing, a joined scope leaves its owner in
/// charge, the conflict outcomes map from the real errors, a row or advisory lock blocks a second transaction until the
/// first ends, and a set-based compare-and-swap lets exactly one writer win.
/// </summary>
[Category("Integration")]
public sealed class TransactionPortsTests
{
    [Test]
    public async Task Owned_transactions_commit_or_roll_back_and_joined_scopes_defer_to_the_owner()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var unit = new EfUnitOfWork(db);

        await using (var rolledBack = await unit.BeginAsync(CancellationToken.None))
        {
            rolledBack.Owned.ShouldBeTrue();
            db.HostBudgets.Add(Budget("rolled-back"));
            await unit.SaveAsync(CancellationToken.None);
            // Disposed without a commit: rolled back.
        }
        unit.Discard();

        await using (var owner = await unit.BeginAsync(CancellationToken.None, IsolationLevel.Serializable))
        {
            (await db.Database.SqlQueryRaw<string>("SELECT current_setting('transaction_isolation') AS \"Value\"").ToListAsync()).Single()
                .ShouldBe("serializable");
            await using (var joined = await unit.BeginAsync(CancellationToken.None))
            {
                joined.Owned.ShouldBeFalse();
                db.HostBudgets.Add(Budget("kept"));
                await unit.SaveAsync(CancellationToken.None);
                await joined.RollbackAsync(CancellationToken.None); // The owner decides; this is a no-op.
            }
            unit.InTransaction.ShouldBeTrue();
            await owner.CommitAsync(CancellationToken.None);
        }

        await using var verify = new AppDbContext(options);
        (await verify.HostBudgets.AsNoTracking().Select(b => b.HostId).ToListAsync()).ShouldBe(["kept"]);
    }

    [Test]
    public async Task Conflicts_map_to_typed_outcomes()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using (var seed = new AppDbContext(options))
        {
            seed.HostBudgets.Add(Budget("local"));
            await seed.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            db.HostBudgets.Add(Budget("local"));
            (await new EfUnitOfWork(db).TrySaveAsync(CancellationToken.None))
                .ShouldBe(new SaveOutcome.DuplicateKey("PK_HostBudgets"));
        }

        var task = Phase9Rows.Task(DateTime.UtcNow);
        var debt = Phase9Rows.Debt(task.Id, AgentTaskSyncDebtState.Pending);
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentTasks.Add(task);
            seed.AgentTaskSyncDebts.Add(debt);
            await seed.SaveChangesAsync();
        }
        await using var stale = new AppDbContext(options);
        var mine = await stale.AgentTaskSyncDebts.SingleAsync(d => d.Id == debt.Id);
        await using (var other = new AppDbContext(options))
        {
            var theirs = await other.AgentTaskSyncDebts.SingleAsync(d => d.Id == debt.Id);
            theirs.Revision++;
            await other.SaveChangesAsync();
        }
        mine.Revision++;
        mine.State = AgentTaskSyncDebtState.Held;
        (await new EfUnitOfWork(stale).TrySaveAsync(CancellationToken.None))
            .ShouldBe(new SaveOutcome.ConcurrencyConflict());
    }

    [Test]
    public async Task Row_and_advisory_locks_block_a_second_transaction_until_the_first_ends()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using (var seed = new AppDbContext(options))
        {
            seed.HostBudgets.Add(Budget("local"));
            await seed.SaveChangesAsync();
        }
        await using var a = new AppDbContext(options);
        await using var b = new AppDbContext(options);
        await Should.ThrowAsync<InvalidOperationException>(() => new EfRowLocks(a).LockAsync<HostBudget>("local", CancellationToken.None));
        await Should.ThrowAsync<InvalidOperationException>(() => new EfAdvisoryLocks(a).AcquireAsync("phase9", CancellationToken.None));

        var first = await new EfUnitOfWork(a).BeginAsync(CancellationToken.None);
        (await new EfRowLocks(a).LockAsync<HostBudget>("local", CancellationToken.None)).ShouldBeTrue();
        (await new EfRowLocks(a).LockAsync<HostBudget>("missing", CancellationToken.None)).ShouldBeFalse();
        await new EfAdvisoryLocks(a).AcquireAsync("phase9", CancellationToken.None);
        (await new EfAdvisoryLocks(a).TryAcquireAsync("phase9", CancellationToken.None)).ShouldBeTrue("re-entrant in one session");

        var second = await new EfUnitOfWork(b).BeginAsync(CancellationToken.None);
        (await new EfAdvisoryLocks(b).TryAcquireAsync("phase9", CancellationToken.None)).ShouldBeFalse();
        var rowWait = new EfRowLocks(b).LockAsync<HostBudget>("local", CancellationToken.None);
        await Task.Delay(300);
        rowWait.IsCompleted.ShouldBeFalse("FOR UPDATE waits for the first transaction");

        await first.CommitAsync(CancellationToken.None);
        (await rowWait).ShouldBeTrue();
        (await new EfAdvisoryLocks(b).TryAcquireAsync("phase9", CancellationToken.None)).ShouldBeTrue("released at commit");
        await second.CommitAsync(CancellationToken.None);
        await first.DisposeAsync();
        await second.DisposeAsync();
    }

    [Test]
    public async Task Set_based_writes_return_counts_and_a_compare_and_swap_has_one_winner()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        db.HostBudgets.AddRange(Budget("a"), Budget("b"), Budget("c"));
        await db.SaveChangesAsync();
        var writer = new EfSetBasedWriter(db);

        (await writer.UpdateAsync<HostBudget>(h => h.Revision == 1,
            [ColumnValue<HostBudget>.Of(h => h.Revision, 2), ColumnValue<HostBudget>.Of(h => h.Reason, "swapped")],
            CancellationToken.None)).ShouldBe(3);
        (await writer.UpdateAsync<HostBudget>(h => h.HostId == "a" && h.Revision == 2,
            [ColumnValue<HostBudget>.Of(h => h.Revision, 3)], CancellationToken.None)).ShouldBe(1, "the compare-and-swap wins");
        (await writer.UpdateAsync<HostBudget>(h => h.HostId == "a" && h.Revision == 2,
            [ColumnValue<HostBudget>.Of(h => h.Revision, 3)], CancellationToken.None)).ShouldBe(0, "the stale swap changes nothing");
        (await writer.UpdateAsync<HostBudget>(h => h.HostId == "b",
            [ColumnValue<HostBudget>.Of(h => h.MaxInFlight, (int?)null)], CancellationToken.None)).ShouldBe(1);
        (await writer.DeleteAsync<HostBudget>(h => h.HostId != "a", CancellationToken.None)).ShouldBe(2);

        await using var verify = new AppDbContext(options);
        var left = await verify.HostBudgets.AsNoTracking().SingleAsync();
        (left.HostId, left.Revision, left.Reason).ShouldBe(("a", 3, "swapped"));
    }

    private static HostBudget Budget(string host) => new()
    {
        HostId = host, MaxInFlight = 4, Reason = "phase9", UpdatedAt = DateTime.UtcNow, Revision = 1,
    };
}
