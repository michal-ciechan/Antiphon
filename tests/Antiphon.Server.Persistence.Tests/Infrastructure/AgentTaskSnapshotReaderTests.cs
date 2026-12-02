using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-1729 Phase 9: the EF <see cref="AgentTaskSnapshotReader"/> returns an untracked task row from Postgres.</summary>
[Category("Integration")]
public sealed class AgentTaskSnapshotReaderTests
{
    [Test]
    public async Task Reads_an_untracked_task_row()
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var task = Phase9Rows.Task(DateTime.UtcNow);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var reader = new AgentTaskSnapshotReader(db);
        var found = (await reader.FindAsync(task.Id, CancellationToken.None)).ShouldNotBeNull();
        found.Goal.ShouldBe(task.Goal);
        db.ChangeTracker.Entries().ShouldBeEmpty("the snapshot is untracked");
        (await reader.FindAsync(Guid.NewGuid(), CancellationToken.None)).ShouldBeNull();
        (await reader.ListAsync([task.Id, Guid.NewGuid()], CancellationToken.None)).ShouldHaveSingleItem().Id.ShouldBe(task.Id);
        db.ChangeTracker.Entries().ShouldBeEmpty("the list is untracked");
    }
}
