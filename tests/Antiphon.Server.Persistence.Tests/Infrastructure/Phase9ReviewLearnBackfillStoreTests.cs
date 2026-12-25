using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewLearnBackfillStore"/> (the learn signal backfill's reads, GitHub #204), against PostgreSQL: the
/// replies without a learn signal on Antiphon's own findings, by repo and time, oldest first and tracked; the runs with their subject.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewLearnBackfillStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private const string MarkerPrefix = "(code host comment ";

    [Test]
    public async Task Unsignalled_replies_on_own_findings_are_counted_and_read_oldest_first_by_repo_and_time_tracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var one = Run(db, "org/one", 1);
        var two = Run(db, "org/two", 2);
        var own = Finding(one, "F1");
        var external = Finding(one, "F2");
        external.Flags = [IReviewLearnBackfillStore.ExternalFlag];
        var otherRepo = Finding(two, "F3");
        db.ReviewFindings.AddRange(own, external, otherRepo);
        var older = Reply(own, "fp (code host comment 11)", Now.AddMinutes(-10));
        var newer = Reply(own, "fp (code host comment 12)", Now.AddMinutes(-1));
        var signalled = Reply(own, "fp (code host comment 13)", Now.AddMinutes(-5));
        var plain = Reply(own, "no marker", Now.AddMinutes(-4));
        var onExternal = Reply(external, "fp (code host comment 14)", Now.AddMinutes(-3));
        var onOtherRepo = Reply(otherRepo, "fp (code host comment 15)", Now.AddMinutes(-2));
        db.ReviewFindingEvents.AddRange(older, newer, signalled, plain, onExternal, onOtherRepo);
        db.ReviewLearnSignals.Add(new ReviewLearnSignal
        {
            Id = Guid.NewGuid(), Kind = "reply", RunId = one.Id, FindingId = own.Id, FindingEventId = signalled.Id, FindingKey = own.Key,
            Repo = "org/one", Outcome = ReviewReplyIntent.FalsePositive, CreatedAt = Now,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewLearnBackfillStore(db);

        var (total, events) = await store.UnsignalledRepliesAsync(MarkerPrefix, "org/one", null, default);
        total.ShouldBe(2);
        events.Select(e => e.Id).ShouldBe([older.Id, newer.Id]);
        db.ChangeTracker.Entries<ReviewFindingEvent>().Count().ShouldBe(2);
        db.ChangeTracker.Clear();

        var (allTotal, all) = await store.UnsignalledRepliesAsync(MarkerPrefix, null, null, default);
        allTotal.ShouldBe(3);
        all.Select(e => e.Id).ShouldBe([older.Id, onOtherRepo.Id, newer.Id]);

        var (recentTotal, recent) = await store.UnsignalledRepliesAsync(MarkerPrefix, null, Now.AddMinutes(-2), default);
        recentTotal.ShouldBe(2);
        recent.Select(e => e.Id).ShouldBe([onOtherRepo.Id, newer.Id]);
    }

    [Test]
    public async Task Runs_are_read_with_their_subject_untracked_and_a_signal_is_added()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Run(db, "org/one", 1);
        var finding = Finding(run, "F1");
        db.ReviewFindings.Add(finding);
        var reply = Reply(finding, "fp (code host comment 11)", Now);
        db.ReviewFindingEvents.Add(reply);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewLearnBackfillStore(db);

        var runs = await store.RunsWithSubjectAsync([run.Id, Guid.NewGuid()], default);
        runs.Keys.ShouldBe([run.Id]);
        runs[run.Id].Subject.Repo.ShouldBe("org/one");
        (await store.FindingsByIdAsync([finding.Id], default)).Keys.ShouldBe([finding.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddSignal(new ReviewLearnSignal
        {
            Id = Guid.NewGuid(), Kind = "reply", RunId = run.Id, FindingId = finding.Id, FindingEventId = reply.Id, FindingKey = finding.Key,
            Repo = "org/one", Outcome = ReviewReplyIntent.FalsePositive, CreatedAt = Now,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await store.UnsignalledRepliesAsync(MarkerPrefix, null, null, default)).Total.ShouldBe(0);
    }

    private static ReviewRun Run(AppDbContext db, string repo, int pr)
    {
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, repo, pr);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Closed, Stage = ReviewStage.Done,
            StartedAt = Now, UpdatedAt = Now, GitHubPrNumber = pr,
        };
        db.ReviewRuns.Add(run);
        return run;
    }

    private static ReviewFinding Finding(ReviewRun run, string key) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Key = key, Title = "t", Body = "b", FilePath = "a.cs", LineStart = 4, Anchor = "a",
        Status = ReviewFindingStatus.Open, CreatedAt = Now, UpdatedAt = Now,
    };

    private static ReviewFindingEvent Reply(ReviewFinding finding, string text, DateTime at) => new()
    {
        Id = Guid.NewGuid(), FindingId = finding.Id, Action = ReviewFindingAction.Dispute, ActorLogin = "octocat", Text = text, CreatedAt = at,
    };
}
