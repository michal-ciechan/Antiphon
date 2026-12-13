using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.AfterMerge;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #239: environment stages in flow files (the two kinds and two deployers, promote, health, rollback, validation), the strip's
/// environment states, GitHub deployment JSON and status words, the report API's status words, and the webhook signature.
/// </summary>
[Category("Unit")]
public sealed class AfterMergeUnitTests
{
    public const string ThreeEnvironments = """
        name: feature
        default: true
        stages:
          - build
          - code
          - merge
          - id: dev
            environment:
              github-environment: Development
              checks: [smoke]
          - id: beta
            environment:
              kind: lane
              profile: e2e
          - id: production
            environment:
              deployer: antiphon
              command: pwsh -File deploy.ps1
              rollback-command: pwsh -File rollback.ps1
              url: https://widgets.example.test
              watch: 30m
              health: { url: https://widgets.example.test/health, status: 200, contains: ok }
            promote:
              approvers: { users: ["@th239.lead"], team: release }
              checks: [e2e]
              soak: 1h
            rollback: propose
        """;

    [Test]
    public void Environment_stages_parse_as_deploy_or_lane_with_their_deployer_promote_health_and_rollback()
    {
        var problems = new List<string>();
        var flow = FlowParser.Parse("feature.yaml", ThreeEnvironments, problems)!;
        problems.ShouldBeEmpty();
        var specs = EnvironmentSpecs.Of(flow, problems);

        specs.Select(s => (s.Key, s.Kind, s.Deployer, s.Source, s.Production)).ShouldBe([
            ("dev", DeployEnvironment.KindDeploy, DeployEnvironment.DeployerCi, DeployEnvironment.SourceGitHub, false),
            ("beta", DeployEnvironment.KindLane, null, null, false),
            ("production", DeployEnvironment.KindDeploy, DeployEnvironment.DeployerAntiphon, null, true)]);
        var dev = specs[0];
        (dev.GitHubEnvironment, dev.Checks.Single()).ShouldBe(("Development", "smoke"));
        specs[1].Profile.ShouldBe("e2e");
        var production = specs[2];
        (production.Command, production.RollbackCommand, production.ProposeRollback).ShouldBe(("pwsh -File deploy.ps1", "pwsh -File rollback.ps1", true));
        production.Health.ShouldNotBeNull().ShouldSatisfyAllConditions(
            h => (h.Url, h.Status, h.Contains, h.Window).ShouldBe(("https://widgets.example.test/health", 200, "ok", TimeSpan.FromMinutes(30))));
        var promote = production.Promote.ShouldNotBeNull();
        (promote.Approvers.Users.Single(), promote.Approvers.Teams.Single(), promote.Checks.Single(), promote.Soak).ShouldBe(
            ("th239.lead", "release", "e2e", (TimeSpan?)TimeSpan.FromHours(1)));
        problems.ShouldBeEmpty();
    }

    [Test]
    public void Antiphons_own_flow_declares_local_rc_release_and_a_promoted_server2()
    {
        var path = Path.Combine(Antiphon.Tests.Infrastructure.DockerStackDocuments.RepoRoot, ".antiphon", "flows", "default.yaml");
        var problems = new List<string>();
        var flow = FlowParser.Parse("default.yaml", File.ReadAllText(path), problems).ShouldNotBeNull();
        var specs = EnvironmentSpecs.Of(flow, problems);
        problems.ShouldBeEmpty();
        specs.Select(s => (s.Key, s.Kind, s.Source, s.Production)).ShouldBe([
            ("local", DeployEnvironment.KindDeploy, DeployEnvironment.SourceApi, false), ("rc", DeployEnvironment.KindLane, null, false),
            ("release", DeployEnvironment.KindDeploy, DeployEnvironment.SourceApi, false), ("server2", DeployEnvironment.KindDeploy, DeployEnvironment.SourceApi, true)]);
        specs[1].Profile.ShouldBe("rc");
        specs[3].Promote.ShouldNotBeNull().Checks.ShouldBe(["rc"]);
    }

    [Test]
    public void A_named_environment_is_a_ci_deploy_and_the_last_environment_is_production_unless_one_says_so()
    {
        var problems = new List<string>();
        var flow = FlowParser.Parse("feature.yaml", FlowFixtures.Feature, problems)!;
        var staging = EnvironmentSpecs.Of(flow, problems).ShouldHaveSingleItem();
        (staging.Key, staging.Kind, staging.Deployer, staging.Source, staging.GitHubEnvironment, staging.Production).ShouldBe(
            ("staging", DeployEnvironment.KindDeploy, DeployEnvironment.DeployerCi, DeployEnvironment.SourceGitHub, "staging", true));
        problems.ShouldBeEmpty();
    }

