using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ProjectStoreTests
{
    [Test]
    public async Task Local_project_is_visible_after_commit_and_snapshot_reads_do_not_reuse_tracking()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var writes = new ProjectStore(writer);
        var reads = new ProjectStore(reader);
        var work = new EfUnitOfWork(writer);
        var project = new Project { Id = Guid.NewGuid(), Name = "Local", GitRepositoryUrl = "", LocalRepositoryPath = "/local" };

        await using (var transaction = await work.BeginAsync(default))
        {
            writes.Add(project);
            await work.SaveAsync(default);
            (await reads.FindSnapshotAsync(project.Id, default)).ShouldBeNull();
            await transaction.CommitAsync(default);
        }

        var tracked = await reads.FindAsync(project.Id, default);
        tracked.ShouldNotBeNull();
        tracked.Name = "Unsaved";
        var snapshot = await reads.FindSnapshotAsync(project.Id, default);
        snapshot.ShouldNotBeNull();
        snapshot.Name.ShouldBe("Local");
        snapshot.GitRepositoryUrl.ShouldBeEmpty();
        snapshot.LocalRepositoryPath.ShouldBe("/local");
    }
}
