using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ReviewPollingStoreTests
{
    [Test]
    public async Task Joined_claim_writes_roll_back_together_and_only_pending_replies_can_take_an_attempt()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var store = new ReviewPollingStore(db);
        var reads = new ReviewPollingStore(reader);
        var work = new EfUnitOfWork(db);
        var now = DateTime.UtcNow;
        const string repo = "github:42";
        const string comment = "comment-1";
        const string reply = "Queued.";

        await using (await work.BeginAsync(default))
        {
            (await store.TryClaimAsync(repo, comment, 1, now, default)).ShouldBeTrue();
            await using var joinedDb = new AppDbContext(options);
            var joined = new ReviewPollingStore(joinedDb);
            await joined.JoinClaimAsync(store, default);
            await joined.SetReplyAsync(repo, comment, reply, default);
            (await store.PendingAcknowledgementsAsync(repo, 1, 10, default)).Single().Reply.ShouldBe(reply);
            (await reads.PendingAcknowledgementsAsync(repo, 1, 10, default)).ShouldBeEmpty();
        }

        await using (var claim = await work.BeginAsync(default))
        {
            (await store.TryClaimAsync(repo, comment, 1, now, default)).ShouldBeTrue();
            (await store.TryClaimAsync(repo, comment, 1, now, default)).ShouldBeFalse();
            (await store.TryBeginAcknowledgementAsync(repo, comment, 1, default)).ShouldBeFalse();
            await store.SetReplyAsync(repo, comment, reply, default);
            await claim.CommitAsync(default);
        }

        await using (var ack = await work.BeginAsync(default))
        {
            (await store.TryBeginAcknowledgementAsync(repo, comment, 1, default)).ShouldBeTrue();
            (await store.AcknowledgementAttemptsAsync(repo, comment, default)).ShouldBe(1);
            (await store.TryBeginAcknowledgementAsync(repo, comment, 1, default)).ShouldBeFalse();
            await store.MarkAcknowledgedAsync(repo, comment, now, onlyPending: false, default);
            await ack.CommitAsync(default);
        }

        await store.MarkAcknowledgedAsync(repo, comment, now.AddMinutes(1), onlyPending: true, default);
        (await reads.PendingAcknowledgementsAsync(repo, 2, 10, default)).ShouldBeEmpty();
        (await reads.TryBeginAcknowledgementAsync(repo, comment, 2, default)).ShouldBeFalse();
    }

    /// <summary>
    /// GitHub #359: a dry run or an eval run gets its own subject with the pull request's repository key and number. A newer one (Closed at
    /// its first gate) is never the pull request's run: the latest live run is, so commands, refresh and reconcile act on it. A pull
    /// request with only dry or eval runs has no run.
    /// </summary>
    [Test]
    public async Task C359_a_newer_dry_or_eval_run_is_never_the_pull_requests_run()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        var live = Run(7, ReviewRunStatus.AtGate, now.AddHours(-2));
        var dry = Run(7, ReviewRunStatus.Closed, now.AddMinutes(-30), dryRun: true);
        var eval = Run(7, ReviewRunStatus.Closed, now.AddMinutes(-10), dryRun: true, evalId: "eval-ab");
        var evalOnly = Run(8, ReviewRunStatus.Closed, now.AddMinutes(-5), dryRun: true, evalId: "eval-ab");
        var older = Run(9, ReviewRunStatus.Closed, now.AddHours(-3));
        var newer = Run(9, ReviewRunStatus.AwaitingFixes, now.AddHours(-1));
        db.ReviewRuns.AddRange(live, dry, eval, evalOnly, older, newer);
        await db.SaveChangesAsync();

        var runs = await new ReviewPollingStore(db).LatestRunsAsync(ReviewHost.GitHub, "github|42", default);

        runs[7].Id.ShouldBe(live.Id, "the live run, not the newer dry or eval run");
        runs[7].Status.ShouldBe(ReviewRunStatus.AtGate);
        runs.ContainsKey(8).ShouldBeFalse("only an eval run: the pull request has no run");
        runs[9].Id.ShouldBe(newer.Id, "the latest live run");
    }

    private static ReviewRun Run(int pr, ReviewRunStatus status, DateTime startedAt, bool dryRun = false, string? evalId = null) => new()
    {
        Id = Guid.NewGuid(),
        Subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", ProviderRepositoryKey = "github|42", PrNumber = pr,
            Title = "Change", AuthorLogin = "dana", CreatedAt = startedAt,
        },
        Status = status,
        DryRun = dryRun,
        EvalId = evalId,
        StartedAt = startedAt,
        UpdatedAt = startedAt,
    };
}
