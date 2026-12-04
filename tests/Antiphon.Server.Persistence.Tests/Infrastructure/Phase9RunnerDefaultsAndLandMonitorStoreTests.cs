using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RunnerDefaultsAndLandMonitorStoreTests
{
    [Test]
    public async Task Runner_defaults_initialization_discards_losing_insert_and_reads_winner()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var first = new AppDbContext(options);
        await using var second = new AppDbContext(options);
        var winner = new RunnerDefaultSettingsStore(first);
        var loser = new RunnerDefaultSettingsStore(second);
        var now = DateTime.UtcNow;

        (await loser.FindSnapshotAsync(default)).ShouldBeNull();
        winner.AddSettings(new RunnerRoutingSettings { GlobalRunnerId = "desktop", UpdatedAt = now });
        winner.AddRevision(new RunnerRoutingRevision
        {
            Id = Guid.NewGuid(), Revision = 1, CreatedAt = now, Reason = "winner",
        });
        (await winner.TrySaveInitializationAsync(default)).ShouldBeTrue();

        loser.AddSettings(new RunnerRoutingSettings { GlobalRunnerId = "other", UpdatedAt = now });
        loser.AddRevision(new RunnerRoutingRevision
        {
            Id = Guid.NewGuid(), Revision = 1, CreatedAt = now, Reason = "loser",
        });
        (await loser.TrySaveInitializationAsync(default)).ShouldBeFalse();
        second.ChangeTracker.Entries().ShouldBeEmpty();
        (await loser.ReadSettingsAsync(default)).GlobalRunnerId.ShouldBe("desktop");
        (await loser.ListRevisionsAsync(null, 2, default)).Single().Reason.ShouldBe("winner");
    }

    [Test]
    public async Task Monitor_reload_discards_pending_snapshot_after_another_writer_completes_request()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var task = Phase9Rows.Task(now);
        var request = new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = task.Id, IsPending = true, State = LandRequestState.Queued,
            RequestedAt = now, LastProgressAt = now, LastEvaluatedAt = now,
        };
        writer.AddRange(task, request);
        await writer.SaveChangesAsync();

        var store = new AgentTaskLandMonitorStore(observer);
        (await store.ListPendingRequestIdsAsync(default)).ShouldBe([request.Id]);
        await using var readTransaction = await new EfUnitOfWork(observer).BeginAsync(default);
        var snapshot = await store.LoadRequestAsync(request.Id, default);

        await using (var writeTransaction = await new EfUnitOfWork(writer).BeginAsync(default))
        {
            (await new EfRowLocks(writer).LockAsync<AgentTask>(task.Id, default)).ShouldBeTrue();
            request.IsPending = false;
            request.State = LandRequestState.Completed;
            request.ConcurrencyToken = Guid.NewGuid();
            await writer.SaveChangesAsync();
            await writeTransaction.CommitAsync(default);
        }

        (await new EfRowLocks(observer).LockAsync<AgentTask>(task.Id, default)).ShouldBeTrue();
        snapshot.IsPending.ShouldBeTrue();
        await store.ReloadRequestAsync(snapshot, default);
        snapshot.IsPending.ShouldBeFalse();
        snapshot.State.ShouldBe(LandRequestState.Completed);
        snapshot.ConcurrencyToken.ShouldBe(request.ConcurrencyToken);
    }
}
