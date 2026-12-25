using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTaskWorktreeBaseResolverStoreTests
{
    [Test]
    public async Task The_project_base_branch_and_the_open_writer_read_filter_as_the_resolver_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = "phase9-base", GitRepositoryUrl = "https://example.test/base.git", BaseBranch = "develop",
            CreatedAt = now, UpdatedAt = now,
        };
        db.Projects.Add(project);
        const string tree = "/trees/source";
        var task = Phase9Rows.Task(now, status: AgentTaskStatus.Working);
        task.WorktreePath = tree;
        var row = Phase9Rows.Task(now, status: AgentTaskStatus.Blocked);
        row.WorktreePath = tree;
        var finished = Phase9Rows.Task(now);
        finished.WorktreePath = tree;
        var elsewhere = Phase9Rows.Task(now, status: AgentTaskStatus.Working);
        elsewhere.WorktreePath = "/trees/other";
        db.AgentTasks.AddRange(task, row, finished, elsewhere);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTaskWorktreeBaseResolverStore(db);

        (await store.FindProjectBaseBranchAsync(project.Id, default)).ShouldBe("develop");
        (await store.FindProjectBaseBranchAsync(Guid.NewGuid(), default)).ShouldBeNull();
        store.Siblings.ShouldBeOfType<CardSiblingInventoryStore>();

        // Only the two excluded tasks, a finished task and another tree touch the source's worktree.
        (await store.HasOpenWriterAsync(task, row, default)).ShouldBeFalse();

        var shared = Phase9Rows.Task(now, status: AgentTaskStatus.Queued);
        shared.WorkingDirectory = tree;
        db.AgentTasks.Add(shared);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await store.HasOpenWriterAsync(task, row, default)).ShouldBeTrue();
        (await store.HasOpenWriterAsync(shared, row, default)).ShouldBeTrue();
        (await store.HasOpenWriterAsync(new AgentTask { Id = Guid.NewGuid() }, elsewhere, default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
