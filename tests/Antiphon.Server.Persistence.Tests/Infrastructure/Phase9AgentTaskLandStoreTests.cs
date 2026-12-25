using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d) batch g04: the land store's task row lock, the broken-target clear,
/// and the non-specialist writer list.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentTaskLandStoreTests
{
    private static readonly DateTime At = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Task_row_lock_waits_and_broken_target_clear_keeps_other_steps()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var task = Phase9Rows.Task(At, status: AgentTaskStatus.Succeeded);
        var writer = Phase9Rows.Task(At, role: AgentTaskRole.Code, status: AgentTaskStatus.Working);
        var specialist = Phase9Rows.Task(At, role: AgentTaskRole.Check, status: AgentTaskStatus.Working);
        var finished = Phase9Rows.Task(At, role: AgentTaskRole.Docs, status: AgentTaskStatus.Succeeded);
        var otherTask = Phase9Rows.Task(At, status: AgentTaskStatus.Succeeded);
        var build = Phase9Rows.Landing(task.Id, LandPhase.Verified, At);
        build.VerificationFailureStep = "build";
        build.VerificationFailingProjects = "server/Antiphon.Server.csproj";
        var other = Phase9Rows.Landing(otherTask.Id, LandPhase.Verified, At);
        other.VerificationFailureStep = "test";
        other.VerificationFailingProjects = "tests/Antiphon.Tests.csproj";
        await using (var seed = new AppDbContext(options))
        {
            seed.AddRange(task, writer, specialist, finished, otherTask, build, other);
            await seed.SaveChangesAsync();
        }

        await using var held = new AppDbContext(options);
        await using var waiting = new AppDbContext(options);
        var store = new AgentTaskLandStore(held);
        await using var scope = await new EfUnitOfWork(held).BeginAsync(CancellationToken.None, joinExisting: false);
        (await new EfRowLocks(held).LockAsync<AgentTask>(task.Id, CancellationToken.None)).ShouldBeTrue();
        (await store.FindTaskAsync(task.Id, CancellationToken.None))!.Id.ShouldBe(task.Id);

        var rowWait = WaitForLock(waiting, task.Id);
        await Task.Delay(300);
        rowWait.IsCompleted.ShouldBeFalse("SELECT 1 FROM \"AgentTasks\" FOR UPDATE waits for the first transaction");

        var cleared = await new EfSetBasedWriter(held).UpdateAsync<AgentTaskLanding>(
            o => o.VerificationFailureStep == "build" && o.VerificationFailingProjects != null,
            [ColumnValue<AgentTaskLanding>.Of(o => o.VerificationFailingProjects, (string?)null)],
            CancellationToken.None);
        cleared.ShouldBe(1);
        var tracked = (await store.FindLandingTrackedAsync(build.Id, CancellationToken.None))!;
        await store.ReloadAsync(tracked, CancellationToken.None);
        tracked.VerificationFailingProjects.ShouldBeNull();

        var writers = await store.ListWriterCandidatesAsync(task.Id, CancellationToken.None);
        writers.Select(t => t.Id).ShouldBe([writer.Id]);

        await scope.CommitAsync(CancellationToken.None);
        (await rowWait).ShouldBeTrue();

        await using var verify = new AppDbContext(options);
        var rows = await verify.AgentTaskLandings.AsNoTracking()
            .Where(o => o.Id == build.Id || o.Id == other.Id)
            .ToListAsync();
        rows.Single(o => o.Id == build.Id).VerificationFailingProjects.ShouldBeNull();
        rows.Single(o => o.Id == build.Id).VerificationFailureStep.ShouldBe("build");
        rows.Single(o => o.Id == other.Id).VerificationFailingProjects.ShouldBe("tests/Antiphon.Tests.csproj");
        rows.Single(o => o.Id == other.Id).VerificationFailureStep.ShouldBe("test");
    }

    private static async Task<bool> WaitForLock(AppDbContext db, Guid taskId)
    {
        await using var scope = await new EfUnitOfWork(db).BeginAsync(CancellationToken.None, joinExisting: false);
        return await new EfRowLocks(db).LockAsync<AgentTask>(taskId, CancellationToken.None);
    }
}