    [Test]
    [Arguments("deployer: antiphon", "an antiphon deployer needs a command.")]
    [Arguments("kind: canary", "environment kind must be deploy or lane, not 'canary'.")]
    [Arguments("watch: 10m", "environment watch needs a url or a health url to probe.")]
    [Arguments("colour: blue", "environment: unknown key 'colour'")]
    public void An_environment_that_does_not_validate_names_the_problem(string line, string problem)
    {
        var problems = new List<string>();
        var yaml = $"""
            name: broken
            stages:
              - merge
              - id: prod
                environment:
                  {line}
            """;
        FlowParser.Parse("broken.yaml", yaml, problems).ShouldBeNull();
        problems.ShouldContain(p => p.Contains(problem, StringComparison.Ordinal));
    }

    [Test]
    public void Promote_needs_approvers_and_only_one_environment_says_production()
    {
        var problems = new List<string>();
        FlowParser.Parse("p.yaml", """
            name: p
            stages:
              - id: prod
                environment: { url: "https://x.example.test" }
                promote: { checks: [e2e] }
            """, problems).ShouldBeNull();
        problems.ShouldContain(p => p.Contains("promote needs approvers (a team or users).", StringComparison.Ordinal));

        problems.Clear();
        FlowParser.Parse("two.yaml", """
            name: two
            stages:
              - id: a
                environment: { production: true }
              - id: b
                environment: { production: true }
            """, problems).ShouldBeNull();
        problems.ShouldContain("only one environment stage can say production: true.");
    }

    [Test]
    public void A_merged_changes_environment_stages_show_its_reach_in_each_environment()
    {
        var problems = new List<string>();
        var flow = FlowParser.Parse("feature.yaml", ThreeEnvironments, problems)! with { Layer = FlowLayers.Repo };
        var facts = new FlowFacts("Add the badge", null, [], "feature/x", ["server/Badge.cs"], 10);
        FlowChangeState Merged(params FlowEnvironmentFact[] environments) =>
            new(null, null, true, true, false, ReviewRunStatus.Merged, ReviewStage.Review, 0, null, [], null, environments);

        var deploying = FlowStripBuilder.Build(flow, FlowSources.Default, "r", false, facts,
            Merged(new FlowEnvironmentFact("dev", FlowStageStates.Current, "deploying abc1234")));
        deploying.Stages.Single(s => s.Id == "merge").State.ShouldBe(FlowStageStates.Done);
        (Stage(deploying, "dev").State, Stage(deploying, "dev").Detail).ShouldBe((FlowStageStates.Current, "deploying abc1234"));
        (Stage(deploying, "beta").State, Stage(deploying, "beta").Detail).ShouldBe((FlowStageStates.NotReached, "not here yet"));
        deploying.Current.ShouldBe("dev");

        var waiting = FlowStripBuilder.Build(flow, FlowSources.Default, "r", false, facts, Merged(
            new FlowEnvironmentFact("dev", FlowStageStates.Done, "deployed in abc1234"),
            new FlowEnvironmentFact("beta", FlowStageStates.Done, "e2e passed at abc1234"),
            new FlowEnvironmentFact("production", FlowStageStates.Waiting, "promotion of abc1234 waits for @th239.lead", "@th239.lead")));
        (Stage(waiting, "production").State, Stage(waiting, "production").WaitingOn).ShouldBe((FlowStageStates.Waiting, "@th239.lead"));
        (waiting.Current, waiting.WaitingOnPerson).ShouldBe(("production", true));

        var failed = FlowStripBuilder.Build(flow, FlowSources.Default, "r", false, facts,
            Merged(new FlowEnvironmentFact("dev", FlowStageStates.Failed, "check smoke failed at abc1234")));
        (failed.Current, Stage(failed, "dev").Detail).ShouldBe(("dev", "check smoke failed at abc1234"));

        // Before merge an environment is never "passed" because a later stage started.
        var open = FlowStripBuilder.Build(flow, FlowSources.Default, "r", false, facts,
            new FlowChangeState(null, null, true, false, false, ReviewRunStatus.Running, ReviewStage.Review, 0, null, []));
        (Stage(open, "dev").State, Stage(open, "dev").Detail).ShouldBe((FlowStageStates.NotReached, "after merge"));
    }

