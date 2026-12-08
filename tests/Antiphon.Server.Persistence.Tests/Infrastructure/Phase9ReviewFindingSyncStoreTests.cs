using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewFindingSyncStore"/>, the finding sync's reads, against PostgreSQL. A pending
/// response counts only on a run with a pinned head; the findings and the runs' subjects come back tracked.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewFindingSyncStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Pending_findings_are_those_on_runs_with_a_head_and_their_runs_carry_the_latest_head()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var pinned = Run("org/sync", 1, "head-1", "head-2");
        var demo = Run("org/sync", 2);
        db.ReviewRuns.AddRange(pinned, demo);
        var pending = Finding(pinned, "F1", ReviewSyncState.Pending, ReviewSyncState.Synced);
        var synced = Finding(pinned, "F2", ReviewSyncState.Synced);
        var unpinned = Finding(demo, "F1", ReviewSyncState.Pending);
        db.ReviewFindings.AddRange(pending, synced, unpinned);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewFindingSyncStore(db);

        var ids = await store.PendingFindingIdsAsync(default);
        ids.ShouldBe([pending.Id]);
        var findings = await store.TrackedFindingsAsync(ids, default);
        findings.Single().Events.Count.ShouldBe(2);
        db.Entry(findings.Single()).State.ShouldBe(EntityState.Unchanged);
        var runs = await store.RunsAsync([pinned.Id], default);
        runs.Keys.ShouldBe([pinned.Id]);
        runs[pinned.Id].HeadSha.ShouldBe("head-2");
        runs[pinned.Id].Subject.Repo.ShouldBe("org/sync");
        db.Entry(runs[pinned.Id].Subject).State.ShouldBe(EntityState.Unchanged);
    }

    private static ReviewRun Run(string repo, int pr, params string?[] heads)
    {
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, repo, pr);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running, Stage = ReviewStage.Review,
            StartedAt = Now, UpdatedAt = Now,
        };
        for (var i = 0; i < heads.Length; i++)
            run.Iterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = i + 1, Trigger = "opened", HeadSha = heads[i], StartedAt = Now });
        return run;
    }

    private static ReviewFinding Finding(ReviewRun run, string key, params ReviewSyncState[] states)
    {
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = key, Title = "t", Body = "b", FilePath = "a.cs", Anchor = "a",
            Status = ReviewFindingStatus.Open, CreatedAt = Now, UpdatedAt = Now,
        };
        foreach (var state in states)
            finding.Events.Add(new ReviewFindingEvent
            {
                Id = Guid.NewGuid(), FindingId = finding.Id, Action = ReviewFindingAction.Reply, ActorLogin = "octocat", SyncState = state,
                CreatedAt = Now,
            });
        return finding;
    }
}
