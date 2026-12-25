using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-1729 Phase 9: the EF <see cref="RunnerStateReader"/> lists every runner state row from Postgres.</summary>
[Category("Integration")]
public sealed class RunnerStateReaderTests
{
    [Test]
    public async Task Lists_every_runner_state_row()
    {
        // The list is global, so the test owns an isolated clone.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        db.SessionRunnerStates.AddRange(
            new SessionRunnerState { RunnerId = "linux-a", Draining = true, DrainReason = "upgrade", UpdatedAt = now },
            new SessionRunnerState { RunnerId = "linux-b", UpdatedAt = now });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await new RunnerStateReader(db).ListAsync(CancellationToken.None);

        rows.Select(r => r.RunnerId).Order(StringComparer.Ordinal).ShouldBe(["linux-a", "linux-b"]);
        rows.Single(r => r.RunnerId == "linux-a").DrainReason.ShouldBe("upgrade");
        db.ChangeTracker.Entries().ShouldBeEmpty("the rows are untracked");
    }
}
