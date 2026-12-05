using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTaskLandingProtocolStoreTests
{
    [Test]
    public async Task Pending_progress_refreshes_after_the_task_fence_and_joins_the_callers_rollback()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var reader = new AppDbContext(options);
        await using var writer = new AppDbContext(options);
        var store = new AgentTaskLandingProtocolStore(reader);
        var taskId = Guid.NewGuid();
        var request = new AgentTaskLandRequest { Id = Guid.NewGuid(), TaskId = taskId, RequestedAt = DateTime.UtcNow };
        writer.AddRange(new AgentTask { Id = taskId, RootTaskId = taskId, CreatedAt = DateTime.UtcNow }, request);
        await writer.SaveChangesAsync();
        var stale = (await store.FindPendingRequestAsync(taskId, default)).ShouldNotBeNull();

        request.HighestProgress = 2;
        await writer.SaveChangesAsync();
        var work = new EfUnitOfWork(reader);
        await using (await work.BeginAsync(default))
        {
            await new EfRowLocks(reader).LockAsync<AgentTask>(taskId, default);
            (await store.FindPendingRequestAsync(taskId, default)).ShouldBeSameAs(stale);
            await store.ReloadAsync(stale, default);
            stale.HighestProgress.ShouldBe(2);

            await using var joined = await work.BeginAsync(default);
            joined.Owned.ShouldBeFalse();
            stale.HighestProgress = 3;
            await work.SaveAsync(default);
            await joined.CommitAsync(default);
            (await store.FindRequestAsync(request.Id, taskId, default))!.HighestProgress.ShouldBe(3);
        }

        (await store.FindRequestAsync(request.Id, taskId, default))!.HighestProgress.ShouldBe(2);
        (await store.FindRequestAsync(request.Id, Guid.NewGuid(), default)).ShouldBeNull();
    }
}
