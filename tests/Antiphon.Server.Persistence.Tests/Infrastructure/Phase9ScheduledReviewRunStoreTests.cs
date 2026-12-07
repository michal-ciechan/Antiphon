using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ScheduledReviewRunStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Only_a_queued_or_running_run_is_open()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var queued = Run(ReviewRunStatus.Queued, 1);
        var running = Run(ReviewRunStatus.Running, 2);
        var done = Run(ReviewRunStatus.Merged, 3);
        db.ReviewRuns.AddRange(queued, running, done);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ScheduledReviewRunStore(db);

        (await store.IsOpenAsync(queued.Id, default)).ShouldBeTrue();
        (await store.IsOpenAsync(running.Id, default)).ShouldBeTrue();
        (await store.IsOpenAsync(done.Id, default)).ShouldBeFalse();
        (await store.IsOpenAsync(Guid.NewGuid(), default)).ShouldBeFalse();
    }

    private static ReviewRun Run(ReviewRunStatus status, int number)
    {
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/scheduled", number);
        return new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = status,
            Stage = ReviewStage.Review, StartedAt = Now, UpdatedAt = Now,
        };
    }
}
