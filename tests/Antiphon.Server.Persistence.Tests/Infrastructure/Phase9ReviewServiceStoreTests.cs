using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewServiceStore"/> against PostgreSQL. The run write lock is
/// <c>SELECT 1 FROM "ReviewRuns" FOR NO KEY UPDATE</c>, and retiring agent items skips only those rows.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewServiceStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task The_run_write_lock_blocks_another_context_and_retiring_agent_items_skips_only_them()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var run = new ReviewRun { Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "test/service" } };
        var agent = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "review", Iteration = 1, Sequence = 1,
            Kind = ReviewNodeKind.Agent, ItemKey = "security", Status = ReviewNodeStatus.Pending,
        };
        var code = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "intake", Iteration = 1, Sequence = 2,
            Kind = ReviewNodeKind.Code, Status = ReviewNodeStatus.Pending,
        };
        db.ReviewRuns.Add(run);
        db.ReviewNodeExecutions.AddRange(agent, code);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new ReviewServiceStore(db);
        var unit = new EfUnitOfWork(db);
        await using var held = await unit.BeginAsync(default, joinExisting: false);
        await store.LockRunWriteAsync(run.Id, default);

        await using var other = new AppDbContext(options);
        var otherStore = new ReviewServiceStore(other);
        var otherUnit = new EfUnitOfWork(other);
        await using var otherHeld = await otherUnit.BeginAsync(default, joinExisting: false);
        var waiting = otherStore.LockRunWriteAsync(run.Id, default);
        await Task.Delay(300);
        waiting.IsCompleted.ShouldBeFalse();

        await store.RetireAgentItemsBeforeAsync(run.Id, 2, Now, captureOutbox: false, default);
        await held.CommitAsync(default);
        await waiting;

        var rows = await db.ReviewNodeExecutions.AsNoTracking().OrderBy(n => n.Sequence).ToListAsync();
        rows.Select(n => (n.NodeId, n.Status, n.Outcome, n.Summary)).ShouldBe([
            ("review", ReviewNodeStatus.Skipped, ReviewNodeExecution.SupersededOutcome, "superseded by iteration 2"),
            ("intake", ReviewNodeStatus.Pending, null, null),
        ]);
    }
}
