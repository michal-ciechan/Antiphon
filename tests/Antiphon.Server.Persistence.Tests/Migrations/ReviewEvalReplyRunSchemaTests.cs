using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #387: the runs of reply-intent eval cases: the table, one claim per run, a stale claim taken over whose first holder can no longer
/// finish it, and the rows beside the review runs of the eval and in its spend.
/// </summary>
[Category("Integration")]
public sealed class ReviewEvalReplyRunSchemaTests
{
    [Test]
    public async Task Reply_runs_are_claimed_once_taken_over_when_stale_and_counted_in_their_eval()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
        await using var db = new AppDbContext(options);
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewEvalReplyRuns'
            """).ToListAsync();
        columns.ShouldContain("SettingsJson:jsonb:NO");
        columns.ShouldContain("ResultJson:jsonb:YES");

        var ct = CancellationToken.None;
        var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        ReviewEvalReplyRun Run(string evalId, string name, int repeat, DateTime at) => new()
        {
            Id = Guid.NewGuid(), EvalId = evalId, Suite = "replies", Case = name, Variant = "worded", Repeat = repeat, Status = ReviewRunStatus.Queued,
            CaseSnapshot = "replyIntent: {}", CaseHash = "aa", RequestedBy = "alice", CreatedAt = at, UpdatedAt = at,
        };
        var store = new ReviewReplyIntentEvalStore(db);
        await store.AddAsync([Run("eval00000001", "b", 1, now), Run("eval00000001", "a", 1, now), Run("eval00000001", "a", 2, now)], ct);

        // Eight workers on three runs: each run goes to one of them, the oldest and first by name first.
        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var own = new AppDbContext(options);
            return await new ReviewReplyIntentEvalStore(own).ClaimNextAsync(now, now.AddMinutes(-30), ct);
        }));
        claims.OfType<ReviewEvalReplyRun>().Select(r => (r.Case, r.Repeat)).Order().ShouldBe([("a", 1), ("a", 2), ("b", 1)]);

        // One finishes; another's server went away, and its claim is taken over an hour later.
        var done = claims.OfType<ReviewEvalReplyRun>().Single(r => r.Case == "b");
        (done.Status, done.ResultJson, done.CostUsd, done.SavedUsd, done.UpdatedAt) = (ReviewRunStatus.Closed, """{ "replies": [] }""", 0.25m, 0.1m, now.AddMinutes(1));
        (await store.FinishAsync(done, ct)).ShouldBeTrue();
        var later = now.AddHours(1);
        var taken = (await store.ClaimNextAsync(later, later.AddMinutes(-30), ct)).ShouldNotBeNull();
        var lost = claims.OfType<ReviewEvalReplyRun>().Single(r => r.Id == taken.Id);
        lost.Status = ReviewRunStatus.Failed;
        (await store.FinishAsync(lost, ct)).ShouldBeFalse("its claim was taken over");

        // Beside a review run of the same eval, by case and repeat; the list, and the spend.
        db.ReviewRuns.Add(new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/widgets", CreatedAt = now }, StartedAt = now, UpdatedAt = now,
            Status = ReviewRunStatus.Closed, DryRun = true, CostUsd = 0.5m, EvalId = "eval00000001", EvalSuite = "replies", EvalCase = "aa", EvalVariant = "worded", EvalRepeat = 1,
        });
        await db.SaveChangesAsync(ct);
        await store.AddAsync([Run("eval00000002", "a", 1, now.AddHours(2))], ct);
        var evals = new ReviewEvalStore(db);
        var rows = await evals.EvalRunsAsync("eval00000001", ct);
        rows.Select(r => (r.Case, r.Repeat, r.Reply is not null)).ShouldBe([("a", 1, true), ("a", 2, true), ("aa", 1, false), ("b", 1, true)]);
        rows[3].Reply!.SavedUsd.ShouldBe(0.1m);
        (await evals.RecentEvalRunsAsync("replies", "worded", 1, ct)).ShouldAllBe(r => r.EvalId == "eval00000002", "the newest eval, though it has no review run");
        (await evals.RecentEvalRunsAsync("replies", null, 5, ct)).Select(r => r.EvalId).Distinct().Count().ShouldBe(2);
        (await new ReviewWorkflowExecutorStore(db).TerminalSpendAsync("eval00000001", ct)).ShouldBe(0.75m);
        (await ReviewCredentialSpendQuery.SpentAsync(db, null, 1, now.AddMinutes(5), ct)).ShouldBe(0.25m, "the calls count toward the profile's cap");
    }
}
