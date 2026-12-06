using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SessionDeliveryProfileStoreTests
{
    [Test]
    public async Task The_snapshot_is_the_session_backend_runner_and_kind_and_null_when_missing()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, DateTime.UnixEpoch.AddDays(1));
        session.SessionBackend = SessionBackend.Herdr;
        session.RunnerId = "server2";
        session.RunnerStoreId = Guid.NewGuid();
        session.RunnerCwd = "/work";
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new SessionDeliveryProfileStore(db);
        (await store.FindSnapshotAsync(session.Id, default))
            .ShouldBe(new SessionDeliverySnapshot(SessionBackend.Herdr, "server2", AgentKind.Grok));
        (await store.FindSnapshotAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
