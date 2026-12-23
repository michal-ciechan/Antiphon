using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9WorktreeResidueSweepStoreTests
{
    private static readonly DateTime Now = new(2026, 9, 4, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Run_and_cursors_stay_tracked_across_saves_and_the_page_is_ordered_and_capped()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var storedCursor = new WorktreeResidueCandidateCursor
        {
            Id = Guid.NewGuid(), CandidateKey = "task:" + Guid.NewGuid().ToString("N"), LastEvaluatedAt = Now.AddDays(-1),
        };
        await using (var seed = new AppDbContext(options))
        {
            seed.WorktreeResidueCandidateCursors.Add(storedCursor);
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new WorktreeResidueSweepStore(db);
        var unitOfWork = new EfUnitOfWork(db);
        var run = new WorktreeResidueRun { Id = Guid.NewGuid(), StartedAt = Now, Preview = true, ActionBudget = 25 };
        store.AddRun(run);
        await unitOfWork.SaveAsync(default);

        var cursor = (await store.LoadCursorsAsync([storedCursor.CandidateKey, "task:absent"], default)).ShouldHaveSingleItem();
        cursor.LastOutcomeKey = "SettledTask|Held|release_required";
        var added = new WorktreeResidueCandidateCursor { Id = Guid.NewGuid(), CandidateKey = "landing:new", LastEvaluatedAt = Now };
        store.AddCursor(added);
        var late = Candidate(run.Id, Now.AddMinutes(2));
        var early = Candidate(run.Id, Now.AddMinutes(1));
        var earliest = Candidate(run.Id, Now);
        store.AddCandidate(late);
        store.AddCandidate(early);
        store.AddCandidate(earliest);
        run.Candidates = 3;
        run.FinishedAt = Now.AddMinutes(3);
        await unitOfWork.SaveAsync(default);

        var page = await store.LoadRunPageAsync(run.Id, 2, default);
        page.Select(c => c.Id).ShouldBe([earliest.Id, early.Id], "evaluation order, capped at take");

        await using var verify = new AppDbContext(options);
        var storedRun = await verify.WorktreeResidueRuns.SingleAsync(r => r.Id == run.Id);
        storedRun.Candidates.ShouldBe(3, "the run edited after its first save is committed by the second");
        storedRun.FinishedAt.ShouldBe(Now.AddMinutes(3));
        (await verify.WorktreeResidueCandidateCursors.SingleAsync(c => c.Id == storedCursor.Id))
            .LastOutcomeKey.ShouldBe("SettledTask|Held|release_required");
        (await verify.WorktreeResidueCandidateCursors.AnyAsync(c => c.Id == added.Id)).ShouldBeTrue();
    }

    [Test]
    public async Task Cleanup_landings_filter_and_queued_retry_counts_group_by_operation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        // One task per landing: a task has at most one active landing (filtered unique index).
        var pending = Landing(active: true, LandPublicationOutcome.Landed, LandCleanupStatus.Pending);
        var alreadyPresent = Landing(active: true, LandPublicationOutcome.AlreadyPresent, LandCleanupStatus.NotStarted);
        var complete = Landing(active: true, LandPublicationOutcome.Landed, LandCleanupStatus.Complete);
        var abandoned = Landing(active: true, LandPublicationOutcome.Landed, LandCleanupStatus.Abandoned);
        var unconfirmed = Landing(active: true, LandPublicationOutcome.Unconfirmed, LandCleanupStatus.Pending);
        var inactive = Landing(active: false, LandPublicationOutcome.Landed, LandCleanupStatus.Pending);
        AgentTaskLanding[] all = [pending, alreadyPresent, complete, abandoned, unconfirmed, inactive];
        var run = new WorktreeResidueRun { Id = Guid.NewGuid(), StartedAt = Now };
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentTasks.AddRange(all.Select(o => new AgentTask { Id = o.TaskId, RootTaskId = o.TaskId, CreatedAt = Now }));
            await seed.SaveChangesAsync();
            seed.AgentTaskLandings.AddRange(all);
            await seed.SaveChangesAsync();
            seed.WorktreeResidueRuns.Add(run);
            AgentTaskLandRequest Retry(Guid? sweep) => new()
            {
                Id = Guid.NewGuid(), TaskId = pending.TaskId, RequestedAt = Now, IsPending = false,
                RequiredLandingOperationId = pending.Id, CleanupOnly = true, SweepRunId = sweep,
                Origin = sweep.HasValue ? LandRequestOrigin.ScheduledCleanup : LandRequestOrigin.ExplicitCaller
            };
            var first = Retry(run.Id);
            var second = Retry(run.Id);
            seed.AgentTaskLandRequests.AddRange(first, second, Retry(null));
            WorktreeResidueRunCandidate Visit(Guid id, string outcome)
            {
                var visit = Candidate(run.Id, Now, pending.Id, outcome);
                visit.LandRequestId = id;
                return visit;
            }
            seed.WorktreeResidueRunCandidates.AddRange(
                Visit(first.Id, "Queued"), Visit(first.Id, "Queued"), Visit(second.Id, "Partial"),
                Candidate(run.Id, Now, pending.Id, "Queued"),
                Candidate(run.Id, Now, pending.Id, "Held"),
                Candidate(run.Id, Now, complete.Id, "Queued"));
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new WorktreeResidueSweepStore(db);
        var landings = await store.LoadCleanupLandingsAsync(default);
        landings.Select(o => o.Id).OrderBy(id => id).ShouldBe(new[] { pending.Id, alreadyPresent.Id }.OrderBy(id => id));
        db.ChangeTracker.Entries().ShouldBeEmpty("cleanup landings are read untracked");

        var counts = await store.CountQueuedRetriesAsync([pending.Id, unconfirmed.Id], "Queued", default);
        counts.Count.ShouldBe(1);
        counts[pending.Id].ShouldBe(2);
    }

    private static AgentTaskLanding Landing(bool active, LandPublicationOutcome publication, LandCleanupStatus cleanup)
    {
        var id = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        return new AgentTaskLanding
        {
            Id = id, TaskId = taskId, SchemaVersion = 1, Active = active,
            Publication = publication, Cleanup = cleanup,
            RepositoryPath = @"C:\repo", WorktreePath = @"C:\trees\x", CommonDirectory = @"C:\repo",
            GitDirectory = @"C:\repo\.git", SourceFullRef = "refs/heads/feat/x", TargetFullRef = "refs/heads/master",
            OriginalSourceSha = new string('a', 40), TargetBeforeSha = new string('b', 40),
            RecoveryRefPrefix = $"refs/antiphon/land/{taskId:N}/{id:N}",
            CreatedAt = Now, UpdatedAt = Now,
        };
    }

    private static WorktreeResidueRunCandidate Candidate(
        Guid runId, DateTime evaluatedAt, Guid? landingOperationId = null, string outcome = "Held") => new()
    {
        Id = Guid.NewGuid(),
        RunId = runId,
        Lane = "Publication",
        Outcome = outcome,
        ReasonCode = "fixture",
        LandingOperationId = landingOperationId,
        EvaluatedAt = evaluatedAt,
    };
}
