using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.AfterMerge;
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
/// GitHub #239 through the real composition. A flow with dev (CI, GitHub Deployments), beta (a test lane) and production (deployed by
/// Antiphon, promoted by an approver, health watched, rollback proposed) is read from a scripted code host at the default branch. A merged
/// change shows each environment on its strip as GitHub reports the dev deploy, the lane posts its run, the approver promotes (seeing the
/// required checks) and Antiphon runs the deploy command (a fake runner); "reached production" reaches the author; a failing health
/// probe (a fake) proposes a rollback to the previous good release, which the author confirms and Antiphon runs and records. A signed
/// GitHub webhook records a deployment; a failed check in dev reaches the author, who sends an agent to fix it in a follow-up PR.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ClassDataSource<AfterMergeApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class AfterMergeApiTests(AfterMergeApiTests.Factory factory)
{
    private const string BaseSha = "aftermergebase239";
    private const string Lead = "th239.lead";
    private const string Secret = "th239-webhook-secret";
    private static readonly string Previous = new('a', 40);
    private static readonly string Merge1 = new('b', 40);
    private static readonly string Merge2 = new('c', 40);

    public const string Flow = """
        name: feature
        default: true
        stages:
          - build
          - code
          - merge
          - id: dev
            environment:
              github-environment: Development
          - id: beta
            environment:
              kind: lane
              profile: e2e
          - id: production
            environment:
              deployer: antiphon
              command: deploy-widgets --to production
              url: https://widgets.example.test
              watch: 30m
              health: { url: https://widgets.example.test/health }
            promote:
              approvers: { users: ["@th239.lead"] }
              checks: [e2e]
            rollback: propose
        """;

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
    public async Task A_merged_change_moves_through_dev_beta_and_a_promoted_production_and_a_regression_is_rolled_back_by_a_person()
    {
        var repo = Repo();
        var checkout = await SeedProjectAsync(repo);
        factory.History[repo] = [Previous, Merge1];
        var review = await PrAsync(repo, 23901, "Add the badge", "th239.alice");
        await ClassifyAsync();
        await MergeAsync(repo, 23901, review, Merge1);
        await SweepAsync();
        using var alice = As("th239.alice");
        using var lead = As(Lead);

        // The flow's environment stages became the repo's environments, in order, the last one production and gated.
        var view = await GetAsync<EnvironmentsViewDto>(alice, $"/api/environments?repo={repo}");
        view.Environments.Select(e => (e.Key, e.Kind, e.Deployer, e.Production, e.Gated)).ShouldBe([
            ("dev", "deploy", "ci", false, false), ("beta", "lane", null, false, false), ("production", "deploy", "antiphon", true, true)]);
        var production = view.Environments[2];
        (production.Approvers.Single(), production.PromoteChecks.Single(), production.ProposesRollback, production.HealthUrl).ShouldBe(
            ("@th239.lead", "e2e", true, "https://widgets.example.test/health"));
        var strip = await StripAsync(alice, repo, 23901);
        strip.Stages.Where(s => s.Id is "dev" or "beta" or "production").Select(s => (s.State, s.Detail)).ShouldAllBe(
            s => s.State == FlowStageStates.NotReached && s.Detail == "not here yet");

        // The release that production runs now (reported by the deploy script before Antiphon tracked it).
        using (var report = await alice.PostAsJsonAsync("/api/deployments",
                   new ReportDeploymentRequest(repo, "production", Previous, "succeeded", Release: "v1.0.0", ExternalId: "deploy-1"), Json))
            report.StatusCode.ShouldBe(HttpStatusCode.OK, await report.Content.ReadAsStringAsync());

        // dev: GitHub reports the CI deployment of the merge commit: deploying, then deployed.
        var started = new CodeHostDeployment("501", Merge1, "main", "Development", "github-actions[bot]", DateTime.UtcNow.AddMinutes(-5), "in_progress",
            DateTime.UtcNow.AddMinutes(-4), null, "https://github.com/acme/runs/501", "deploy");
        factory.Host.Deployments[(repo, "Development")] = [started];
        await SweepAsync();
        Stage(await StripAsync(alice, repo, 23901), "dev").ShouldSatisfyAllConditions(
            s => s.State.ShouldBe(FlowStageStates.Current), s => s.Detail.ShouldBe($"deploying {Merge1[..7]}"));
        factory.Host.Deployments[(repo, "Development")] = [started with { State = "success", StateAt = DateTime.UtcNow, EnvironmentUrl = "https://dev.example.test" }];
        await SweepAsync();
        var devHistory = await GetAsync<EnvironmentHistoryDto>(alice, $"/api/environments/{view.Environments[0].Id:D}");
        var devDeploy = devHistory.Deployments.ShouldHaveSingleItem();
        (devDeploy.Sha, devDeploy.Status, devDeploy.Source, devDeploy.Deployer, devDeploy.Url).ShouldBe(
            (Merge1, "succeeded", "github", "ci", "https://dev.example.test"));
        Stage(await StripAsync(alice, repo, 23901), "dev").State.ShouldBe(FlowStageStates.Done);

        // beta: the e2e lane posts its run on the pinned SHA; the promotion into production opens and waits for the approver.
        using (var run = await alice.PostAsJsonAsync("/api/test-runs",
                   new ReportTestRunRequest(repo, "e2e", Merge1, "passed", Passed: 40, Url: "https://ci.example.test/e2e/1"), Json))
        {
            run.StatusCode.ShouldBe(HttpStatusCode.OK, await run.Content.ReadAsStringAsync());
            (await run.Content.ReadFromJsonAsync<TestRunDto>(Json))!.EnvironmentId.ShouldBe(view.Environments[1].Id);
        }

        strip = await StripAsync(alice, repo, 23901);
        Stage(strip, "beta").ShouldSatisfyAllConditions(s => s.State.ShouldBe(FlowStageStates.Done), s => s.Detail.ShouldBe($"e2e passed at {Merge1[..7]}"));
        Stage(strip, "production").ShouldSatisfyAllConditions(
            s => s.State.ShouldBe(FlowStageStates.Waiting), s => s.WaitingOn.ShouldBe("@th239.lead"));
        var pending = (await GetAsync<EnvironmentsViewDto>(alice, $"/api/environments?repo={repo}")).Environments[2].Pending.ShouldNotBeNull();
        (pending.State, pending.Sha, pending.Ready, pending.FromEnvironment).ShouldBe(("waiting", Merge1, true, "beta"));
        pending.Checks.ShouldHaveSingleItem().ShouldSatisfyAllConditions(c => (c.Name, c.State).ShouldBe(("e2e", "passed")));

        // Promote is a Needs me item for the approver only; nobody else can decide it.
        var promote = (await NeedsAsync(lead)).Single(i => i.Id == $"promote:{pending.Id:D}");
        (promote.Kind, promote.PrimaryAction.Kind, promote.Detail).ShouldBe((NeedsMeKind.Promote, "promote-approve", "checks 1/1 passed; no soak"));
        (await NeedsAsync(alice)).ShouldNotContain(i => i.Id == promote.Id);
        using (var refused = await alice.PostAsJsonAsync($"/api/promotions/{pending.Id:D}/decide", new DecidePromotionRequest("approve"), Json))
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using (var approve = await lead.PostAsJsonAsync(promote.PrimaryAction.Url, promote.PrimaryAction.Body, Json))
        {
            approve.StatusCode.ShouldBe(HttpStatusCode.OK, await approve.Content.ReadAsStringAsync());
            (await approve.Content.ReadFromJsonAsync<PromotionDto>(Json))!.ShouldSatisfyAllConditions(
                p => (p.State, p.DecidedBy).ShouldBe(("deploying", Lead)), p => p.DeploymentId.ShouldNotBeNull());
        }

        // Antiphon runs the flow's deploy command at the merge commit in the project's checkout; production shows the change shipped.
        await SweepAsync();
        var job = factory.Runner.Jobs.Single(j => j.Repo == repo && !j.Rollback);
        (job.Command, job.WorkingDirectory, job.Sha, job.Environment).ShouldBe(("deploy-widgets --to production", checkout, Merge1, "production"));
        strip = await StripAsync(alice, repo, 23901);
        Stage(strip, "production").ShouldSatisfyAllConditions(
            s => s.State.ShouldBe(FlowStageStates.Done), s => s.Detail.ShouldBe($"deployed in {Merge1[..7]}"));
        strip.Current.ShouldBeNull();
        var shipped = (await NeedsAsync(alice)).Single(i => i.Kind == NeedsMeKind.Shipped && i.Repo == repo);
        shipped.Detail.ShouldBe($"#23901 reached production in {Merge1[..7]}");
        (await NeedsAsync(lead)).ShouldNotContain(i => i.Id == promote.Id, "promoted");

        // The health watch fails twice in a row: a rollback to the previous good release is proposed, never run by itself.
        factory.Probe.Failing["https://widgets.example.test/health"] = "answered 503, expected 200";
        await SweepAsync();
        await SweepAsync();
        factory.Runner.Jobs.ShouldNotContain(j => j.Repo == repo && j.Rollback);
        var history = await GetAsync<EnvironmentHistoryDto>(alice, $"/api/environments/{production.Id:D}");
        var shippedDeploy = history.Deployments.First(d => d.Sha == Merge1);
        var release = await GetAsync<ReleaseDto>(alice, $"/api/releases/{shippedDeploy.Id:D}");
        release.Changes.ShouldHaveSingleItem().ShouldSatisfyAllConditions(c => (c.PrNumber, c.Author, c.State).ShouldBe((23901, "th239.alice", "deployed")));
        (release.Previous!.Release, release.DeckFromRef, release.DeckToRef, release.DeckRunId).ShouldBe(("v1.0.0", Previous, Merge1, (Guid?)review.Id));
        var health = release.Health.ShouldNotBeNull();
        (health.State, health.RollbackState, health.PreviousRelease, health.FailuresInRow).ShouldBe(("regressed", "proposed", "v1.0.0", 2));
        health.Evidence.Count.ShouldBe(2);
        var rollback = (await NeedsAsync(alice)).Single(i => i.Id == $"rollback:{health.Id:D}");
        (rollback.Kind, rollback.PrimaryAction.Label).ShouldBe((NeedsMeKind.Rollback, "Roll back to v1.0.0"));
        (await NeedsAsync(lead)).ShouldContain(i => i.Id == rollback.Id, "the approver gets it too");
        using (var outsider = As("th239.bob"))
        using (var refused = await outsider.PostAsJsonAsync(rollback.PrimaryAction.Url, new { }, Json))
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // One click runs it: the command at the previous release, recorded as a rollback; the change shows rolled back.
        using (var confirm = await alice.PostAsJsonAsync(rollback.PrimaryAction.Url, rollback.PrimaryAction.Body, Json))
            confirm.StatusCode.ShouldBe(HttpStatusCode.OK, await confirm.Content.ReadAsStringAsync());
        factory.Probe.Failing.Clear();
        await SweepAsync();
        var undo = factory.Runner.Jobs.Single(j => j.Repo == repo && j.Rollback);
        (undo.Sha, undo.Release).ShouldBe((Previous, "v1.0.0"));
        var after = await GetAsync<ReleaseDto>(alice, $"/api/releases/{shippedDeploy.Id:D}");
        (after.Health!.RollbackState, after.Health.RollbackBy).ShouldBe(("done", "th239.alice"));
        var rolledBack = (await GetAsync<EnvironmentHistoryDto>(alice, $"/api/environments/{production.Id:D}")).Deployments.First();
        (rolledBack.IsRollback, rolledBack.Sha, rolledBack.Status, rolledBack.StartedBy, rolledBack.RollbackOfId).ShouldBe(
            (true, Previous, "succeeded", "th239.alice", (Guid?)shippedDeploy.Id));
        Stage(await StripAsync(alice, repo, 23901), "production").ShouldSatisfyAllConditions(
            s => s.State.ShouldBe(FlowStageStates.Failed), s => s.Detail.ShouldBe($"rolled back to {Previous[..7]}"));
        (await NeedsAsync(alice)).ShouldNotContain(i => i.Id == rollback.Id);
        (await NeedsAsync(alice)).ShouldContain(i => i.Kind == NeedsMeKind.Failure && i.Repo == repo);
    }

    [Test]
    public async Task A_signed_github_webhook_records_a_deployment_and_a_failed_check_after_merge_goes_to_an_agent_as_a_follow_up()
    {
        var repo = Repo();
        await SeedProjectAsync(repo);
        factory.History[repo] = [Merge2];
        var review = await PrAsync(repo, 23911, "Add the widget", "th239.carol");
        var built = await SeedBuildingTaskAsync("th239.carol", 23911);
        await SeedLinkAsync(repo, 23911, built, "th239.carol");
        await ClassifyAsync();
        await MergeAsync(repo, 23911, review, Merge2);
        await SweepAsync();
        using var carol = As("th239.carol");

        // GitHub's deployment_status webhook, signed with the secret, records the dev deployment; a bad signature is refused.
        var payload = JsonSerializer.Serialize(new
        {
            action = "created",
            repository = new { full_name = repo },
            deployment = new { id = 777, sha = Merge2, @ref = "main", environment = "Development", created_at = "2026-12-13T09:00:00Z", creator = new { login = "ci" } },
            deployment_status = new { state = "success", created_at = "2026-12-13T09:03:00Z", log_url = "https://github.com/acme/runs/777" },
        });
        using (var forged = await Webhook(payload, "sha256=" + new string('0', 64)))
            forged.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using (var hook = await Webhook(payload, Sign(payload)))
        {
            hook.StatusCode.ShouldBe(HttpStatusCode.OK, await hook.Content.ReadAsStringAsync());
            (await hook.Content.ReadFromJsonAsync<DeploymentDto>(Json))!.ShouldSatisfyAllConditions(
                d => (d.Environment, d.Sha, d.Status, d.Source, d.LogUrl).ShouldBe(("dev", Merge2, "succeeded", "webhook", "https://github.com/acme/runs/777")));
        }

        Stage(await StripAsync(carol, repo, 23911), "dev").State.ShouldBe(FlowStageStates.Done);

        // A CI deploy job asks the gate before production: gated, not approved (beta has not passed).
        var gate = await GetAsync<PromotionGateDto>(carol, $"/api/promotions/gate?repo={repo}&environment=production&sha={Merge2}");
        (gate.Gated, gate.Approved, gate.State).ShouldBe((true, false, (string?)null));
        gate.Checks.ShouldHaveSingleItem().State.ShouldBe("missing");

        // A smoke check fails in dev on the merge commit: the change fails there and its author is told, with Send agent to fix.
        using (var run = await carol.PostAsJsonAsync("/api/test-runs", new ReportTestRunRequest(repo, "smoke", Merge2, "failed", Environment: "dev", Failed: 3,
                   Summary: "3 failed: BadgeColours", Url: "https://ci.example.test/smoke/9"), Json))
            run.StatusCode.ShouldBe(HttpStatusCode.OK, await run.Content.ReadAsStringAsync());
        var strip = await StripAsync(carol, repo, 23911);
        Stage(strip, "dev").ShouldSatisfyAllConditions(
            s => s.State.ShouldBe(FlowStageStates.Failed), s => s.Detail.ShouldBe($"check smoke failed at {Merge2[..7]}"));
        strip.Current.ShouldBe("dev");
        var failure = (await NeedsAsync(carol)).Single(i => i.Kind == NeedsMeKind.Failure && i.Repo == repo);
        (failure.PrimaryAction.Kind, failure.Detail).ShouldBe(("reach-fix", $"dev: check smoke failed at {Merge2[..7]}"));
        using (var outsider = As("th239.bob"))
        using (var refused = await outsider.PostAsync(failure.PrimaryAction.Url, null))
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        SendToFixResultDto sent;
        using (var send = await carol.PostAsJsonAsync(failure.PrimaryAction.Url, failure.PrimaryAction.Body, Json))
        {
            send.StatusCode.ShouldBe(HttpStatusCode.OK, await send.Content.ReadAsStringAsync());
            sent = (await send.Content.ReadFromJsonAsync<SendToFixResultDto>(Json))!;
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == sent.Fix.AgentTaskId);
            (task.FollowUpOfTaskId, task.OwnerLogin, task.Title).ShouldBe((built.Id, "th239.carol", "Fix after merge: #23911 in dev"));
            task.Goal.ShouldContain($"A check failed after merge: {repo}#23911 \"Add the widget\" was merged as {Merge2[..12]}. Started by th239.carol.");
            task.Goal.ShouldContain("`git fetch origin main` then `git switch -c fix/after-merge-23911 FETCH_HEAD`");
            task.Goal.ShouldContain("follows up #23911. Do not merge.");
            task.Goal.ShouldContain($"Test run smoke at {Merge2}: failed, 0 passed, 3 failed, https://ci.example.test/smoke/9.");
            task.Goal.ShouldContain("3 failed: BadgeColours");
        }

        (await NeedsAsync(carol)).ShouldNotContain(i => i.Id == failure.Id, "sent to an agent");
    }

    // ------------------------------------------------------------------ helpers

    private static string Repo() => $"acme/th239-{Guid.NewGuid().ToString("N")[..8]}";

    private static FlowStageDto Stage(FlowStripDto strip, string id) => strip.Stages.Single(s => s.Id == id);

    private static string Sign(string body) =>
        "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    private async Task<HttpResponseMessage> Webhook(string body, string signature)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/deployments/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", signature);
        request.Headers.Add("X-GitHub-Event", "deployment_status");
        return await client.SendAsync(request);
    }

    private static async Task<T> GetAsync<T>(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private static async Task<List<NeedsMeItemDto>> NeedsAsync(HttpClient client) =>
        (await GetAsync<NeedsMeDto>(client, "/api/needs-me")).Items.ToList();

    private static async Task<FlowStripDto> StripAsync(HttpClient client, string repo, int pr) =>
        (await GetAsync<ChangeViewDto>(client, $"/api/changes/view?repo={repo}&pr={pr}")).Strip.ShouldNotBeNull();

    private async Task ClassifyAsync()
    {
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        await using var scope = ReviewSystemViewer.CreateScope(scopes, FlowHostedService.Actor);
        await scope.ServiceProvider.GetRequiredService<FlowService>().SweepAsync(CancellationToken.None);
    }

    private async Task SweepAsync()
    {
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        await using var scope = ReviewSystemViewer.CreateScope(scopes, AfterMergeHostedService.Actor);
        await scope.ServiceProvider.GetRequiredService<AfterMergeService>().SweepAsync(true, CancellationToken.None);
    }

    /// <summary>GitHub merges the PR (its merge commit) and the review run and flow row see it.</summary>
    private async Task MergeAsync(string repo, int number, ReviewRun review, string mergeSha)
    {
        var pr = factory.Host.Pr(number);
        pr.State = CodeHostPullRequestState.Merged;
        pr.MergeCommitSha = mergeSha;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.ReviewRuns.Where(r => r.Id == review.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.Merged));
        (await db.Set<ChangeFlow>().Where(f => f.Repo == repo && f.PrNumber == number)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.PrState, FlowService.PrMerged).SetProperty(f => f.UpdatedAt, DateTime.UtcNow))).ShouldBe(1);
    }

    private async Task<string> SeedProjectAsync(string repo)
    {
        var checkout = Directory.CreateTempSubdirectory("th239-checkout-").FullName;
        var now = DateTime.UtcNow;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Projects.Add(new Project
        {
            Id = Guid.NewGuid(), Name = $"th239-{Guid.NewGuid():N}"[..20], GitRepositoryUrl = $"https://github.com/{repo}.git", LocalRepositoryPath = checkout,
            CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return checkout;
    }

    private async Task<ReviewRun> PrAsync(string repo, int number, string title, string author)
    {
        var head = $"head{number:D8}";
        var pr = factory.Host.Open(number, title, author, BaseSha, head, [new CodeHostChangedFile("server/Badge.cs", CodeHostFileStatus.Modified, 10, 2)], "");
        pr.Description = "";
        pr.AuthorAssociation = "MEMBER";
        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Subject = new ReviewSubject
            {
                Host = ReviewHost.GitHub, Repo = repo, PrNumber = number, Title = title, Url = $"https://github.com/{repo}/pull/{number}",
                AuthorLogin = author, OpenedByLogin = author, BaseRef = "main", HeadRef = $"fix/pr-{number}", BaseSha = BaseSha, HeadSha = head, CreatedAt = now,
            },
            Status = ReviewRunStatus.Running,
            Stage = ReviewStage.Review,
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

    private async Task<AgentTask> SeedBuildingTaskAsync(string owner, int pr)
    {
        var directory = Directory.CreateTempSubdirectory("th239-agent-").FullName;
        var now = DateTime.UtcNow;
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), Title = "Build the widget", Goal = "Build the widget", WorkingDirectory = directory, Status = AgentTaskStatus.Succeeded,
            Role = AgentTaskRole.Code, WorktreeBranch = $"fix/pr-{pr}", OwnerLogin = owner, CreatedAt = now,
        };
        task.RootTaskId = task.Id;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private async Task SeedLinkAsync(string repo, int pr, AgentTask task, string owner)
    {
        var now = DateTime.UtcNow;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Set<ChangeLink>().Add(new ChangeLink
        {
            Id = Guid.NewGuid(), Repo = repo, PrNumber = pr, HeadRef = $"fix/pr-{pr}", AgentTaskId = task.Id, OwnerLogin = owner, Source = ChangeLink.SourceDetected,
            CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Records each deploy and succeeds (or fails with <see cref="Fail"/>): nothing is ever deployed by a test.</summary>
    public sealed class FakeDeployRunner : IDeployRunner
    {
        public ConcurrentQueue<DeployJob> Jobs { get; } = new();
        public ConcurrentDictionary<string, string> Fail { get; } = new();

        public Task<DeployRunResult> RunAsync(DeployJob job, CancellationToken ct)
        {
            Jobs.Enqueue(job);
            return Task.FromResult(Fail.TryGetValue(job.Sha, out var error) ? new DeployRunResult(error, "deploy failed") : new DeployRunResult(null, "deployed"));
        }
    }

    /// <summary>Healthy unless the URL is in <see cref="Failing"/>: no request leaves the test.</summary>
    public sealed class FakeHealthProbe : IHealthProbe
    {
        public ConcurrentDictionary<string, string> Failing { get; } = new();

        public Task<HealthProbeResult> ProbeAsync(string url, int expectStatus, string? expectText, CancellationToken ct) =>
            Task.FromResult(Failing.TryGetValue(url, out var error) ? new HealthProbeResult(503, error) : new HealthProbeResult(expectStatus, null));
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        public ScriptedCodeHost Host { get; } = new();
        public FakeDeployRunner Runner { get; } = new();
        public FakeHealthProbe Probe { get; } = new();

        /// <summary>Each repo's main-branch commits, oldest first: a SHA contains every SHA before it.</summary>
        public ConcurrentDictionary<string, List<string>> History { get; } = new();

        public Factory()
        {
            Host.Capabilities = Host.Capabilities with { CanReadFiles = true, CanPostConversation = true };
            Host.MissingFilesReadAsNull = true;
            Host.FileContents[(BaseSha, ".antiphon/flows/feature.yaml")] = Flow;
            Host.TemplateEvidence = (_, kind, _) => kind == CodeHostTemplateEvidence.DefaultBranch ? new[] { "main" } : null;
            Host.RepositoryBranch = (_, _) => new CodeHostBranchState(BaseSha, BaseSha, 0, 0);
            Host.CompareRefs = (repo, from, to) =>
            {
                if (!History.TryGetValue(repo, out var commits))
                    return null;
                var f = commits.IndexOf(from);
                var t = commits.IndexOf(to);
                if (f < 0 || t < 0)
                    return null;
                return new CodeHostComparison(from, to, f <= t ? from : to, Math.Max(0, t - f), Math.Max(0, f - t), []);
            };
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
                s.Screens.Enabled = false;
                s.AfterMerge.WebhookSecret = Secret;
                s.AfterMerge.FailuresToRegress = 2;
            });
            // Repo files, PRs, deployments and comparisons come from the scripted host, never GitHub; deploys and probes are fakes.
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.RemoveAll<IDeployRunner>();
            services.AddSingleton<IDeployRunner>(Runner);
            services.RemoveAll<IHealthProbe>();
            services.AddSingleton<IHealthProbe>(Probe);
            foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)
                         && (d.ImplementationType == typeof(FlowHostedService) || d.ImplementationType == typeof(ChangeAutoFixHostedService)
                             || d.ImplementationType == typeof(ScreensHostedService) || d.ImplementationType == typeof(AfterMergeHostedService))).ToList())
                services.Remove(hosted);
        }
    }
}
