using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// GitHub #276: <see cref="ReviewCostReportStore"/> against PostgreSQL. It reads the runs started in the window (dry runs, eval runs,
/// other repositories and ungranted repositories left out), each iteration's summed node cost and limit outcome, each finding's last Fixed
/// time, people's responses (not bots'), one run by id, and the effective team memberships.
/// </summary>
[Category("Integration")]
public sealed class ReviewCostReportStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C276_reads_the_windows_runs_with_round_costs_fixes_responses_and_memberships()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var main = Run("Acme/Widgets", "github|1", Now.AddDays(-2), 0.75m);
        var old = Run("Acme/Widgets", "github|1", Now.AddDays(-40), 9m);
        var dry = Run("Acme/Widgets", "github|1", Now.AddDays(-1), 1m);
        dry.DryRun = true;
        var eval = Run("Acme/Widgets", "github|1", Now.AddDays(-1), 1m);
        eval.EvalId = "eval-1";
        var other = Run("Acme/Other", "github|2", Now.AddDays(-1), 0.5m);
        db.ReviewRuns.AddRange(main, old, dry, eval, other);
        db.ReviewIterations.AddRange(
            new ReviewIteration { Id = Guid.NewGuid(), RunId = main.Id, Iteration = 1, Round = 1, Trigger = "opened", StartedAt = main.StartedAt },
            new ReviewIteration { Id = Guid.NewGuid(), RunId = main.Id, Iteration = 2, Round = 2, Trigger = "push", StartedAt = main.StartedAt.AddMinutes(5) });
        db.ReviewNodeExecutions.AddRange(
            Node(main.Id, 1, "review", 0.40m, null), Node(main.Id, 1, "review", 0.10m, null, item: "security"),
            Node(main.Id, 2, "route", 0.25m, "bot-round-limit"));
        var fixedFinding = Finding(main.Id, "F1", ReviewFindingStatus.Fixed, main.StartedAt.AddMinutes(1));
        fixedFinding.Events.Add(Event(ReviewFindingAction.Fixed, "antiphon[bot]", main.StartedAt.AddMinutes(4)));
        fixedFinding.Events.Add(Event(ReviewFindingAction.Fixed, "antiphon[bot]", main.StartedAt.AddMinutes(6)));
        fixedFinding.Events.Add(Event(ReviewFindingAction.Reply, "dana", main.StartedAt.AddMinutes(2)));
        var claimed = Finding(main.Id, "F2", ReviewFindingStatus.Fixed, main.StartedAt.AddMinutes(1));
        var open = Finding(main.Id, "F3", ReviewFindingStatus.Open, main.StartedAt.AddMinutes(1));
        open.Events.Add(Event(ReviewFindingAction.Fixed, "dana", main.StartedAt.AddMinutes(3)));
        open.Events.Add(Event(ReviewFindingAction.Reply, "coderabbitai[bot]", main.StartedAt.AddMinutes(3)));
        db.ReviewFindings.AddRange(fixedFinding, claimed, open);
        db.Set<TeamMembership>().AddRange(
            Member("web", "dana", synced: true, null), Member("payments-core", "dana", synced: false, TeamMembership.OverrideInclude),
            Member("web", "ellis", synced: true, TeamMembership.OverrideExclude), Member("ops", "finn", synced: false, null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewCostReportStore(db);
        var window = new ReviewCostQuery(Now.AddDays(-30), Now, null, null, 100, "bot-round-limit");

        var data = await store.LoadAsync(ReviewRunScope.Instance, window, CancellationToken.None);
        data.Runs.Select(r => r.RunId).ShouldBe([other.Id, main.Id], "newest first; old, dry and eval runs left out");
        var row = data.Runs.Single(r => r.RunId == main.Id);
        (row.Repo, row.PrNumber, row.AuthorLogin, row.CostUsd).ShouldBe(("Acme/Widgets", 12, "dana", 0.75m));
        row.OwnerTeams.ShouldBe(["payments-core"]);
        data.Iterations.Where(i => i.RunId == main.Id).OrderBy(i => i.Iteration).Select(i => (i.Iteration, i.Trigger)).ShouldBe([(1, "opened"), (2, "push")]);
        data.Nodes.Where(n => n.RunId == main.Id).OrderBy(n => n.Iteration).Select(n => (n.Iteration, n.CostUsd, n.HitLimit))
            .ShouldBe([(1, 0.50m, false), (2, 0.25m, true)]);
        data.Findings.Where(f => f.RunId == main.Id).OrderBy(f => f.FixedAt ?? DateTime.MaxValue).Select(f => f.FixedAt).ShouldBe(
            [main.StartedAt.AddMinutes(6), claimed.UpdatedAt, null], "the last Fixed event, else the update time; an open finding has none");
        data.HumanEvents.Select(e => e.At).Order().ShouldBe([main.StartedAt.AddMinutes(2), main.StartedAt.AddMinutes(3)]);
        data.Truncated.ShouldBeFalse();

        (await store.LoadAsync(ReviewRunScope.Instance, window with { Repo = "acme/widgets" }, CancellationToken.None)).Runs.Single().RunId.ShouldBe(main.Id);
        (await store.LoadAsync(new ReviewRunScope(["github|2"]), window, CancellationToken.None)).Runs.Single().RunId.ShouldBe(other.Id);
        var capped = await store.LoadAsync(ReviewRunScope.Instance, window with { MaxRuns = 1 }, CancellationToken.None);
        (capped.Runs.Single().RunId, capped.Truncated).ShouldBe((other.Id, true));
        var one = await store.LoadAsync(ReviewRunScope.Instance, window with { RunId = old.Id }, CancellationToken.None);
        one.Runs.Single().RunId.ShouldBe(old.Id, "a run by id, whatever its start");
        (await store.LoadAsync(ReviewRunScope.Instance, window with { RunId = dry.Id }, CancellationToken.None)).Runs.ShouldBeEmpty();

        (await store.TeamMembersAsync(CancellationToken.None)).Select(m => (m.TeamKey, m.Login)).ShouldBe(
            [("payments-core", "dana"), ("web", "dana")], "a manual include, or synced with no exclude");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    /// <summary>
    /// GitHub #357: a run from before #214 stored a cost without its reviewer fan-out calls; the report counts its node executions' sum
    /// instead (what the run page's actual cost sums), so its rounds add up to the run. A run whose stored cost is larger (a fix-check
    /// call outside every node) keeps it.
    /// </summary>
    [Test]
    public async Task C357_a_run_costs_its_node_sum_when_the_stored_cost_left_out_the_reviewer_calls()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var before214 = Run("Acme/Widgets", "github|1", Now.AddDays(-3), 0.35m);
        var withFixCheck = Run("Acme/Widgets", "github|1", Now.AddDays(-2), 1.10m);
        db.ReviewRuns.AddRange(before214, withFixCheck);
        db.ReviewNodeExecutions.AddRange(
            Node(before214.Id, 1, "categorise", 0.35m, null), Node(before214.Id, 1, "review", 4.00m, null, item: "security"),
            Node(before214.Id, 2, "review", 2.18m, null, item: "tests"),
            Node(withFixCheck.Id, 1, "review", 1.00m, null, item: "security"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var data = await new ReviewCostReportStore(db).LoadAsync(ReviewRunScope.Instance,
            new ReviewCostQuery(Now.AddDays(-30), Now, null, null, 100, "bot-round-limit"), CancellationToken.None);
        data.Runs.Single(r => r.RunId == before214.Id).CostUsd.ShouldBe(6.53m, "the node sum, not the stored 0.35");
        data.Nodes.Where(n => n.RunId == before214.Id).Sum(n => n.CostUsd).ShouldBe(6.53m, "the rounds add up to the run");
        data.Runs.Single(r => r.RunId == withFixCheck.Id).CostUsd.ShouldBe(1.10m, "a larger stored cost is kept");
    }

    private static ReviewRun Run(string repo, string key, DateTime startedAt, decimal cost) => new()
    {
        Id = Guid.NewGuid(),
        Subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = repo, ProviderRepositoryKey = key, PrNumber = 12, Title = "Change",
            AuthorLogin = "dana", OwnerTeams = ["payments-core"], CreatedAt = startedAt,
        },
        StartedAt = startedAt,
        UpdatedAt = startedAt,
        CostUsd = cost,
    };

    private static ReviewNodeExecution Node(Guid runId, int iteration, string node, decimal cost, string? outcome, string? item = null) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = node, Iteration = iteration, Kind = ReviewNodeKind.Code, Status = ReviewNodeStatus.Succeeded,
        CostUsd = cost, Outcome = outcome, ItemKey = item,
    };

    private static ReviewFinding Finding(Guid runId, string key, ReviewFindingStatus status, DateTime at) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, Key = key, Status = status, FilePath = "src/A.cs", Title = key, CreatedAt = at, UpdatedAt = at.AddMinutes(20),
    };

    private static ReviewFindingEvent Event(ReviewFindingAction action, string actor, DateTime at) => new()
    {
        Id = Guid.NewGuid(), Action = action, ActorLogin = actor, CreatedAt = at,
    };

    private static TeamMembership Member(string team, string login, bool synced, string? @override) => new()
    {
        Id = Guid.NewGuid(), TeamKey = team, Login = login, Synced = synced, Override = @override, CreatedAt = Now, UpdatedAt = Now,
    };
}
