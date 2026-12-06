using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CeilingHoldFactsStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Generation_check_matches_id_and_started_at_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CeilingHoldFactsStore(db);

        (await store.SessionGenerationMatchesAsync(session.Id, At, default)).ShouldBeTrue();
        (await store.SessionGenerationMatchesAsync(session.Id, At.AddSeconds(1), default)).ShouldBeFalse();
        (await store.SessionGenerationMatchesAsync(session.Id, null, default)).ShouldBeFalse();
        (await store.SessionGenerationMatchesAsync(Guid.NewGuid(), At, default)).ShouldBeFalse();
        store.Deadlines.ShouldBeOfType<TaskDeadlineStore>();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
