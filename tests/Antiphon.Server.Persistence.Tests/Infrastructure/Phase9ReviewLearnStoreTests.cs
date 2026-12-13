using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewLearnStore"/> (the learn workflow's reads, with the case reads of
/// <see cref="ReviewLearnCaseReadStore"/>), against PostgreSQL.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewLearnStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Proposals_are_listed_by_repo_status_and_learn_run_newest_first_and_the_pool_is_tracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var learnRun = Guid.NewGuid();
        var own = Phase9ReviewLearnEvalStoreTests.Proposal("org/one", ReviewLearnStatuses.Proposed, Now.AddMinutes(-2), learnRun);
        var promoted = Phase9ReviewLearnEvalStoreTests.Proposal("org/two", ReviewLearnStatuses.Promoted, Now.AddMinutes(-1), learnRun);
        promoted.Repos = ["org/one", "org/two"];
        var merged = Phase9ReviewLearnEvalStoreTests.Proposal("org/one", ReviewLearnStatuses.Merged, Now, Guid.NewGuid());
        var foreign = Phase9ReviewLearnEvalStoreTests.Proposal("org/three", ReviewLearnStatuses.Proposed, Now, learnRun);
        db.ReviewLearnProposals.AddRange(own, promoted, merged, foreign);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewLearnStore(db);

        (await store.ListProposalsAsync("org/one", null, null, default)).Select(p => p.Id).ShouldBe([merged.Id, promoted.Id, own.Id]);
        (await store.ListProposalsAsync("org/one", " proposed ", null, default)).Select(p => p.Id).ShouldBe([own.Id]);
        (await store.ListProposalsAsync(null, null, learnRun, default)).Select(p => p.Id).ShouldBe([foreign.Id, promoted.Id, own.Id]);
        (await store.FindProposalAsync(own.Id, default))!.Repo.ShouldBe("org/one");
        (await store.FindProposalAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var pool = await store.TrackedPoolAsync([ReviewLearnStatuses.Promoted, ReviewLearnStatuses.Merged], default);
        pool.Select(p => p.Id).ShouldBe([promoted.Id, merged.Id], ignoreOrder: true);
        db.ChangeTracker.Entries().Count().ShouldBe(2);
    }

    [Test]
    public async Task Signals_findings_events_and_runs_are_read_by_their_filters()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Phase9ReviewFinalPromptStoreTests.Run(db, 1);
        run.Iterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Trigger = "opened", StartedAt = Now });
        var finding = Finding(run, "F1");
        var other = Finding(run, "F2");
        db.ReviewFindings.AddRange(finding, other);
        var reply = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = finding.Id, Action = ReviewFindingAction.Dispute, ActorLogin = "octocat", Text = "not a bug", CreatedAt = Now,
        };
        db.ReviewFindingEvents.Add(reply);
        var newer = Signal(run, finding, "org/one", Now.AddMinutes(-1));
        var older = Signal(run, finding, "org/one", Now.AddMinutes(-5));
        var otherRepo = Signal(run, other, "org/two", Now.AddMinutes(-2));
        var stale = Signal(run, finding, "org/one", Now.AddDays(-30));
        db.ReviewLearnSignals.AddRange(newer, older, otherRepo, stale);
        var proposal = Phase9ReviewLearnEvalStoreTests.Proposal("org/one", ReviewLearnStatuses.Proposed, Now, Guid.NewGuid());
        proposal.SignalIds = [newer.Id, older.Id];
        db.ReviewLearnProposals.Add(proposal);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewLearnStore(db);
        var since = Now.AddDays(-1);

        (await store.RecentSignalsAsync(since, null, null, default)).Select(s => s.Id).ShouldBe([newer.Id, older.Id, otherRepo.Id], ignoreOrder: true);
        (await store.RecentSignalsAsync(since, finding.Id, null, default)).Select(s => s.Id).ShouldBe([newer.Id, older.Id], ignoreOrder: true);
        (await store.RecentSignalsAsync(since, null, "org/two", default)).Select(s => s.Id).ShouldBe([otherRepo.Id]);
        (await store.SignalsByIdAsync([newer.Id, older.Id, stale.Id], default)).Select(s => s.Id).ShouldBe([stale.Id, older.Id, newer.Id]);
        (await store.ProposalSignalIdsAsync(default)).ShouldHaveSingleItem().ShouldBe([newer.Id, older.Id]);
        (await store.FindingRunIdAsync(finding.Id, default)).ShouldBe(run.Id);
        (await store.FindingRunIdAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindingsByIdAsync([finding.Id], default)).Keys.ShouldBe([finding.Id]);
        (await store.EventTextsAsync([reply.Id], default))[reply.Id].ShouldBe("not a bug");
        var runs = await store.RunsWithIterationsAsync([run.Id], default);
        (runs[run.Id].Subject.Repo, runs[run.Id].Iterations.Count).ShouldBe(("org/one", 1));
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static ReviewFinding Finding(ReviewRun run, string key) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Key = key, Title = "t", Body = "b", FilePath = "a.cs", LineStart = 4, Anchor = "a",
        Status = ReviewFindingStatus.Open, CreatedAt = Now, UpdatedAt = Now,
    };

    private static ReviewLearnSignal Signal(ReviewRun run, ReviewFinding finding, string repo, DateTime createdAt) => new()
    {
        Id = Guid.NewGuid(), Kind = "reply", RunId = run.Id, FindingId = finding.Id, FindingKey = finding.Key, Repo = repo,
        Outcome = ReviewReplyIntent.FalsePositive, CreatedAt = createdAt,
    };
}
