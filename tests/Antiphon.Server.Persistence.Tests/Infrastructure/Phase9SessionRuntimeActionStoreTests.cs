using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SessionRuntimeActionStoreTests
{
    [Test]
    public async Task Retry_update_is_transactional_and_bypasses_the_tracked_action()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new SessionRuntimeActionStore(db);
        var work = new EfUnitOfWork(db);
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), DefinitionName = "test", Cwd = "test", CreatedAt = now, StartedAt = now, LastSeenAt = now,
        };
        var action = new SessionRuntimeAction
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, TriggerKind = "status",
            AcceptedGeneration = now, CreatedAt = now, DueAt = now, Phase = 8,
        };
        db.AgentSessions.Add(session);
        store.Add(action);
        await work.SaveAsync(default);

        (await store.ReadDueSessionsAsync(now, null, 128, default)).ShouldBe([session.Id]);
        (await store.ReadDebtAsync(session.Id, default))!.Count.ShouldBe(1);
        (await store.ReadHeadAsync(session.Id, now, 8, "channel", default))!.Id.ShouldBe(action.Id);
        await using (await work.BeginAsync(default))
        {
            (await store.RecordFailureAsync(Guid.NewGuid(), 1, now.AddSeconds(2), "TestFailure", default)).ShouldBe(0);
            (await store.RecordFailureAsync(action.Id, 1, now.AddSeconds(2), "TestFailure", default)).ShouldBe(1);
            action.Attempts.ShouldBe(0);
            (await store.ReadDueSessionsAsync(now, null, 128, default)).ShouldBeEmpty();
        }

        var persisted = await db.SessionRuntimeActions.AsNoTracking().SingleAsync();
        persisted.Attempts.ShouldBe(0);
        persisted.DueAt.ShouldBe(now);
    }
}
