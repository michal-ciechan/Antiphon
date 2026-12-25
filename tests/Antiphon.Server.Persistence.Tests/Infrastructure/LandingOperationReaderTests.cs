using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-1729 Phase 9: the EF <see cref="LandingOperationReader"/> reads one task's landing operations from Postgres.</summary>
[Category("Integration")]
public sealed class LandingOperationReaderTests
{
    [Test]
    public async Task Reads_the_tasks_landing_operations_and_no_other()
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var task = Phase9Rows.Task(at);
        var other = Phase9Rows.Task(at);
        db.AgentTasks.AddRange(task, other);
        await db.SaveChangesAsync();
        var refused = Phase9Rows.Landing(task.Id, LandPhase.Refused, at);
        var latest = Phase9Rows.Landing(task.Id, LandPhase.PushStarted, at.AddMinutes(1));
        latest.Active = false;
        db.AgentTaskLandings.AddRange(refused, latest, Phase9Rows.Landing(other.Id, LandPhase.PushStarted, at));
        await db.SaveChangesAsync();

        var rows = await new LandingOperationReader(db).OperationsAsync(task.Id, CancellationToken.None);

        rows.OrderBy(r => r.CreatedAt).Select(r => (r.Id, r.Phase, r.CreatedAt)).ToArray()
            .ShouldBe(new[] { (refused.Id, LandPhase.Refused, at), (latest.Id, LandPhase.PushStarted, at.AddMinutes(1)) });
    }
}
