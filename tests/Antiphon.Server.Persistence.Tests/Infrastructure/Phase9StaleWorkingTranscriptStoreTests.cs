using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9StaleWorkingTranscriptStoreTests
{
    [Test]
    public async Task Discovery_pages_local_running_sessions_by_id_and_reconcile_reads_named_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var local = Enumerable.Range(1, 3).Select(i =>
        {
            var s = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
            s.Id = Guid.Parse($"00000000-0000-0000-0000-{i:D12}");
            return s;
        }).ToList();
        // CK_AgentSessions_RunnerBinding_AllOrNone: a runner id always comes with a store id and cwd, so every
        // stored local row has no runner at all; the blank and local-id clauses are kept but unreachable here.
        var remote = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        Bind(remote, "server2");
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at);
        var unaccepted = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        unaccepted.StartedAt = default;
        var storeBound = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        Bind(storeBound, PhoneHomeProtocol.LocalRunnerId);
        db.AgentSessions.AddRange([.. local, remote, stopped, unaccepted, storeBound]);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new StaleWorkingTranscriptStore(db);
        (await store.ListLocalRunningPageAsync(null, 2, default)).Select(r => r.Id).ShouldBe([local[0].Id, local[1].Id]);
        (await store.ListLocalRunningPageAsync(local[1].Id, 2, default)).ShouldHaveSingleItem()
            .ShouldBe(new(local[2].Id, at, SessionStatus.Running, null, null, null));
        (await store.ListOwnersAsync([remote.Id, stopped.Id, Guid.NewGuid()], 128, default)).Select(r => r.Id)
            .ShouldBe([remote.Id, stopped.Id], ignoreOrder: true);
        (await store.ReadWorkingAsync([local[0].Id], default)).ShouldBe(new Dictionary<Guid, bool> { [local[0].Id] = false },
            "an empty transcript is idle");
        (await store.ReadWorkingAsync([], default)).ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static void Bind(Antiphon.Server.Domain.Entities.AgentSession session, string runnerId)
    {
        session.RunnerId = runnerId;
        session.RunnerStoreId = Guid.NewGuid();
        session.RunnerCwd = "/work";
    }
}
