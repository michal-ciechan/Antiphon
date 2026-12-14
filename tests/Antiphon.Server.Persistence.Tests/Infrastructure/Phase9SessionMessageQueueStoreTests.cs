using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d): the queue store's session row lock waits for the holder.
/// </summary>
[Category("Integration")]
public sealed class Phase9SessionMessageQueueStoreTests
{
    [Test]
    public async Task Session_row_lock_waits_for_the_holder()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var at = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        await using (var seed = new AppDbContext(options))
        {
            seed.Add(session);
            await seed.SaveChangesAsync();
        }

        await using var held = new AppDbContext(options);
        await using var waiting = new AppDbContext(options);
        var heldStore = new SessionMessageQueueStore(held);
        var first = await new EfUnitOfWork(held).BeginAsync(CancellationToken.None, joinExisting: false);
        (await heldStore.LockSessionRowAsync(session.Id, CancellationToken.None))!.Id.ShouldBe(session.Id);
        var rowWait = new SessionMessageQueueStore(waiting).LockSessionRowAsync(session.Id, CancellationToken.None);
        await Task.Delay(300);
        rowWait.IsCompleted.ShouldBeFalse("SELECT * FOR UPDATE waits for the first transaction");

        await first.CommitAsync(CancellationToken.None);
        (await rowWait)!.Id.ShouldBe(session.Id);
        await first.DisposeAsync();

        await using var verify = new AppDbContext(options);
        (await new SessionMessageQueueStore(verify).FindSessionUntrackedAsync(session.Id, CancellationToken.None))!
            .Id.ShouldBe(session.Id);
    }
}
