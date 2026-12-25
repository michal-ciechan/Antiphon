using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #238: the screens tables (ScreensRuns, one per PR head; ScreenShots; ScreenComments) are applied, and
/// <see cref="ScreensStore"/> refuses a second run for the same head, finds active PR flows whose current head has no run, claims the
/// oldest queued run once, fails runs a restart cut off, replaces a run's shots, marks comments sent, picks the latest run that is
/// not skipped, and deletes expired runs that are not their PR's newest. <c>Down</c> is read, not run.
/// </summary>
[Category("Integration")]
public sealed class ScreensSchemaTests
{
    private static readonly DateTime Now = DateTime.Parse("2026-12-12T10:00:00Z").ToUniversalTime();

    [Test]
    public async Task Screens_schema_round_trips_runs_shots_comments_and_candidates()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_TeamHomeScreens", StringComparison.Ordinal));

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || udt_name || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name IN ('ScreensRuns', 'ScreenShots', 'ScreenComments')
            """).ToListAsync();
        columns.ShouldContain("ScreensRuns:HeadSha:varchar:NO");
        columns.ShouldContain("ScreensRuns:Note:varchar:YES");
        columns.ShouldContain("ScreenShots:DiffRatio:float8:NO");
        columns.ShouldContain("ScreenShots:FindingsJson:text:YES");
        columns.ShouldContain("ScreenComments:X:float8:NO");
        columns.ShouldContain("ScreenComments:FixId:uuid:YES");

        var store = new ScreensStore(db);

        // Candidates: PR 7's flow has a run at head h7a and no screens run; PR 8 is merged; PR 9 has no flow.
        db.Set<ChangeFlow>().AddRange(Flow(7), Flow(8));
        db.ReviewRuns.AddRange(Run(7, "h7a", ReviewRunStatus.Running, Now.AddHours(-1)), Run(8, "h8", ReviewRunStatus.Merged, Now.AddHours(-1)),
            Run(9, "h9", ReviewRunStatus.Running, Now.AddHours(-1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var candidate = (await store.CandidatesAsync(10, default)).ShouldHaveSingleItem();
        (candidate.Repo, candidate.PrNumber, candidate.HeadSha, candidate.BaseSha, candidate.HeadRef).ShouldBe(("acme/widgets", 7, "h7a", "base7", "b/7"));

        // One run per head: the second insert loses and reports it.
        var first = ScreensRunAt(7, "h7a", ScreensRun.Queued, Now.AddMinutes(-30));
        (await store.AddRunAsync(first, default)).ShouldBeTrue();
        (await store.AddRunAsync(ScreensRunAt(7, "h7a", ScreensRun.Queued, Now), default)).ShouldBeFalse();
        (await store.CandidatesAsync(10, default)).ShouldBeEmpty("the head has a run now");

        // The oldest queued run is claimed once.
        var claimed = (await store.ClaimNextAsync(Now, default))!;
        (claimed.Id, claimed.Status, claimed.StartedAt).ShouldBe((first.Id, ScreensRun.Running, Now));
        (await store.ClaimNextAsync(Now, default)).ShouldBeNull();

        // Shots replace, comments are marked sent.
        await store.ReplaceShotsAsync(first.Id, [Shot(first.Id, "a--x", "desktop"), Shot(first.Id, "a--x", "phone")], default);
        await store.ReplaceShotsAsync(first.Id, [Shot(first.Id, "b--y", "desktop")], default);
        (await store.ShotsAsync(first.Id, default)).Select(s => s.StoryId).ShouldBe(["b--y"]);
        var comment = new ScreenComment
        {
            Id = Guid.NewGuid(), Repo = "acme/widgets", PrNumber = 7, RunId = first.Id, StoryId = "b--y", Viewport = "desktop", X = 0.1, Y = 0.2,
            Width = 0.3, Height = 0.4, Body = "Too tight", Author = "dana", CreatedAt = Now, UpdatedAt = Now,
        };
        await store.AddCommentAsync(comment, default);
        var fix = Guid.NewGuid();
        await store.MarkCommentsSentAsync([comment.Id], ScreenComment.ToAgent, fix, Now.AddMinutes(1), default);
        (await store.CommentsAsync("acme/widgets", 7, default)).ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            c => (c.State, c.SentTo, c.FixId, c.X).ShouldBe((ScreenComment.Sent, ScreenComment.ToAgent, (Guid?)fix, 0.1)));

        // A run still running after a restart fails; the run is saved whole and nothing stays tracked.
        (await store.FailInterruptedAsync(Now.AddMinutes(1), Now.AddMinutes(2), default)).ShouldBe(1);
        var failed = (await store.GetRunAsync(first.Id, default))!;
        (failed.Status, failed.FinishedAt).ShouldBe((ScreensRun.Failed, Now.AddMinutes(2)));
        failed.Status = ScreensRun.Done;
        failed.Changed = 1;
        failed.Stories = 1;
        await store.SaveRunAsync(failed, default);
        db.ChangeTracker.Entries<ScreensRun>().ShouldBeEmpty();

        // Latest prefers a run that is not skipped; Needs me sees the done run with changes.
        var skipped = ScreensRunAt(7, "h7b", ScreensRun.Skipped, Now.AddMinutes(5));
        await store.AddRunAsync(skipped, default);
        (await store.LatestAsync("acme/widgets", 7, default))!.Id.ShouldBe(first.Id);
        (await store.RecentDoneAsync(Now.AddDays(-1), 10, default)).ShouldHaveSingleItem().Id.ShouldBe(first.Id);

        // Expired: the older run of PR 7 (a newer one exists) goes with its shots; the newest stays.
        (await store.ExpiredAsync(Now.AddMinutes(1), 10, default)).Select(r => r.Id).ShouldBe([first.Id]);
        await store.DeleteRunAsync(first.Id, default);
        (await store.GetRunAsync(first.Id, default)).ShouldBeNull();
        (await store.ShotsAsync(first.Id, default)).ShouldBeEmpty();
        (await store.ExpiredAsync(Now.AddDays(1), 10, default)).ShouldBeEmpty("the PR's newest run is kept");

        var assembly = db.GetService<IMigrationsAssembly>();
        var id = assembly.Migrations.Keys.Single(key => key.EndsWith("_TeamHomeScreens", StringComparison.Ordinal));
        var down = assembly.CreateMigration(assembly.Migrations[id], db.Database.ProviderName!).DownOperations;
        down.OfType<DropTableOperation>().Select(o => o.Name).Order().ShouldBe(["ScreenComments", "ScreenShots", "ScreensRuns"]);
    }

    /// <summary>
    /// GitHub #240: the scenario book columns on ScreenShots and the ScenarioScoreOverrides table (one per repo, story and viewport,
    /// upserted). A book is PR 0: the repos with screens runs leave it out, the latest done book is found, and an older book expires only
    /// once a newer one is done.
    /// </summary>
    [Test]
    public async Task Scenario_book_schema_keeps_scores_and_one_override_per_story_and_viewport()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_TeamHomeScenarioBook", StringComparison.Ordinal));
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || udt_name || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name IN ('ScreenShots', 'ScenarioScoreOverrides')
            """).ToListAsync();
        columns.ShouldContain("ScreenShots:ScenarioJson:varchar:YES");
        columns.ShouldContain("ScreenShots:Simple:int4:YES");
        columns.ShouldContain("ScreenShots:BaseObvious:int4:YES");
        columns.ShouldContain("ScreenShots:ScoreWhy:varchar:YES");
        columns.ShouldContain("ScreenShots:ScoredBy:varchar:YES");
        columns.ShouldContain("ScenarioScoreOverrides:StoryId:varchar:NO");
        columns.ShouldContain("ScenarioScoreOverrides:Simple:int4:YES");
        columns.ShouldContain("ScenarioScoreOverrides:Note:varchar:YES");

        var store = new ScreensStore(db);
        var pr = ScreensRunAt(7, "h7", ScreensRun.Done, Now.AddHours(-2));
        var oldBook = ScreensRunAt(0, "m1", ScreensRun.Done, Now.AddHours(-1));
        var newBook = ScreensRunAt(0, "m2", ScreensRun.Queued, Now);
        pr.Changed = 1;
        foreach (var run in new[] { pr, oldBook, newBook })
            (await store.AddRunAsync(run, default)).ShouldBeTrue();
        var shot = Shot(oldBook.Id, "scenarios-j1--1", "desktop");
        shot.ScenarioJson = """{"job":"J1","step":1}""";
        (shot.Simple, shot.Obvious, shot.ScoreWhy, shot.ScoredBy) = (4, 3, "two panels compete", "agent");
        await store.ReplaceShotsAsync(oldBook.Id, [shot], default);
        var read = (await store.ShotsAsync(oldBook.Id, default)).ShouldHaveSingleItem();
        (read.ScenarioJson, read.Simple, read.Obvious, read.ScoreWhy, read.ScoredBy, read.BaseSimple).ShouldBe(
            ("""{"job":"J1","step":1}""", (int?)4, (int?)3, "two panels compete", "agent", (int?)null));

        (await store.ScreensReposAsync(Now.AddDays(-1), default)).ShouldBe([(ReviewHost.GitHub, "acme/widgets")]);
        (await store.LatestDoneAsync("acme/widgets", 0, default))!.Id.ShouldBe(oldBook.Id);
        (await store.RecentDoneAsync(Now.AddDays(-1), 10, default)).Select(r => r.Id).ShouldBe([pr.Id], "books are not PR screens");
        (await store.ExpiredAsync(Now.AddDays(1), 10, default)).ShouldNotContain(r => r.Id == oldBook.Id, "the newer book is not done yet");
        newBook.Status = ScreensRun.Done;
        await store.SaveRunAsync(newBook, default);
        (await store.ExpiredAsync(Now.AddDays(1), 10, default)).Select(r => r.Id).ShouldContain(oldBook.Id);

        ScenarioScoreOverride Override(int? simple, string note) => new()
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", StoryId = "scenarios-j1--1", Viewport = "desktop", Simple = simple,
            Note = note, By = "dana", CreatedAt = Now, UpdatedAt = Now,
        };
        await store.SaveOverrideAsync(Override(2, "busy"), default);
        await store.SaveOverrideAsync(Override(3, "better"), default);
        (await store.OverridesAsync(ReviewHost.GitHub, "acme/widgets", default)).ShouldHaveSingleItem()
            .ShouldSatisfyAllConditions(o => (o.Simple, o.Note).ShouldBe(((int?)3, "better")));
        db.ChangeTracker.Entries<ScenarioScoreOverride>().ShouldBeEmpty();

        var assembly = db.GetService<IMigrationsAssembly>();
        var id = assembly.Migrations.Keys.Single(key => key.EndsWith("_TeamHomeScenarioBook", StringComparison.Ordinal));
        var down = assembly.CreateMigration(assembly.Migrations[id], db.Database.ProviderName!).DownOperations;
        down.OfType<DropTableOperation>().Select(o => o.Name).ShouldBe(["ScenarioScoreOverrides"]);
        down.OfType<DropColumnOperation>().Select(o => o.Name).Order(StringComparer.Ordinal).ShouldBe(
            ["BaseObvious", "BaseSimple", "Obvious", "ScenarioJson", "ScoreWhy", "ScoredBy", "Simple"]);
    }

    private static ChangeFlow Flow(int pr) => new()
    {
        Id = Guid.NewGuid(), Repo = "acme/widgets", PrNumber = pr, Title = $"change {pr}", FlowName = "feature", Layer = "repo",
        Location = ".antiphon/flows/feature.yaml", Revision = "abc123def456", DefinitionJson = "{}", Source = "rules", Reason = "hints",
        CreatedAt = Now, UpdatedAt = Now,
    };

    private static ReviewRun Run(int number, string head, ReviewRunStatus status, DateTime at) => new()
    {
        Subject = new ReviewSubject
        {
            Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = number, Title = $"PR {number}", AuthorLogin = "carol", HeadRef = $"b/{number}",
            BaseSha = $"base{number}", HeadSha = head, CreatedAt = at,
        },
        Status = status,
        Stage = ReviewStage.Review,
        StartedAt = at,
        UpdatedAt = at,
    };

    private static ScreensRun ScreensRunAt(int pr, string head, string status, DateTime at) => new()
    {
        Id = Guid.NewGuid(), Repo = "acme/widgets", PrNumber = pr, HeadSha = head, BaseSha = $"base{pr}", HeadRef = $"b/{pr}", Status = status, CreatedAt = at,
    };

    private static ScreenShot Shot(Guid run, string story, string viewport) => new()
    {
        Id = Guid.NewGuid(), RunId = run, StoryId = story, Title = "T", Name = "N", Viewport = viewport, Width = 1440, Height = 900, After = "shots/a.png",
        DiffRatio = 0.25, IsChanged = true,
    };
}
