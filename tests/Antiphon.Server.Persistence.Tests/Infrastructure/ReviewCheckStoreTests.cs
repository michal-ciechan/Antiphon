using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// GitHub #213: <see cref="ReviewCheckStore"/>, the check page's recent-runs reads, against PostgreSQL. <c>OutputJson</c> is jsonb, so
/// the select outputs that name a check are matched by jsonb containment (a string match became <c>jsonb LIKE jsonb</c>, which
/// PostgreSQL rejects); the reads keep their filters: top-level outputs only, the window, the viewer's repositories, newest first.
/// GitHub #366: live runs and eval or dry runs are read apart.
/// </summary>
[Category("Integration")]
public sealed class ReviewCheckStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private const string Selection = """{"candidates":[{"id":"SEED-0001"}]}""";

    [Test]
    public async Task Outputs_containing_match_select_outputs_that_name_the_check_by_jsonb_containment_within_scope_and_window()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var mine = Seed(db, "org/mine", "101");
        var theirs = Seed(db, "org/theirs", "202");
        var selected = Node(mine, 1, Now.AddHours(-1), Select(("SEED-0002", false), ("SEED-0001", true)));
        var newer = Node(theirs, 1, Now, Select(("SEED-0001", false)));
        db.ReviewNodeExecutions.AddRange(selected, newer,
            Node(mine, 2, Now, Select(("SEED-0002", true))),
            Node(mine, 3, Now, """{"checks":[{"id":"SEED-0001","status":"pass"}]}"""),
            Node(mine, 4, Now, Select(("SEED-0001", true)), itemKey: "correctness"),
            Node(mine, 5, Now.AddDays(-100), Select(("SEED-0001", true))),
            Node(mine, 6, Now, null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewCheckStore(db);
        var since = Now.AddDays(-90);

        var all = await store.OutputsContainingAsync(ReviewRunScope.Instance, Selection, since, 10, ReviewCheckRunKinds.Live, default);
        all.Select(r => (r.RunId, r.Sequence)).ShouldBe([(theirs.Id, 1), (mine.Id, 1)]);
        all[1].OutputJson.ShouldContain("SEED-0001");
        all[1].At.ShouldBe(selected.StartedAt);
        (await store.OutputsContainingAsync(ReviewRunScope.Instance, Selection, since, 1, ReviewCheckRunKinds.Live, default)).Single().RunId.ShouldBe(theirs.Id);
        var scoped = await store.OutputsContainingAsync(new ReviewRunScope(["101"]), Selection, since, 10, ReviewCheckRunKinds.Live, default);
        scoped.Single().RunId.ShouldBe(mine.Id);
        (await store.OutputsContainingAsync(ReviewRunScope.Instance, """{"candidates":[{"id":"SEED-0009"}]}""", since, 10, ReviewCheckRunKinds.Live, default))
            .ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task Findings_read_the_checks_findings_in_scope_and_window_newest_first()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var mine = Seed(db, "org/mine", "101");
        var theirs = Seed(db, "org/theirs", "202");
        db.ReviewFindings.AddRange(Finding(mine, "F1", "SEED-0001", Now.AddHours(-1)), Finding(theirs, "F1", "SEED-0001", Now),
            Finding(mine, "F2", "SEED-0002", Now), Finding(mine, "F3", "SEED-0001", Now.AddDays(-100)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewCheckStore(db);
        var since = Now.AddDays(-90);

        (await store.FindingsAsync(ReviewRunScope.Instance, "SEED-0001", since, 10, ReviewCheckRunKinds.Live, default)).Select(f => f.RunId).ShouldBe([theirs.Id, mine.Id]);
        (await store.FindingsAsync(new ReviewRunScope(["101"]), "SEED-0001", since, 10, ReviewCheckRunKinds.Live, default)).Single().Key.ShouldBe("F1");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task Live_runs_and_eval_or_dry_runs_are_read_apart()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var live = Seed(db, "org/mine", "101");
        var dry = Seed(db, "org/mine", "101");
        dry.DryRun = true;
        var eval = Seed(db, "org/mine", "101");
        eval.EvalId = "ab-366";
        foreach (var run in new[] { live, dry, eval })
        {
            db.ReviewNodeExecutions.Add(Node(run, 1, run == live ? Now.AddHours(-2) : Now, Select(("SEED-0001", true))));
            db.ReviewFindings.Add(Finding(run, "F1", "SEED-0001", run == live ? Now.AddHours(-2) : Now));
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewCheckStore(db);
        var since = Now.AddDays(-90);

        (await store.OutputsContainingAsync(ReviewRunScope.Instance, Selection, since, 10, ReviewCheckRunKinds.Live, default))
            .Select(r => r.RunId).ShouldBe([live.Id]);
        (await store.OutputsContainingAsync(ReviewRunScope.Instance, Selection, since, 10, ReviewCheckRunKinds.EvalOrDry, default))
            .Select(r => r.RunId).ShouldBe([dry.Id, eval.Id], ignoreOrder: true);
        (await store.FindingsAsync(ReviewRunScope.Instance, "SEED-0001", since, 10, ReviewCheckRunKinds.Live, default))
            .Select(f => f.RunId).ShouldBe([live.Id]);
        (await store.FindingsAsync(new ReviewRunScope(["101"]), "SEED-0001", since, 10, ReviewCheckRunKinds.EvalOrDry, default))
            .Select(f => f.RunId).ShouldBe([dry.Id, eval.Id], ignoreOrder: true);
        (await store.FindingsAsync(new ReviewRunScope(["202"]), "SEED-0001", since, 10, ReviewCheckRunKinds.EvalOrDry, default)).ShouldBeEmpty();
    }

    /// <summary>A select step's output, camel-cased as the walk stores it.</summary>
    private static string Select(params (string Id, bool Selected)[] candidates) =>
        "{\"sources\":\"seed\",\"problems\":[],\"candidates\":["
        + string.Join(",", candidates.Select(c =>
            $"{{\"id\":\"{c.Id}\",\"title\":\"t\",\"category\":\"c\",\"severity\":\"Major\",\"probability\":0.9,\"selected\":{(c.Selected ? "true" : "false")},\"reason\":\"r\"}}"))
        + "]}";

    private static ReviewRun Seed(AppDbContext db, string repo, string repositoryKey)
    {
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, repo, 1);
        subject.ProviderRepositoryKey = repositoryKey;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Closed, Stage = ReviewStage.Done,
            StartedAt = Now, UpdatedAt = Now, GitHubPrNumber = 1,
        };
        run.Iterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Trigger = "opened", StartedAt = Now });
        db.ReviewRuns.Add(run);
        return run;
    }

    private static ReviewNodeExecution Node(ReviewRun run, int sequence, DateTime startedAt, string? output, string? itemKey = null) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, NodeId = "select", Iteration = 1, Sequence = sequence, Kind = ReviewNodeKind.Decision,
        Status = ReviewNodeStatus.Succeeded, OutputJson = output, StartedAt = startedAt, ItemKey = itemKey,
    };

    private static ReviewFinding Finding(ReviewRun run, string key, string checkId, DateTime createdAt) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Key = key, CheckId = checkId, Title = "t", Body = "b", FilePath = "a.cs", LineStart = 4,
        Anchor = "a", Status = ReviewFindingStatus.Open, CreatedAt = createdAt, UpdatedAt = createdAt,
    };
}
