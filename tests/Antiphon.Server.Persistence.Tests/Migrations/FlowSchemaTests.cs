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
/// GitHub #237: the flow tables (ChangeFlows, one row per PR and one per card without a PR; ArchitectureReviews; PlanComments) are
/// applied, and <see cref="FlowStore"/> keeps one row per change when two passes insert it, finds unclassified runs, reads a run's state
/// (open findings, who an open gate waits on), prefers a person's approved plan to an agent's, marks plan comments sent and resolves
/// effective team members. <c>Down</c> is read, not run.
/// </summary>
[Category("Integration")]
public sealed class FlowSchemaTests
{
    private static readonly DateTime Now = DateTime.Parse("2026-12-12T10:00:00Z").ToUniversalTime();

    [Test]
    public async Task Flow_schema_round_trips_flows_runs_architecture_reviews_plan_comments_and_teams()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_TeamHomeFlows", StringComparison.Ordinal));

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || udt_name || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name IN ('ChangeFlows', 'ArchitectureReviews', 'PlanComments')
            """).ToListAsync();
        columns.ShouldContain("ChangeFlows:PrNumber:int4:YES");
        columns.ShouldContain("ChangeFlows:CardId:uuid:YES");
        columns.ShouldContain("ChangeFlows:DefinitionJson:text:NO");
        columns.ShouldContain("ChangeFlows:WaitingOnPerson:bool:NO");
        columns.ShouldContain("ArchitectureReviews:PlanContent:text:YES");
        columns.ShouldContain("PlanComments:State:varchar:NO");

        var store = new FlowStore(db);

        // One row per PR: a second pass inserting the same PR gets the row that won.
        var first = await store.SaveAsync(Flow("acme/widgets", 7, null, "feature"), default);
        var raced = await store.SaveAsync(Flow("acme/widgets", 7, null, "hotfix"), default);
        (raced.Id, raced.FlowName).ShouldBe((first.Id, "feature"));
        // A card without a PR has its own row; the PR the card built may name the card too.
        var cardId = Guid.NewGuid();
        await store.SaveAsync(Flow("acme/widgets", null, cardId, "feature"), default);
        var built = await store.SaveAsync(Flow("acme/widgets", 8, cardId, "feature"), default);
        (await store.ForCardAsync(cardId, default))!.PrNumber.ShouldBeNull();
        (await store.ForPrAsync("acme/widgets", 8, default))!.Id.ShouldBe(built.Id);

        // An update saves the whole row and leaves nothing tracked.
        first.CurrentStage = "code";
        first.WaitingOnPerson = true;
        await store.SaveAsync(first, default);
        (await store.ForPrAsync("acme/widgets", 7, default))!.ShouldSatisfyAllConditions(
            f => f.CurrentStage.ShouldBe("code"), f => f.WaitingOnPerson.ShouldBeTrue());
        db.ChangeTracker.Entries<ChangeFlow>().ShouldBeEmpty();
        (await store.ActiveAsync(10, default)).Count.ShouldBe(3);

        // Runs: PR 9 has no flow (a candidate); PR 7 has one. The run state counts open findings and names the gate's assignee.
        var classified = Run("acme/widgets", 7, ReviewRunStatus.AtGate, Now.AddHours(-1));
        var candidate = Run("acme/widgets", 9, ReviewRunStatus.Running, Now.AddMinutes(-30));
        var merged = Run("acme/widgets", 10, ReviewRunStatus.Merged, Now.AddMinutes(-20));
        classified.Findings.Add(Finding("F1", ReviewFindingStatus.Open));
        classified.Findings.Add(Finding("F2", ReviewFindingStatus.Fixed));
        db.ReviewRuns.AddRange(classified, candidate, merged);
        await db.SaveChangesAsync();
        db.Set<ReviewGate>().Add(new ReviewGate
        {
            Id = Guid.NewGuid(), RunId = classified.Id, Kind = ReviewGateKind.ApprovalGate, Iteration = 1, Status = ReviewQueueItemStatus.Assigned,
            AssigneeLogin = "bob", OpenedAt = Now,
        });
        await db.SaveChangesAsync();
        (await store.UnclassifiedRunsAsync(Now.AddDays(-1), 10, default)).Select(r => r.PrNumber).ShouldBe([9]);
        var state = (await store.RunStateAsync("acme/widgets", 7, default))!;
        (state.RunId, state.Status, state.OpenFindings, state.GateWaitingOn).ShouldBe((classified.Id, ReviewRunStatus.AtGate, 1, "@bob"));
        (await store.RunPrAsync(candidate.Id, default)).ShouldBe(("acme/widgets", 9));

        // Architecture reviews: the PR's card's person approval is the approved plan, ahead of a newer agent review.
        await store.AddArchitectureAsync(Review(null, cardId, "person", "approved", "v1 plan", Now.AddHours(-2)), default);
        await store.AddArchitectureAsync(Review(8, null, "agent", "approved", "agent read", Now.AddHours(-1)), default);
        await store.AddArchitectureAsync(Review(8, null, "person", "changes-requested", "no", Now), default);
        (await store.ArchitectureAsync("acme/widgets", 8, cardId, default)).Count.ShouldBe(3);
        (await store.ArchitectureAsync("", null, cardId, default)).ShouldHaveSingleItem();
        var plan = (await store.ApprovedPlanAsync("acme/widgets", 8, default))!;
        (plan.Reviewer, plan.PlanContent).ShouldBe(("person", "v1 plan"));

        // Plan comments, in order, then sent to an agent task.
        var comment = new PlanComment
        {
            Id = Guid.NewGuid(), Root = "C:/repo", File = "docs/superpowers/plans/x.md", Section = "Data", Body = "Use one table.", Author = "dana",
            CreatedAt = Now, UpdatedAt = Now,
        };
        await store.AddPlanCommentAsync(comment, default);
        var task = Guid.NewGuid();
        await store.MarkPlanCommentsSentAsync([comment.Id], task, Now.AddMinutes(1), default);
        (await store.PlanCommentsAsync("C:/repo", "docs/superpowers/plans/x.md", default)).ShouldHaveSingleItem()
            .ShouldSatisfyAllConditions(c => c.State.ShouldBe(PlanComment.Sent), c => c.TaskId.ShouldBe(task));

        // Team members: synced or included count, excluded do not; a slug finds its org's team.
        db.Set<Team>().Add(new Team { Id = Guid.NewGuid(), Key = "acme/platform", Name = "Platform", Source = Team.SourceGitHub, CreatedAt = Now });
        db.Set<TeamMembership>().AddRange(
            new TeamMembership { Id = Guid.NewGuid(), TeamKey = "acme/platform", Login = "dana", Synced = true },
            new TeamMembership { Id = Guid.NewGuid(), TeamKey = "acme/platform", Login = "erin", Synced = true, Override = TeamMembership.OverrideExclude },
            new TeamMembership { Id = Guid.NewGuid(), TeamKey = "acme/platform", Login = "frank", Override = TeamMembership.OverrideInclude });
        await db.SaveChangesAsync();
        (await store.TeamMembersAsync(["platform"], default)).Order().ShouldBe(["dana", "frank"]);
        (await store.TeamKeysAsync(default)).ShouldContain("acme/platform");

        var assembly = db.GetService<IMigrationsAssembly>();
        var id = assembly.Migrations.Keys.Single(key => key.EndsWith("_TeamHomeFlows", StringComparison.Ordinal));
        var down = assembly.CreateMigration(assembly.Migrations[id], db.Database.ProviderName!).DownOperations;
        down.OfType<DropTableOperation>().Select(o => o.Name).Order().ShouldBe(["ArchitectureReviews", "ChangeFlows", "PlanComments"]);
    }

    private static ChangeFlow Flow(string repo, int? pr, Guid? card, string flow) => new()
    {
        Id = Guid.NewGuid(), Repo = repo, PrNumber = pr, CardId = card, Title = $"change {pr}", FlowName = flow, Layer = "repo",
        Location = ".antiphon/flows/" + flow + ".yaml", Revision = "abc123def456", DefinitionJson = "{}", Source = "rules", Reason = "hints",
        CreatedAt = Now, UpdatedAt = Now,
    };

    private static ArchitectureReview Review(int? pr, Guid? card, string reviewer, string decision, string content, DateTime at) => new()
    {
        Id = Guid.NewGuid(), Repo = pr is null ? "" : "acme/widgets", PrNumber = pr, CardId = card, StageId = "architecture", Reviewer = reviewer,
        Actor = reviewer == "person" ? "arch" : "agent", Decision = decision, Reason = "r", PlanPath = "docs/superpowers/plans/x.md",
        PlanRevision = "1111111", PlanContent = content, CreatedAt = at,
    };

    private static ReviewRun Run(string repo, int number, ReviewRunStatus status, DateTime at) => new()
    {
        Subject = new ReviewSubject
        {
            Host = ReviewHost.GitHub, Repo = repo, PrNumber = number, Title = $"PR {number}", AuthorLogin = "carol", HeadRef = $"b/{number}", CreatedAt = at,
        },
        Status = status,
        Stage = ReviewStage.Review,
        StartedAt = at,
        UpdatedAt = at,
    };

    private static ReviewFinding Finding(string key, ReviewFindingStatus status) => new()
    {
        Id = Guid.NewGuid(), Key = key, Severity = ReviewSeverity.Major, FilePath = "src/a.cs", Anchor = "a", Title = key, Body = "b", Status = status,
        RoundRaised = 1, CreatedAt = Now, UpdatedAt = Now,
    };
}
