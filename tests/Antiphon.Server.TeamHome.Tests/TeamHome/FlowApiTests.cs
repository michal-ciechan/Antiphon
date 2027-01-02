using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Tests.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #237 through the real composition, with the repo's <c>feature.yaml</c> and <c>hotfix.yaml</c> served by a scripted code host
/// at the PRs' base commit: the sweep classifies each PR and records why, a <c>flow:hotfix</c> label overrides (also when added later),
/// a docs-only change shows the architecture and UI stages skipped, a plan touching a <c>require-person</c> path waits for its approver
/// (Needs me offers Approve; others are refused) while another proceeds after a recorded review, a UI stage never blocks the merge,
/// and the strip is the same on the change page, the review run, My changes and the card. Plan iteration: a section comment, sent to
/// an agent, and the plan's revisions with their diff. No completion chain is configured, so classification uses the match hints and
/// architecture reviews are recorded by rule. The background sweep is off; the tests run it.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<FlowApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class FlowApiTests(FlowApiTests.Factory factory)
{
    private const string BaseSha = "flowbase237";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private HttpClient As(string login)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Review-Viewer", login);
        return client;
    }

    [Test]
    public async Task Changes_are_classified_with_a_reason_a_label_overrides_and_a_docs_only_change_skips_architecture_and_ui()
    {
        var repo = Repo();
        var feature = await PrAsync(repo, 23701, "Add a lease feature", "th237.alice", ["src/Lease.cs", "client/src/Lease.tsx"]);
        var hotfix = await PrAsync(repo, 23702, "Urgent: login loops", "th237.alice", ["src/Login.cs"], "hotfix");
        var docs = await PrAsync(repo, 23703, "Tidy the guide", "th237.alice", ["docs/guide.md"]);
        var labelled = await PrAsync(repo, 23704, "Add the export feature", "th237.alice", ["src/Export.cs"], "flow:hotfix");
        await SweepAsync();
        using var alice = As("th237.alice");

        var f = await ViewAsync(alice, repo, 23701);
        (f.Flow!.Flow, f.Flow.Source, f.Flow.Unsure, f.Flow.Layer).ShouldBe(("feature", FlowSources.Rules, false, FlowLayers.Repo));
        f.Flow.Reason.ShouldContain("match hints of 'feature'");
        f.Flow.Flows.Order().ShouldBe(["feature", "hotfix"]);
        f.Strip!.Stages.Select(s => s.Id).ShouldBe(["shape", "architecture", "ui", "build", "code", "merge", "staging"]);
        var h = await ViewAsync(alice, repo, 23702);
        (h.Flow!.Flow, h.Flow.Source).ShouldBe(("hotfix", FlowSources.Rules));
        h.Strip!.Stages.Select(s => s.Id).ShouldBe(["build", "code", "merge"]);

        // Docs only: no flow's hints fit, so the default flow, unsure and saying so; its architecture and UI stages are skipped.
        var d = await ViewAsync(alice, repo, 23703);
        (d.Flow!.Flow, d.Flow.Source, d.Flow.Unsure).ShouldBe(("feature", FlowSources.Default, true));
        d.Flow.Reason.ShouldContain("using the default flow 'feature'");
        (Stage(d.Strip!, "architecture").State, Stage(d.Strip!, "ui").State).ShouldBe((FlowStageStates.Skipped, FlowStageStates.Skipped));
        Stage(d.Strip!, "architecture").Detail!.ShouldContain("when:");

        // A flow:hotfix label overrides the title's hints.
        var l = await ViewAsync(alice, repo, 23704);
        (l.Flow!.Flow, l.Flow.Source).ShouldBe(("hotfix", FlowSources.Label));
        l.Flow.Reason.ShouldContain("label flow:hotfix overrides");

        // Added later, the label re-pins the change when the sweep next reads the PR.
        factory.Host.Pr(23701).Labels.Add("flow:hotfix");
        await ExpireChecksAsync(repo);
        await SweepAsync();
        var relabelled = await ViewAsync(alice, repo, 23701);
        (relabelled.Flow!.Flow, relabelled.Flow.Source, relabelled.Strip!.Stages.Count).ShouldBe(("hotfix", FlowSources.Label, 3));
        _ = (feature, hotfix, docs, labelled);

        // The flows a repo has, with the default and each stage's rules.
        var catalog = await alice.GetFromJsonAsync<FlowCatalogDto>($"/api/flows?repo={repo}&sha={BaseSha}", Json);
        (catalog!.DefaultFlow, catalog.Flows.Count, catalog.Problems.Count).ShouldBe(("feature", 2, 0));
        catalog.Flows.Single(x => x.Name == "feature").Stages.Single(s => s.Id == "architecture").RequirePerson.ShouldBe("paths **/Migrations/**");
    }

    [Test]
    public async Task A_require_person_path_waits_for_its_approver_another_proceeds_on_a_recorded_review_and_ui_never_blocks()
    {
        var repo = Repo();
        var migration = await PrAsync(repo, 23711, "Add the lease table", "th237.bob", ["src/Data/Migrations/20261212_Lease.cs", "src/Lease.cs"]);
        var plain = await PrAsync(repo, 23712, "Add lease page", "th237.bob", ["src/Lease.cs", "client/src/Lease.tsx"], status: ReviewRunStatus.Approved);
        await SweepAsync();
        using var bob = As("th237.bob");
        using var arch = As(FlowFixtures.ArchitectUser);

        // The migration waits on the named approver; the change page says so and who may approve.
        var waiting = await ViewAsync(bob, repo, 23711);
        Stage(waiting.Strip!, "architecture").ShouldSatisfyAllConditions(
            s => s.State.ShouldBe(FlowStageStates.Waiting), s => s.WaitingOn.ShouldBe("@th237.arch"));
        (waiting.Strip!.Current, waiting.Strip.WaitingOnPerson).ShouldBe(("architecture", true));
        (waiting.ArchitectureGate!.RequirePerson, waiting.ArchitectureGate.ViewerCanApprove).ShouldBe((true, false));
        waiting.ArchitectureGate.Why.ShouldContain("Migrations");

        // Needs me gives the approver an Architecture item with Approve; the author cannot approve it.
        var needs = await arch.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json);
        var item = needs!.Items.Single(i => i.Kind == NeedsMeKind.Architecture && i.Repo == $"{repo}#23711");
        (item.Source, item.Audience, item.PrimaryAction.Kind, item.PrimaryAction.Url).ShouldBe(
            ("Architecture", "me", "approve-architecture", "/api/changes/architecture"));
        using (var refused = await bob.PostAsJsonAsync("/api/changes/architecture",
                   new ArchitectureDecisionRequest(repo, 23711, null, "approved", null, null, null, null), Json))
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using (var approve = await arch.PostAsJsonAsync("/api/changes/architecture",
                   new ArchitectureDecisionRequest(repo, 23711, null, "approved", "One table is right.", null, null, null), Json))
        {
            approve.StatusCode.ShouldBe(HttpStatusCode.OK, await approve.Content.ReadAsStringAsync());
            var review = (await approve.Content.ReadFromJsonAsync<ArchitectureReviewDto>(Json))!;
            (review.Reviewer, review.Actor, review.RequirePerson).ShouldBe((ArchitectureReviewers.Person, FlowFixtures.ArchitectUser, true));
        }
        var approved = await ViewAsync(bob, repo, 23711);
        Stage(approved.Strip!, "architecture").ShouldSatisfyAllConditions(
            s => s.State.ShouldBe(FlowStageStates.Done), s => s.Detail!.ShouldContain("approved by th237.arch"));
        (await arch.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!.Items.ShouldNotContain(i => i.Repo == $"{repo}#23711");

        // No require-person path: the sweep recorded a review (by rule, no model configured) and the change proceeded.
        var proceeded = await ViewAsync(bob, repo, 23712);
        proceeded.Architecture.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            a => a.Reviewer.ShouldBe(ArchitectureReviewers.Rules), a => a.Decision.ShouldBe(ArchitectureDecisions.Approved),
            a => a.Summary!.ShouldContain("no model read the plan"));
        Stage(proceeded.Strip!, "architecture").State.ShouldBe(FlowStageStates.Done);

        // UI is advisory: a person's suggested changes are recorded and the approved change is ready to merge.
        using (var ui = await arch.PostAsJsonAsync("/api/changes/architecture",
                   new ArchitectureDecisionRequest(repo, 23712, null, "changes-requested", "Tighter spacing.", null, null, null, "ui"), Json))
            ui.StatusCode.ShouldBe(HttpStatusCode.OK, await ui.Content.ReadAsStringAsync());
        var uiStrip = (await ViewAsync(bob, repo, 23712)).Strip!;
        Stage(uiStrip, "ui").ShouldSatisfyAllConditions(s => s.State.ShouldBe(FlowStageStates.Done), s => s.Advisory.ShouldBeTrue(),
            s => s.Detail!.ShouldContain("never blocks"));
        (Stage(uiStrip, "merge").State, uiStrip.Current).ShouldBe((FlowStageStates.Current, "merge"));
        _ = (migration, plain);

        // The Team flow pane counts the author's changes per stage, the one waiting on a person apart.
        var flow = await bob.GetFromJsonAsync<TeamFlowDto>($"/api/team-flow?lens=me&repo={repo}", Json);
        flow!.Changes.ShouldBe(2);
        flow.Flows.ShouldHaveSingleItem().Stages.Single(s => s.Id == "merge").Count.ShouldBe(1);
    }

    [Test]
    public async Task The_strip_is_the_same_on_the_change_page_the_review_run_my_changes_and_the_card_and_the_card_field_overrides()
    {
        var repo = Repo();
        var cardId = await SeedCardAsync(repo, "th237.carol");
        var run = await PrAsync(repo, 23721, "Add audit log", "th237.carol", ["src/Audit.cs"]);
        await SeedLinkAsync(repo, 23721, cardId, "th237.carol");
        await SweepAsync();
        using var carol = As("th237.carol");

        var page = (await ViewAsync(carol, repo, 23721)).Strip!;
        var card = (await carol.GetFromJsonAsync<ChangeViewDto>($"/api/changes/view?card={cardId}", Json))!;
        var byRun = (await carol.GetFromJsonAsync<RunChangeDto>($"/api/review-runs/{run.Id}/change", Json))!.Strip!;
        var mine = (await carol.GetFromJsonAsync<MyChangesDto>("/api/my-changes?checks=false", Json))!.Items.Single(i => i.Repo == repo).Strip!;
        var expected = JsonSerializer.Serialize(page, Json);
        (JsonSerializer.Serialize(card.Strip, Json), JsonSerializer.Serialize(byRun, Json), JsonSerializer.Serialize(mine, Json))
            .ShouldBe((expected, expected, expected));
        (card.CardId, card.PrNumber).ShouldBe((cardId, 23721));

        // The card's flow field: the card's own flow, which the PR it built inherits.
        using var set = await carol.PutAsJsonAsync("/api/changes/flow", new SetChangeFlowRequest(cardId, null, null, "hotfix"), Json);
        set.StatusCode.ShouldBe(HttpStatusCode.OK, await set.Content.ReadAsStringAsync());
        var after = (await carol.GetFromJsonAsync<ChangeViewDto>($"/api/changes/view?card={cardId}", Json))!;
        (after.Flow!.Flow, after.Flow.Source, after.Flow.PrNumber).ShouldBe(("hotfix", FlowSources.Card, 23721));
        using var unknown = await carol.PutAsJsonAsync("/api/changes/flow", new SetChangeFlowRequest(cardId, null, null, "nope"), Json);
        unknown.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Test]
    public async Task The_flow_command_overrides_the_pick_lists_the_flows_and_a_flow_label_still_wins()
    {
        var repo = Repo();
        await PrAsync(repo, 23731, "Add the report feature", "th237.erin", ["src/Report.cs"]);
        await PrAsync(repo, 23732, "Add the chart feature", "th237.erin", ["src/Chart.cs"], "flow:feature");
        await SweepAsync();

        var command = ReviewCommand.Parse("/antiphon flow hotfix", "/antiphon").ShouldNotBeNull();
        (command.Verb, command.Steer, command.IsFlowCommand).ShouldBe((ReviewCommand.Flow, "hotfix", true));
        ReviewCommand.Parse("/antiphon flow", "/antiphon").ShouldNotBeNull().Steer.ShouldBeNull();

        await using (var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "th237.erin"))
        {
            // The port the review poller resolves for a flow comment (smaller builds step 3), registered over FlowService.
            var flows = scope.ServiceProvider.GetRequiredService<IReviewFlowCommands>();
            flows.ShouldBeOfType<FlowService>();
            (await flows.CommandAsync(ReviewHost.GitHub, repo, 23731, command.Steer, "th237.erin", CancellationToken.None)).ShouldContain("now follows `hotfix`");
            (await flows.CommandAsync(ReviewHost.GitHub, repo, 23731, null, "th237.erin", CancellationToken.None))
                .ShouldSatisfyAllConditions(r => r.ShouldContain("follows `hotfix`"), r => r.ShouldContain("`feature` (default)"));
            (await flows.CommandAsync(ReviewHost.GitHub, repo, 23731, "nope", "th237.erin", CancellationToken.None)).ShouldContain("There is no flow `nope`");
            (await flows.CommandAsync(ReviewHost.GitHub, repo, 23732, "hotfix", "th237.erin", CancellationToken.None)).ShouldContain("the label `flow:feature` wins");
        }

        using var erin = As("th237.erin");
        var commanded = await ViewAsync(erin, repo, 23731);
        (commanded.Flow!.Flow, commanded.Flow.Source).ShouldBe(("hotfix", FlowSources.Command));
        commanded.Flow.Reason.ShouldContain("/antiphon flow hotfix");
        var labelled = await ViewAsync(erin, repo, 23732);
        (labelled.Flow!.Flow, labelled.Flow.Source).ShouldBe(("feature", FlowSources.Label));
    }

    [Test]
    public async Task Section_comments_are_sent_to_an_agent_and_each_revision_of_the_plan_has_a_visible_diff()
    {
        var root = Path.Combine(Path.GetTempPath(), $"th237-plan-{Guid.NewGuid():N}");
        const string file = "docs/superpowers/plans/2026-12-12-lease.md";
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "docs", "superpowers", "plans"));
            await File.WriteAllTextAsync(Path.Combine(root, file), "# Lease plan\n\n## Data\n\nTwo tables: leases and holders.\n");
            Git(root, "init", "-q", "-b", "main");
            Git(root, "add", ".");
            Git(root, "-c", "user.name=t", "-c", "user.email=t@example.test", "commit", "-q", "-m", "plan v1");
            var v1 = Git(root, "rev-parse", "HEAD").Trim();
            using var dana = As("th237.dana");
            var query = $"path={Uri.EscapeDataString(root)}&file={Uri.EscapeDataString(file)}";

            using (var add = await dana.PostAsJsonAsync("/api/plan-reviews/comments",
                       new AddPlanCommentRequest(root, file, "Data", "One table is enough: holders are a column.", null), Json))
            {
                add.StatusCode.ShouldBe(HttpStatusCode.OK, await add.Content.ReadAsStringAsync());
                var comment = (await add.Content.ReadFromJsonAsync<PlanCommentDto>(Json))!;
                (comment.Section, comment.Revision, comment.State, comment.Author).ShouldBe(("Data", v1, PlanComment.Open, "th237.dana"));
            }

            using (var send = await dana.PostAsJsonAsync("/api/plan-reviews/send", new SendPlanCommentsRequest(root, file, "Keep it short."), Json))
            {
                send.StatusCode.ShouldBe(HttpStatusCode.Created, await send.Content.ReadAsStringAsync());
                var sent = (await send.Content.ReadFromJsonAsync<SendPlanCommentsResultDto>(Json))!;
                sent.Comments.ShouldBe(1);
                await using var scope = factory.Services.CreateAsyncScope();
                var task = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentTasks.AsNoTracking().SingleAsync(t => t.Id == sent.TaskId);
                (task.Role, task.OwnerLogin).ShouldBe((AgentTaskRole.Plan, "th237.dana"));
                task.Goal.ShouldContain("## Data");
                task.Goal.ShouldContain("One table is enough");
            }
            (await dana.GetFromJsonAsync<List<PlanCommentDto>>($"/api/plan-reviews/comments?{query}", Json))!.ShouldHaveSingleItem()
                .State.ShouldBe(PlanComment.Sent);
            using (var empty = await dana.PostAsJsonAsync("/api/plan-reviews/send", new SendPlanCommentsRequest(root, file, null), Json))
                empty.StatusCode.ShouldBe(HttpStatusCode.Conflict);

            // The agent's commit is the next revision; the diff between the two shows the section's change.
            await File.WriteAllTextAsync(Path.Combine(root, file), "# Lease plan\n\n## Data\n\nOne table: leases, with a holder column.\n");
            Git(root, "-c", "user.name=agent", "-c", "user.email=a@example.test", "commit", "-q", "-am", "docs: revise per review comments");
            var v2 = Git(root, "rev-parse", "HEAD").Trim();
            var revisions = await dana.GetFromJsonAsync<List<PlanRevisionDto>>($"/api/plans/revisions?{query}", Json);
            revisions!.Select(r => r.Sha).ShouldBe([v2, v1]);
            revisions[0].Subject.ShouldBe("docs: revise per review comments");
            var diff = await dana.GetFromJsonAsync<PlanDiffDto>($"/api/plans/diff?{query}&from={v1}&to={v2}", Json);
            diff!.Diff.ShouldContain("-Two tables: leases and holders.");
            diff.Diff.ShouldContain("+One table: leases, with a holder column.");
        }
        finally
        {
            await DeleteAfterDispatchAsync(root);
        }
    }

    /// <summary>
    /// The sent comments queue a plan task, and the delegation dispatcher may be taking the repository's <c>landing.lock</c> for it
    /// while the test ends (it then fails: the fixture has no remote). The lock is held for the dispatch attempt only, so the
    /// delete waits out a held file for up to ten seconds.
    /// </summary>
    private static async Task DeleteAfterDispatchAsync(string root)
    {
        for (var attempt = 1; Directory.Exists(root); attempt++)
        {
            try
            {
                ReadOnlyDirectory.Delete(root);
            }
            catch (IOException) when (attempt < 100)
            {
                await Task.Delay(100);
            }
        }
    }

    [Test]
    public async Task C2941_the_sweep_writes_a_change_only_when_it_moved()
    {
        var repo = Repo();
        var review = await PrAsync(repo, 23731, "Add a lease feature", "th237.alice", ["src/Lease.cs"]);
        async Task<ChangeFlow> RowAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ChangeFlow>().AsNoTracking()
                .SingleAsync(f => f.Repo == repo && f.PrNumber == 23731);
        }

        await SweepAsync();
        await SweepAsync();
        var settled = await RowAsync();
        await SweepAsync();
        (await RowAsync()).UpdatedAt.ShouldBe(settled.UpdatedAt, "nothing moved, so nothing was written");

        await ExpireChecksAsync(repo);
        await SweepAsync();
        var reread = await RowAsync();
        reread.CheckedAt.ShouldNotBeNull().ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(-1), "the time of the new read is kept");

        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.Where(r => r.Id == review.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.Merged));
        await SweepAsync();
        var merged = await RowAsync();
        (merged.Active, merged.UpdatedAt > reread.UpdatedAt).ShouldBe((false, true), "the merge is written at the next pass");
    }

    private static string Repo() => $"acme/th237-{Guid.NewGuid().ToString("N")[..8]}";

    private static FlowStageDto Stage(FlowStripDto strip, string id) => strip.Stages.Single(s => s.Id == id);

    private static async Task<ChangeViewDto> ViewAsync(HttpClient client, string repo, int pr)
    {
        using var response = await client.GetAsync($"/api/changes/view?repo={repo}&pr={pr}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ChangeViewDto>(Json))!;
    }

    private async Task SweepAsync()
    {
        await using var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), FlowHostedService.Actor);
        await scope.ServiceProvider.GetRequiredService<FlowService>().SweepAsync(CancellationToken.None);
    }

    private async Task ExpireChecksAsync(string repo)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ChangeFlow>().Where(f => f.Repo == repo)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.CheckedAt, DateTime.UtcNow.AddHours(-1)));
    }

    /// <summary>A PR on the scripted host (its files, labels) and its review run, both at <see cref="BaseSha"/>.</summary>
    private async Task<ReviewRun> PrAsync(string repo, int number, string title, string author, string[] paths, string? label = null,
        ReviewRunStatus status = ReviewRunStatus.Running)
    {
        var pr = factory.Host.Open(number, title, author, BaseSha, $"head{number:D8}",
            paths.Select(p => new CodeHostChangedFile(p, CodeHostFileStatus.Modified, 10, 2)).ToList(), "");
        pr.Description = "";
        if (label is not null)
            pr.Labels.Add(label);
        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Subject = new ReviewSubject
            {
                Host = ReviewHost.GitHub, Repo = repo, PrNumber = number, Title = title, Url = $"https://github.com/{repo}/pull/{number}",
                AuthorLogin = author, OpenedByLogin = author, BaseRef = "main", HeadRef = $"fix/pr-{number}", BaseSha = BaseSha,
                HeadSha = $"head{number:D8}", CreatedAt = now,
            },
            Status = status,
            Stage = status == ReviewRunStatus.Approved ? ReviewStage.Approval : ReviewStage.Review,
            Round = 1,
            StartedAt = now,
            UpdatedAt = now,
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    private async Task<Guid> SeedCardAsync(string repo, string owner)
    {
        var now = DateTime.UtcNow;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var project = new Project { Id = Guid.NewGuid(), Name = $"th237-{Guid.NewGuid():N}", GitRepositoryUrl = $"https://github.com/{repo}.git", CreatedAt = now, UpdatedAt = now };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = $"th237 {Guid.NewGuid():N}", MaxConcurrentSessions = 1, CreatedAt = now, UpdatedAt = now };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "in-progress", Name = "In progress", ColumnOrder = 0, CardStatus = CardStatus.InProgress,
            CreatedAt = now, UpdatedAt = now,
        };
        var card = new Card
        {
            Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = $"TH237-{Random.Shared.Next(1000, 9999)}", Title = "Audit log",
            Description = "Record who changed what.", Status = CardStatus.InProgress, OwnerLogin = owner, CreatedAt = now, UpdatedAt = now,
        };
        db.AddRange(project, board, column, card);
        await db.SaveChangesAsync();
        return card.Id;
    }

    private async Task SeedLinkAsync(string repo, int number, Guid cardId, string owner)
    {
        var now = DateTime.UtcNow;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Set<ChangeLink>().Add(new ChangeLink
        {
            Id = Guid.NewGuid(), Repo = repo, PrNumber = number, HeadRef = $"fix/pr-{number}", CardId = cardId, OwnerLogin = owner,
            Source = ChangeLink.SourceOpened, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    private static string Git(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.ShouldBe(0, $"git {string.Join(' ', args)}: {error}");
        return output;
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        public ScriptedCodeHost Host { get; } = CreateHost();

        private static ScriptedCodeHost CreateHost()
        {
            var host = new ScriptedCodeHost();
            host.Capabilities = host.Capabilities with { CanReadFiles = true };
            host.FileContents[(BaseSha, ".antiphon/flows/feature.yaml")] = FlowFixtures.Feature;
            host.FileContents[(BaseSha, ".antiphon/flows/hotfix.yaml")] = FlowFixtures.Hotfix;
            // A card without a PR reads the flows at the default branch's tip.
            host.TemplateEvidence = (_, kind, _) => kind == CodeHostTemplateEvidence.DefaultBranch ? new[] { "main" } : null;
            host.RepositoryBranch = (_, _) => new CodeHostBranchState(BaseSha, BaseSha, 0, 0);
            return host;
        }

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = null;
            });
            services.PostConfigure<TeamHomeSettings>(s =>
            {
                s.Flows.ClassifierChain = "";
                s.Flows.ArchitectureChain = "";
                s.Flows.CacheMinutes = 0;
            });
            // Flow files and PRs come from the scripted host, never GitHub.
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)
                         && (d.ImplementationType == typeof(FlowHostedService) || d.ImplementationType == typeof(ChangeAutoFixHostedService))).ToList())
                services.Remove(hosted);
        }
    }
}