    [Test]
    public void Reaches_map_to_stage_states_and_details()
    {
        var env = new DeployEnvironment { Key = "beta", Label = "Beta", Profile = "e2e" };
        ChangeReach Reach(string state) => new() { State = state, Sha = "abc1234def" };
        AfterMergeFacts.StateOf(Reach(ChangeReach.Deploying)).ShouldBe(FlowStageStates.Current);
        AfterMergeFacts.StateOf(Reach(ChangeReach.Deployed)).ShouldBe(FlowStageStates.Done);
        AfterMergeFacts.StateOf(Reach(ChangeReach.Passed)).ShouldBe(FlowStageStates.Done);
        AfterMergeFacts.StateOf(Reach(ChangeReach.Failed)).ShouldBe(FlowStageStates.Failed);
        AfterMergeFacts.StateOf(Reach(ChangeReach.RolledBack)).ShouldBe(FlowStageStates.Failed);
        AfterMergeFacts.DetailOf(env, Reach(ChangeReach.Passed)).ShouldBe("e2e passed at abc1234");
        AfterMergeFacts.DetailOf(env, Reach(ChangeReach.Deployed)).ShouldBe("deployed in abc1234");
        AfterMergeFacts.Release("abc1234def", "v1.2.0").ShouldBe("v1.2.0");
        AfterMergeFacts.Release("abc1234def", null).ShouldBe("abc1234");
    }

    [Test]
    public void GitHub_deployments_parse_with_their_latest_status()
    {
        using var deployment = JsonDocument.Parse("""
            { "id": 9001, "sha": "abc1234def", "ref": "v1.4.0", "environment": "Development", "description": "deploy",
              "creator": { "login": "github-actions[bot]" }, "created_at": "2026-12-13T09:00:00Z" }
            """);
        using var status = JsonDocument.Parse("""
            { "state": "success", "created_at": "2026-12-13T09:05:00Z", "environment_url": "https://dev.example.test",
              "log_url": "https://github.com/acme/widgets/actions/runs/1" }
            """);
        var parsed = CodeHostDeployments.Parse(deployment.RootElement).ShouldNotBeNull();
        (parsed.Id, parsed.Sha, parsed.Ref, parsed.Environment, parsed.Creator).ShouldBe(("9001", "abc1234def", "v1.4.0", "Development", "github-actions[bot]"));
        parsed.CreatedAt.ShouldBe(new DateTime(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc));
        var withStatus = CodeHostDeployments.WithStatus(parsed, status.RootElement);
        (withStatus.State, withStatus.EnvironmentUrl, withStatus.LogUrl).ShouldBe(
            ("success", "https://dev.example.test", "https://github.com/acme/widgets/actions/runs/1"));
        withStatus.StateAt.ShouldBe(new DateTime(2026, 12, 13, 9, 5, 0, DateTimeKind.Utc));
        using var empty = JsonDocument.Parse("""{ "id": 1 }""");
        CodeHostDeployments.Parse(empty.RootElement).ShouldBeNull();

        AfterMergeService.GitHubStatus("success").ShouldBe(Deployment.Succeeded);
        AfterMergeService.GitHubStatus("error").ShouldBe(Deployment.Failed);
        AfterMergeService.GitHubStatus("failure").ShouldBe(Deployment.Failed);
        AfterMergeService.GitHubStatus("in_progress").ShouldBe(Deployment.Running);
        AfterMergeService.GitHubStatus("inactive").ShouldBe(Deployment.Inactive);
        AfterMergeService.GitHubStatus(null).ShouldBe(Deployment.Queued);
    }

    [Test]
    public void Reports_accept_the_usual_status_words_and_refuse_the_rest()
    {
        AfterMergeService.DeploymentStatus("success").ShouldBe(Deployment.Succeeded);
        AfterMergeService.DeploymentStatus(" Running ").ShouldBe(Deployment.Running);
        AfterMergeService.DeploymentStatus("pending").ShouldBe(Deployment.Queued);
        Should.Throw<ValidationException>(() => AfterMergeService.DeploymentStatus("maybe"));
        AfterMergeService.TestStatus("green").ShouldBe(TestRun.Passed);
        AfterMergeService.TestStatus("failure").ShouldBe(TestRun.Failed);
        Should.Throw<ValidationException>(() => AfterMergeService.TestStatus(""));
        AfterMergeService.Sha("ABC1234").ShouldBe("abc1234");
        Should.Throw<ValidationException>(() => AfterMergeService.Sha("main"));
    }

    [Test]
    public void The_webhook_signature_is_the_body_HMAC_with_the_secret()
    {
        var body = Encoding.UTF8.GetBytes("""{"action":"created"}""");
        var good = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("s3cret"), body)).ToLowerInvariant();
        GitHubSignature.Valid("s3cret", good, body).ShouldBeTrue();
        GitHubSignature.Valid("other", good, body).ShouldBeFalse();
        GitHubSignature.Valid("s3cret", good, Encoding.UTF8.GetBytes("{}")).ShouldBeFalse();
        GitHubSignature.Valid("s3cret", null, body).ShouldBeFalse();
        GitHubSignature.Valid("", good, body).ShouldBeFalse();
    }

    private static FlowStageDto Stage(FlowStripDto strip, string id) => strip.Stages.Single(s => s.Id == id);
}
