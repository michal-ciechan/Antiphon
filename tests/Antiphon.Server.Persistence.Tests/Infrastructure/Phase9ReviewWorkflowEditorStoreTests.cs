using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ReviewWorkflowEditorStoreTests
{
    [Test]
    public async Task Scope_lock_fences_the_revision_read_and_rollback_leaves_only_committed_revisions()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var contender = new AppDbContext(options);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;

        const ReviewWorkflowScope scope = ReviewWorkflowScope.Repository;
        const string key = "github.example.test|1";
        const string lockName = "review-workflow-save|Repository|" + key;
        var original = Revision(key);
        var writerWork = new EfUnitOfWork(writer);
        var writerStore = new ReviewWorkflowEditorStore(writer);
        await using var held = await writerWork.BeginAsync(ct);
        await writer.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockName}, 0))", ct);
        writerStore.Add(original);
        await writerWork.SaveAsync(ct);

        var work = new EfUnitOfWork(contender);
        var store = new ReviewWorkflowEditorStore(contender);
        await using (await work.BeginAsync(ct))
        {
            var locked = store.LockScopeAsync(scope, key, ct);
            await Task.WhenAny(locked, Task.Delay(TimeSpan.FromMilliseconds(150), ct));
            locked.IsCompleted.ShouldBeFalse();
            await held.CommitAsync(ct);
            await locked;

            (await store.FindNewestIdAsync(scope, key, ct)).ShouldBe(original.Id);
            var temporary = Revision(key);
            temporary.CreatedAt = original.CreatedAt.AddMinutes(1);
            store.Add(temporary);
            store.Add(Revision("github.example.test|2"));
            await work.SaveAsync(ct);
            (await store.FindNewestIdAsync(scope, key, ct)).ShouldBe(temporary.Id);
            var (items, total) = await store.ListAsync(scope, key, skip: 1, size: 1, ct);
            total.ShouldBe(2);
            items.ShouldHaveSingleItem().Id.ShouldBe(original.Id);
        }

        (await store.ListAsync(scope, key, skip: 0, size: 10, ct)).Items.ShouldHaveSingleItem().Id.ShouldBe(original.Id);

        static ReviewWorkflowRevision Revision(string key) => new()
        {
            Id = Guid.NewGuid(), Scope = scope, RepositoryKey = key,
            Name = "Phase 9 revision", Hash = new string('a', 64), CreatedAt = DateTime.UtcNow,
        };
    }
}
