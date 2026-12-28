using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SettlementAndMirrorStoreTests
{
    [Test]
    public async Task Settlement_store_lists_due_debt_and_fences_held_restamps()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow.Date;
        var due = Debt(null);
        var future = Debt(now.AddMinutes(1));
        db.AgentTaskSyncDebts.AddRange(due, future);
        await db.SaveChangesAsync();

        var store = new SettlementSyncRecoveryStore(db);
        (await store.ListDueAsync(now, default)).Select(row => row.Debt.Id).ShouldBe([due.Id]);

        await using var otherDb = new AppDbContext(options);
        var observer = new SettlementSyncRecoveryStore(otherDb);
        await using var tx = await new EfUnitOfWork(db).BeginAsync(default);
        (await store.RescheduleHeldAsync(due.Id, due.Revision + 1, now.AddHours(1), now, default)).ShouldBe(0);
        (await store.RescheduleHeldAsync(due.Id, due.Revision, now.AddHours(1), now, default)).ShouldBe(1);
        (await observer.GetDebtAsync(due.Id, default)).NextAttemptAt.ShouldBeNull();
        await tx.CommitAsync(default);
        var after = await observer.GetDebtAsync(due.Id, default);
        after.NextAttemptAt.ShouldBe(now.AddHours(1));
        after.Revision.ShouldBe(due.Revision + 1);
        after.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.TipNotReported);

        AgentTaskSyncDebt Debt(DateTime? next) => new()
        {
            Id = Guid.NewGuid(), TaskId = Guid.NewGuid(), SettlementEventId = Guid.NewGuid(),
            Attempt = 1, State = AgentTaskSyncDebtState.Held, ReasonCode = RemoteSettlementSyncReasons.TipNotReported,
            CreatedAt = now, UpdatedAt = now, NextAttemptAt = next,
        };
    }

    [Test]
    public async Task Mirror_store_locks_card_and_uses_the_shared_workspace_admission_key()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var store = new CardWorktreeMirrorCleanupStore(db);

        using var admission = store.MeasureAdmissionLock();
        await using var tx = await new EfUnitOfWork(db).BeginAsync(default);
        (await store.LockCardAsync(cardId, default)).Id.ShouldBe(cardId);
        await admission.AcquireAsync(default);

        await using var otherDb = new AppDbContext(options);
        var blocked = await Should.ThrowAsync<PostgresException>(() => otherDb.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT "Id" FROM "Cards" WHERE "Id" = {cardId} FOR UPDATE NOWAIT"""));
        blocked.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
        const string tryAdmission = """SELECT pg_try_advisory_xact_lock(1017, 459) AS "Value" """;
        (await otherDb.Database.SqlQueryRaw<bool>(tryAdmission).SingleAsync()).ShouldBeFalse();

        await tx.CommitAsync(default);
        (await otherDb.Database.SqlQueryRaw<bool>(tryAdmission).SingleAsync()).ShouldBeTrue();
    }
}
