using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SlashCommandCatalogStoreTests
{
    [Test]
    public async Task The_session_read_is_untracked_and_null_for_an_unknown_id()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, DateTime.UnixEpoch.AddDays(1));
        session.Cwd = "/work/project";
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new SlashCommandCatalogStore(db);
        (await store.FindSessionAsync(session.Id, default)).ShouldNotBeNull().Cwd.ShouldBe("/work/project");
        (await store.FindSessionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
