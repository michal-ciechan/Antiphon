using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SessionReconciliationStoreTests
{
    [Test]
    public async Task Owner_scoped_live_read_is_tracked_and_reload_under_the_lock_sees_committed_state()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var ct = CancellationToken.None;
        var now = DateTime.UtcNow;
        var local = NewSession(now, null);
        var remote = NewSession(now, "remote");
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.AddRange(local, remote);
            await seed.SaveChangesAsync(ct);
        }

        await using var scan = new AppDbContext(options);
        var store = new SessionReconciliationStore(scan);
        var work = new EfUnitOfWork(scan);
        await using var transaction = await work.BeginAsync(ct);
        var tracked = (await store.ListLiveAsync([SessionStatus.Running], null, ct)).ShouldHaveSingleItem();
        tracked.Id.ShouldBe(local.Id);

        await using (var writer = new AppDbContext(options))
        {
            var otherStore = new SessionReconciliationStore(writer);
            var other = (await otherStore.ListLiveAsync([SessionStatus.Running], null, ct)).ShouldHaveSingleItem();
            other.Status = SessionStatus.Failed;
            other.FailureReason = "committed before the scan lock";
            await new EfUnitOfWork(writer).SaveAsync(ct);
        }

        (await new EfRowLocks(scan).LockAsync<AgentSession>(local.Id, ct)).ShouldBeTrue();
        await store.ReloadAsync(tracked, ct);
        tracked.Status.ShouldBe(SessionStatus.Failed);
        tracked.FailureReason.ShouldBe("committed before the scan lock");
        store.HasChanges().ShouldBeFalse();
        (await store.ListLiveAsync([SessionStatus.Running], remote.RunnerId, ct)).ShouldHaveSingleItem().Id.ShouldBe(remote.Id);
        await transaction.CommitAsync(ct);
    }

    private static AgentSession NewSession(DateTime now, string? runnerId) => new()
    {
        Id = Guid.NewGuid(),
        RunnerId = runnerId,
        RunnerStoreId = runnerId is null ? null : Guid.NewGuid(),
        RunnerCwd = runnerId is null ? null : "/phase9",
        Status = SessionStatus.Running,
        CreatedAt = now,
        StartedAt = now,
        LastSeenAt = now,
    };
}
