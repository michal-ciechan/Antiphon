using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-1729 Phase 9: <see cref="ReviewDemoSeedStore"/>, the demo seeder's adds, against PostgreSQL.</summary>
[Category("Integration")]
public sealed class Phase9ReviewDemoSeedStoreTests
{
    [Test]
    public async Task A_run_and_its_subject_are_added_tracked_and_saved_with_its_graph()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/demo", 1);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Merged, Stage = ReviewStage.Review,
            StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        run.Iterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Trigger = "opened", StartedAt = DateTime.UtcNow });
        var store = new ReviewDemoSeedStore(db);

        store.AddSubject(subject);
        store.AddRun(run);
        db.Entry(run).State.ShouldBe(EntityState.Added);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await db.ReviewRuns.AsNoTracking().Include(r => r.Iterations).SingleAsync(r => r.Id == run.Id)).Iterations.Count.ShouldBe(1);
        (await db.ReviewSubjects.AsNoTracking().CountAsync(s => s.Id == subject.Id)).ShouldBe(1);
    }
}
