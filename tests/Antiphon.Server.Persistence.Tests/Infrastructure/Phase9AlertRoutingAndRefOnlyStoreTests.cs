using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AlertRoutingAndRefOnlyStoreTests
{
    [Test]
    public async Task Alert_store_filters_sinks_and_preserves_the_first_recovery_stamp()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow.Date;
        var alert = new Alert
        {
            Id = Guid.NewGuid(), Severity = AlertSeverity.Critical, Source = "disk",
            Title = "Low disk", DedupKey = "critical/runner", CreatedAt = now,
        };
        var sink = Sink(AlertSeverity.Error);
        db.AddRange(alert, sink, Sink(null));
        await db.SaveChangesAsync();

        var store = new ChannelAlertStore(db);
        (await store.ListEligibleSinksAsync(AlertSeverity.Warning, default)).ShouldBeEmpty();
        (await store.ListEligibleSinksAsync(AlertSeverity.Critical, default)).ShouldBe([sink.Id]);
        (await store.ListPendingDiskAlertsAsync(now, "disk", "critical/", default))
            .ShouldHaveSingleItem().Id.ShouldBe(alert.Id);

        await store.StampExemplarAsync(alert.Id, 4, null, default);
        (await store.FindAlertAsync(alert.Id, default)).ShouldNotBeNull().RoutedAt.ShouldBeNull();
        await store.StampRecoveredAsync([alert.Id], now, default);
        await store.StampRecoveredAsync([alert.Id], now.AddMinutes(1), default);
        var delivered = (await store.FindAlertAsync(alert.Id, default)).ShouldNotBeNull();
        delivered.RoutedAt.ShouldBe(now);
        delivered.SuppressedCount.ShouldBe(4);
        (await store.ListPendingDiskAlertsAsync(now, "disk", "critical/", default)).ShouldBeEmpty();

        ChatChannel Sink(AlertSeverity? severity) => new()
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = Guid.NewGuid().ToString("N"),
            Title = "Sink", Kind = ChatChannelKind.Group, AlertMinSeverity = severity,
            CreatedAt = now, UpdatedAt = now,
        };
    }

    [Test]
    public async Task Ref_only_binding_compares_revision_and_commits_with_the_detached_task_baseline()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var task = Phase9Rows.Task(DateTime.UtcNow, status: AgentTaskStatus.Queued);
        db.Add(task);
        var binding = new TaskRefWorkspaceBinding
        {
            Id = Guid.NewGuid(), TaskId = task.Id, RepositoryPath = "/repo",
            CommonDirectory = "/repo/.git", IdentityPath = "/trees/task", Branch = "task",
            FullRef = "refs/heads/task", SelectedBaseSha = new string('a', 40),
            SelectedBaseRef = "refs/heads/master", Revision = 1,
            PreparationState = TaskRefWorkspacePreparationState.Planned,
        };
        db.Add(binding);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var work = new EfUnitOfWork(db);
        var store = new RefOnlyPreparationStore(db);
        await using var tx = await work.BeginAsync(default, joinExisting: false);
        (await new EfRowLocks(db).LockAsync<AgentTask>(task.Id, default)).ShouldBeTrue();
        (await store.IsCurrentQueuedAttemptAsync(task, default)).ShouldBeTrue();
        (await store.AdvanceBindingAsync(binding.Id, task.Id, 0, binding.PreparationState,
            TaskRefWorkspacePreparationState.RefCreated, default)).ShouldBe(0);
        (await store.AdvanceBindingAsync(binding.Id, task.Id, 1, binding.PreparationState,
            TaskRefWorkspacePreparationState.RefCreated, default)).ShouldBe(1);
        const string baseline = "{\"schemaVersion\":2}";
        store.StageProgressBaseline(task, baseline);
        await work.SaveAsync(default);

        await using var reader = new AppDbContext(options);
        (await ReadBindingAsync()).Revision.ShouldBe(1);
        await tx.CommitAsync(default);
        var updated = await ReadBindingAsync();
        updated.Revision.ShouldBe(2);
        updated.PreparationState.ShouldBe(TaskRefWorkspacePreparationState.RefCreated);
        (await reader.AgentTasks.AsNoTracking().SingleAsync(row => row.Id == task.Id))
            .ProgressBaselineJson.ShouldBe(baseline);

        Task<TaskRefWorkspaceBinding> ReadBindingAsync() =>
            reader.TaskRefWorkspaceBindings.AsNoTracking().SingleAsync(row => row.Id == binding.Id);
    }
}
