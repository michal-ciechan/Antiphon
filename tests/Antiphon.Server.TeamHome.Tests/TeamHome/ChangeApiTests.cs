using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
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
/// GitHub #236 through the real composition: a PR whose head branch an agent task built is linked to that task (both ways), the run
/// list's <c>author=me</c> keeps the viewer's PRs, My changes lists the PRs a person authored and the ones their agents built, Needs me
/// offers "Send agent to fix", and sending it resumes the building agent with the findings as its brief and records who started it.
/// The repo rule starts a fix on a new blocker by itself and records why. The background link and auto-fix pass is off in this host
/// (the tests call it), so nothing races them. Each test uses its own repository and logins.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ClassDataSource<ChangeApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ChangeApiTests(ChangeApiTests.Factory factory)
{
    private const string AutoFixRepo = "acme/th236-autofix";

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
    public async Task An_agent_built_PR_is_linked_both_ways_listed_in_my_changes_and_sent_back_to_its_agent_to_fix()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var repo = $"acme/th236-{suffix}";
        var branch = $"antiphon/th236-{suffix}";
        var prior = await SeedBuildingTaskAsync(branch, "th236.alice");
        // carol opened the PR from alice's agent branch; alice authored another PR herself; bob authored a third.
        var built = await SeedRunAsync(repo, 236, branch, "th236.carol", ReviewRunStatus.AwaitingFixes, ReviewSeverity.Blocker, ReviewSeverity.Minor);
        var authored = await SeedRunAsync(repo, 237, $"feature/{suffix}", "th236.alice", ReviewRunStatus.AwaitingFixes, ReviewSeverity.Major);
        var bobs = await SeedRunAsync(repo, 238, $"bob/{suffix}", "th236.bob", ReviewRunStatus.Running);
        using var alice = As("th236.alice");
        using var bob = As("th236.bob");

        // author=me keeps the viewer's own PRs.
        var mine = await alice.GetFromJsonAsync<ReviewRunListDto>($"/api/review-runs?repo={repo}&author=me", Json);
        mine!.Items.Select(r => r.Id).ShouldBe([authored.Id]);
        var bobsList = await bob.GetFromJsonAsync<ReviewRunListDto>($"/api/review-runs?repo={repo}&author=me", Json);
        bobsList!.Items.Select(r => r.Id).ShouldBe([bobs.Id]);
        var byName = await bob.GetFromJsonAsync<ReviewRunListDto>($"/api/review-runs?repo={repo}&author=@TH236.CAROL", Json);
        byName!.Items.Select(r => r.Id).ShouldBe([built.Id]);

        // The link sweep finds the PR built on alice's agent branch.
        (await LinkSweepAsync()).ShouldBeGreaterThanOrEqualTo(1);
        var change = await alice.GetFromJsonAsync<RunChangeDto>($"/api/review-runs/{built.Id}/change", Json);
        (change!.BuiltBy!.TaskId, change.BuiltBy.OwnerLogin, change.BuiltBy.Source, change.BuiltBy.TaskTitle).ShouldBe(
            (prior.Id, "th236.alice", ChangeLink.SourceDetected, "Build the flush"));
        (change.OpenFindings, change.CanFix, change.Fixes.Count).ShouldBe((2, true, 0));
        var links = await alice.GetFromJsonAsync<List<ChangeLinkDto>>($"/api/changes/links?taskId={prior.Id}", Json);
        links!.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            l => (l.Repo, l.PrNumber, l.RunId, l.Stage).ShouldBe((repo, 236, built.Id, ReviewStage.AwaitingFixes)));

        // My changes: the PR alice authored and the one her agent built, both waiting on her; bob's list has neither.
        var changes = await alice.GetFromJsonAsync<MyChangesDto>("/api/my-changes?checks=false", Json);
        var ours = changes!.Items.Where(i => i.Repo == repo).ToList();
        ours.Select(i => (i.PrNumber, i.Authored, i.WaitingOn, i.CanFix)).OrderBy(i => i.PrNumber)
            .ShouldBe([(236, false, ChangeWaitingOn.Me, true), (237, true, ChangeWaitingOn.Me, true)]);
        ours.Single(i => i.PrNumber == 236).BuiltBy!.TaskId.ShouldBe(prior.Id);
        ours.Single(i => i.PrNumber == 236).OpenBlockers.ShouldBe(1);
        var bobsChanges = await bob.GetFromJsonAsync<MyChangesDto>("/api/my-changes?checks=false", Json);
        bobsChanges!.Items.Where(i => i.Repo == repo).Select(i => (i.PrNumber, i.WaitingOn)).ShouldBe([(238, ChangeWaitingOn.Review)]);

        // Needs me offers Send agent to fix on both of alice's changes.
        var needs = await alice.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json);
        var item = needs!.Items.Single(i => i.Id == $"change:{built.Id:D}");
        (item.Source, item.Kind, item.PrimaryAction.Kind, item.PrimaryAction.Url).ShouldBe(
            ("MyChange", NeedsMeKind.Code, "send-to-fix", $"/api/review-runs/{built.Id:D}/fix"));
        needs.Items.ShouldContain(i => i.Id == $"change:{authored.Id:D}");

        // The pool retires an idle delegate by deleting its row (AgentTaskDispatcher.FinishPoolRetire); do it now so the retired path is
        // the one tested, whatever the sweep's timing. The ask test in ReviewEndToEndApiTests sends to a live delegate.
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Agents.Where(a => a.Id == prior.AgentId).ExecuteDeleteAsync();

        // Send agent to fix resumes the agent that built the change, with the open findings and where to push as its brief.
        using var send = await alice.PostAsJsonAsync($"/api/review-runs/{built.Id}/fix", new SendToFixRequest(Note: "keep the public API"), Json);
        send.StatusCode.ShouldBe(HttpStatusCode.Created, await send.Content.ReadAsStringAsync());
        var result = (await send.Content.ReadFromJsonAsync<SendToFixResultDto>(Json))!;
        (result.AlreadyRunning, result.Fix.Mode, result.Fix.StartedBy, result.Fix.Automatic, result.Fix.FindingIds.Count, result.Fix.Round)
            .ShouldBe((false, ChangeFix.ModeResumed, "th236.alice", false, 2, 1));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == result.Fix.AgentTaskId);
            (task.FollowUpOfTaskId, task.OwnerLogin, task.Role).ShouldBe((prior.Id, "th236.alice", AgentTaskRole.Code));
            // It ran in place, so the fix continues in place rather than cutting a fresh worktree off the default base.
            (task.Workspace, task.WorkingDirectory).ShouldBe((WorkspaceMode.Shared, prior.WorkingDirectory));
            task.Goal.ShouldContain($"git push origin HEAD:{branch}");
            task.Goal.ShouldContain("[Blocker] src/Lease.cs:12: Finding F1");
            task.Goal.ShouldContain("Note from th236.alice: keep the public API");

            // While that agent works, the change waits on it: a second press returns the running fix and Needs me drops the item.
            await db.AgentTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Working));
        }

        using var again = await alice.PostAsJsonAsync($"/api/review-runs/{built.Id}/fix", new SendToFixRequest(), Json);
        again.StatusCode.ShouldBe(HttpStatusCode.OK, await again.Content.ReadAsStringAsync());
        (await again.Content.ReadFromJsonAsync<SendToFixResultDto>(Json))!.AlreadyRunning.ShouldBeTrue();
        var after = await alice.GetFromJsonAsync<RunChangeDto>($"/api/review-runs/{built.Id}/change", Json);
        after!.Fixes.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            f => (f.StartedBy, f.AgentTaskStatus, f.Reason).ShouldBe(("th236.alice", AgentTaskStatus.Working, "Sent by th236.alice")));
        after.CanFix.ShouldBeFalse();
        var mineNow = await alice.GetFromJsonAsync<MyChangesDto>("/api/my-changes?checks=false", Json);
        mineNow!.Items.Single(i => i.Repo == repo && i.PrNumber == 236).WaitingOn.ShouldBe(ChangeWaitingOn.Agent);
        (await alice.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!.Items.ShouldNotContain(i => i.Id == $"change:{built.Id:D}");
    }

    [Test]
    public async Task A_disputed_finding_is_sent_to_the_agent_only_when_a_person_names_it()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var repo = $"acme/th236d-{suffix}";
        var branch = $"antiphon/th236d-{suffix}";
        await SeedBuildingTaskAsync(branch, "th236.alice");
        var run = await SeedRunAsync(repo, 240, branch, "th236.alice", ReviewRunStatus.AwaitingFixes, ReviewSeverity.Major);
        var disputed = run.Findings.Single().Id;
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewFindings.Where(f => f.Id == disputed)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.Status, ReviewFindingStatus.Disputed));
        using var alice = As("th236.alice");

        using var unnamed = await alice.PostAsJsonAsync($"/api/review-runs/{run.Id}/fix", new SendToFixRequest(IncludeChecks: false), Json);
        unnamed.StatusCode.ShouldBe(HttpStatusCode.Conflict, await unnamed.Content.ReadAsStringAsync());

        using var named = await alice.PostAsJsonAsync($"/api/review-runs/{run.Id}/fix", new SendToFixRequest(FindingIds: [disputed]), Json);
        named.StatusCode.ShouldBe(HttpStatusCode.Created, await named.Content.ReadAsStringAsync());
        (await named.Content.ReadFromJsonAsync<SendToFixResultDto>(Json))!.Fix.FindingIds.ShouldBe([disputed]);
    }

    [Test]
    public async Task Send_agent_to_fix_is_refused_with_the_reason_when_it_cannot_start()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var repo = $"acme/th236r-{suffix}";
        using var dana = As("th236.dana");
        // No agent built it and no project has a checkout of the repo: a fresh agent has nowhere to work.
        var orphan = await SeedRunAsync(repo, 1, $"dana/{suffix}", "th236.dana", ReviewRunStatus.AwaitingFixes, ReviewSeverity.Major);
        await ShouldRefuseAsync(dana, orphan.Id, "change_fix_no_checkout");
        // Nothing to fix (no open findings; checks are not read for a run with no PR head to read).
        var clean = await SeedRunAsync(repo, 2, $"dana2/{suffix}", "th236.dana", ReviewRunStatus.AwaitingFixes);
        using (var c = await dana.PostAsJsonAsync($"/api/review-runs/{clean.Id}/fix", new SendToFixRequest(IncludeChecks: false), Json))
        {
            c.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await c.Content.ReadAsStringAsync()).ShouldContain("change_fix_nothing");
        }

        // A finished change has no branch to push to.
        var merged = await SeedRunAsync(repo, 3, $"dana3/{suffix}", "th236.dana", ReviewRunStatus.Merged, ReviewSeverity.Major);
        await ShouldRefuseAsync(dana, merged.Id, "change_fix_finished");
        var change = await dana.GetFromJsonAsync<RunChangeDto>($"/api/review-runs/{merged.Id}/change", Json);
        (change!.CanFix, change.CannotFixReason).ShouldBe((false, "The change is merged."));
    }

    [Test]
    public async Task The_repo_rule_starts_a_fix_on_a_new_blocker_once_per_round_and_records_why()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var branch = $"antiphon/th236a-{suffix}";
        var prior = await SeedBuildingTaskAsync(branch, "th236.erin");
        var run = await SeedRunAsync(AutoFixRepo, Random.Shared.Next(1000, 900000), branch, "th236.erin", ReviewRunStatus.AwaitingFixes,
            ReviewSeverity.Blocker);
        // A blocker on a person's own PR (no agent built it) is never pushed to unasked.
        var personal = await SeedRunAsync(AutoFixRepo, Random.Shared.Next(1000, 900000), $"erin/{suffix}", "th236.erin",
            ReviewRunStatus.AwaitingFixes, ReviewSeverity.Blocker);

        (await AutoFixPassAsync()).ShouldBeGreaterThanOrEqualTo(1);
        using var erin = As("th236.erin");
        var change = await erin.GetFromJsonAsync<RunChangeDto>($"/api/review-runs/{run.Id}/change", Json);
        var fix = change!.Fixes.ShouldHaveSingleItem();
        (fix.Automatic, fix.StartedBy, fix.Mode, fix.Round).ShouldBe((true, ChangeAutoFixHostedService.Actor, ChangeFix.ModeResumed, 1));
        fix.Reason.ShouldBe($"Repo rule Review:Polling:Repos[{AutoFixRepo}].AutoFix: 1 new Blocker finding(s) in round 1");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == fix.AgentTaskId);
            (task.FollowUpOfTaskId, task.OwnerLogin).ShouldBe((prior.Id, "th236.erin"));
            task.Goal.ShouldContain($"Started automatically: {fix.Reason}.");
            // The agent finished; the rule still does not start a second fix in the same round.
            await db.AgentTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Succeeded));
        }

        await AutoFixPassAsync();
        (await erin.GetFromJsonAsync<RunChangeDto>($"/api/review-runs/{run.Id}/change", Json))!.Fixes.Count.ShouldBe(1);
        (await erin.GetFromJsonAsync<RunChangeDto>($"/api/review-runs/{personal.Id}/change", Json))!.Fixes.ShouldBeEmpty();
    }

    private async Task ShouldRefuseAsync(HttpClient client, Guid runId, string code)
    {
        using var response = await client.PostAsJsonAsync($"/api/review-runs/{runId}/fix", new SendToFixRequest(), Json);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).ShouldContain(code);
    }

    private async Task<int> LinkSweepAsync()
    {
        await using var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), ChangeAutoFixHostedService.Actor);
        return await scope.ServiceProvider.GetRequiredService<ChangeService>().LinkRecentAsync(1, CancellationToken.None);
    }

    private async Task<int> AutoFixPassAsync()
    {
        await using var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), ChangeAutoFixHostedService.Actor);
        return await scope.ServiceProvider.GetRequiredService<ChangeService>().RunAutoFixPassAsync(CancellationToken.None);
    }

    private async Task<AgentTask> SeedBuildingTaskAsync(string branch, string owner)
    {
        var directory = Directory.CreateTempSubdirectory("th236-").FullName;
        var now = DateTime.UtcNow;
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            Name = $"th236-{Guid.NewGuid():N}"[..14],
            Slug = $"th236-{Guid.NewGuid():N}"[..14],
            WorkingDirectory = directory,
            Details = "The delegate that built the branch.",
            Status = AgentStatus.Idle,
            IsPoolDelegate = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var task = new AgentTask
        {
            Id = Guid.NewGuid(),
            Title = "Build the flush",
            Goal = "Build the flush",
            WorkingDirectory = directory,
            Status = AgentTaskStatus.Succeeded,
            Role = AgentTaskRole.Code,
            AgentId = agent.Id,
            WorktreeBranch = branch,
            OwnerLogin = owner,
            CreatedAt = now,
        };
        task.RootTaskId = task.Id;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Agents.Add(agent);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private async Task<ReviewRun> SeedRunAsync(string repo, int number, string headRef, string author, ReviewRunStatus status,
        params ReviewSeverity[] openFindings)
    {
        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Subject = new ReviewSubject
            {
                Host = ReviewHost.GitHub, Repo = repo, PrNumber = number, Title = $"PR {number}", Url = $"https://github.com/{repo}/pull/{number}",
                AuthorLogin = author, OpenedByLogin = author, BaseRef = "main", HeadRef = headRef, BaseSha = "base0001", HeadSha = $"head{number:D8}",
                CreatedAt = now,
            },
            Status = status,
            Stage = status == ReviewRunStatus.AwaitingFixes ? ReviewStage.AwaitingFixes : ReviewStage.Review,
            Round = 1,
            StartedAt = now,
            UpdatedAt = now,
        };
        var n = 0;
        foreach (var severity in openFindings)
        {
            n++;
            run.Findings.Add(new ReviewFinding
            {
                Id = Guid.NewGuid(), Key = $"F{n}", Severity = severity, FilePath = "src/Lease.cs", LineStart = 12, Anchor = "class Lease",
                Title = $"Finding F{n}", Body = "A body.", Status = ReviewFindingStatus.Open, RoundRaised = 1, CreatedAt = now, UpdatedAt = now,
            });
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = null;
            });
            services.PostConfigure<ReviewPollingSettings>(s => s.Repos.Add(new ReviewPollingRepo
            {
                Repo = AutoFixRepo,
                AutoFix = new ReviewAutoFixSettings { Severities = ["Blocker"] },
            }));
            // Repo discovery (the configured polling repo) and check-run reads go to a scripted host, never to GitHub.
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(new ScriptedCodeHost());
            foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)
                         && d.ImplementationType == typeof(ChangeAutoFixHostedService)).ToList())
                services.Remove(hosted);
        }
    }
}
