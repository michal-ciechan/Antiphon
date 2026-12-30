using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>GitHub #237: the two flows the acceptance criteria name, as a repo's <c>.antiphon/flows/</c> files.</summary>
internal static class FlowFixtures
{
    public const string ArchitectUser = "th237.arch";

    public const string Feature = """
        name: feature
        default: true
        description: New behaviour, planned first.
        match:
          labels: [feature, enhancement]
          title: [feature, add]
        stages:
          - shape
          - id: architecture
            review: architecture
            when:
              paths: ["src/**", "server/**"]
            require-person:
              paths: ["**/Migrations/**"]
            approvers:
              users: ["@th237.arch"]
            sla: 4h
          - id: ui
            review: ui
            when:
              paths: ["client/**"]
          - build
          - code
          - merge
          - id: staging
            environment: staging
        """;

    public const string Hotfix = """
        name: hotfix
        description: Urgent production fixes; no shaping.
        match:
          labels: [hotfix]
          branches: ["hotfix/**"]
          title: [hotfix, urgent]
        stages: [build, code, merge]
        """;

    public static FlowSet Set()
    {
        var problems = new List<string>();
        var feature = FlowParser.Parse("feature.yaml", Feature, problems)!;
        var hotfix = FlowParser.Parse("hotfix.yaml", Hotfix, problems)!;
        problems.ShouldBeEmpty();
        return new FlowSet([feature with { Layer = FlowLayers.Repo }, hotfix with { Layer = FlowLayers.Repo }], "feature", [], []);
    }
}

[Category("Unit")]
public sealed class FlowUnitTests
{
    private static FlowFacts Facts(string title, IReadOnlyList<string> paths, params string[] labels) =>
        new(title, null, labels, "feature/x", paths, paths.Count * 10);

    [Test]
    public void C2860_Flow_preserves_nested_fix_data_within_the_yaml_budget()
    {
        static string Flow(int depth) =>
            $"name: feature\nstages: [build]\nfix:\n  data: {new string('[', depth - 2)}{new string(']', depth - 2)}";
        var problems = new List<string>();
        var flow = FlowParser.Parse("feature.yaml", Flow(128), problems).ShouldNotBeNull();
        problems.ShouldBeEmpty();
        flow.Fix!["data"].ShouldNotBeNull();

        FlowParser.Parse("feature.yaml", Flow(129), problems).ShouldBeNull();
        problems.ShouldHaveSingleItem().ShouldContain("nests deeper than 128");
    }

    [Test]
    [Arguments(128, false, null)]
    [Arguments(129, false, "nests deeper than 128")]
    [Arguments(128, true, "no preceding anchor")]
    [Arguments(129, true, "no preceding anchor")]
    public void C2860_Flow_checks_alias_order_and_expanded_depth(int depth, bool aliasFirst, string? error)
    {
        // The root and fix mappings, anchored sequence and its scalar account for four levels.
        const string template = "  template: &v [ok]\n";
        var data = $"  data: {new string('[', depth - 4)}*v{new string(']', depth - 4)}\n";
        var yaml = "name: feature\nstages: [build]\nfix:\n" + (aliasFirst ? data + template : template + data);
        var problems = new List<string>();
        var flow = FlowParser.Parse("feature.yaml", yaml, problems);

        if (error is not null)
        {
            flow.ShouldBeNull();
            problems.ShouldHaveSingleItem().ShouldContain(error);
            return;
        }

        problems.ShouldBeEmpty();
        var node = flow.ShouldNotBeNull().Fix!["data"];
        for (var level = 3; level < depth; level++)
            node = node!.AsArray().Single();
        node!.GetValue<string>().ShouldBe("ok");
    }

    [Test]
    public void Flow_files_parse_with_review_kinds_and_keep_phase_5_fields()
    {
        var problems = new List<string>();
        var feature = FlowParser.Parse("feature.yaml", FlowFixtures.Feature, problems);

        problems.ShouldBeEmpty();
        feature.ShouldNotBeNull();
        (feature.Name, feature.Default, feature.Stages.Count).ShouldBe(("feature", true, 7));
        feature.Stages.Select(s => (s.Id, s.Review)).ShouldBe([
            ("shape", null), ("architecture", FlowReviewKinds.Architecture), ("ui", FlowReviewKinds.Ui), ("build", null),
            ("code", FlowReviewKinds.Code), ("merge", null), ("staging", null)]);
        var architecture = feature.Stage("architecture")!;
        (architecture.Otherwise, architecture.Sla, architecture.Approvers!.Users.Single()).ShouldBe(("agent", TimeSpan.FromHours(4), FlowFixtures.ArchitectUser));
        feature.Stage("ui")!.Advisory.ShouldBeTrue();
        feature.Stage("staging")!.Extras!["environment"]!.GetValue<string>().ShouldBe("staging");
        // Line endings do not change a revision (a CRLF checkout pins the same flow).
        feature.Revision.ShouldBe(FlowParser.Revision(FlowFixtures.Feature.Replace("\r\n", "\n").Replace("\n", "\r\n")));
    }

    [Test]
    public void Invalid_flow_files_are_problems_never_silently_used()
    {
        static List<string> ProblemsOf(string file, string yaml)
        {
            var problems = new List<string>();
            FlowParser.Parse(file, yaml, problems).ShouldBeNull();
            return problems;
        }

        ProblemsOf("feature.yaml", "name: other\nstages: [build]").ShouldContain(p => p.Contains("must match the file name"));
        ProblemsOf("feature.yaml", "name: feature\nstagez: [build]").ShouldContain(p => p.Contains("unknown key 'stagez'"));
        ProblemsOf("feature.yaml", "name: feature\nstages:\n  - id: code\n    require-person:\n      paths: [x]").ShouldContain(p => p.Contains("architecture review stage only"));
        ProblemsOf("feature.yaml", "name: feature\nstages:\n  - id: ui\n    review: ui\n    advisory: false").ShouldContain(p => p.Contains("advisory only"));
        ProblemsOf("feature.yaml", "name: feature\nstages: [build, build]").ShouldContain(p => p.Contains("used 2 times"));
        ProblemsOf("feature.yaml", "name: feature\nstages: [\"Build\"]").ShouldContain(p => p.Contains("lowercase"));
        ProblemsOf("feature.yaml", "name: feature\nstages: [build").ShouldContain(p => p.Contains("not valid YAML"));
    }

    [Test]
    public void Match_hints_pick_the_flow_and_a_tie_or_no_hit_uses_the_default_flow_unsure()
    {
        var set = FlowFixtures.Set();

        var feature = FlowClassifier.Score(set, Facts("Add a lease feature", ["src/Lease.cs"]));
        (feature.Flow, feature.Source, feature.Unsure).ShouldBe(("feature", FlowSources.Rules, false));
        feature.Reason.ShouldContain("title has 'add'");

        var hotfix = FlowClassifier.Score(set, Facts("Urgent: login loops", ["src/Login.cs"], "hotfix"));
        (hotfix.Flow, hotfix.Source).ShouldBe(("hotfix", FlowSources.Rules));
        hotfix.Reason.ShouldContain("label hotfix");

        var unsure = FlowClassifier.Score(set, Facts("Tidy the docs", ["docs/guide.md"]));
        (unsure.Flow, unsure.Source, unsure.Unsure).ShouldBe(("feature", FlowSources.Default, true));
        unsure.Reason.ShouldContain("using the default flow 'feature'");

        var labelled = FlowClassifier.LabelOverride(set, ["flow:hotfix"], []);
        (labelled!.Flow, labelled.Source).ShouldBe(("hotfix", FlowSources.Label));
        var notes = new List<string>();
        FlowClassifier.LabelOverride(set, ["flow:nope"], notes).ShouldBeNull();
        notes.ShouldHaveSingleItem().ShouldContain("names no flow");
    }

    [Test]
    public void A_docs_only_change_skips_the_architecture_and_ui_stages()
    {
        var flow = FlowFixtures.Set().Find("feature")!;
        var strip = FlowStripBuilder.Build(flow, FlowSources.Default, "r", true, Facts("Tidy the docs", ["docs/guide.md"]),
            State(ReviewRunStatus.Running));

        Of(strip, "architecture").State.ShouldBe(FlowStageStates.Skipped);
        Of(strip, "ui").State.ShouldBe(FlowStageStates.Skipped);
        (Of(strip, "shape").State, Of(strip, "build").State, Of(strip, "code").State).ShouldBe(
            (FlowStageStates.Done, FlowStageStates.Done, FlowStageStates.Current));
        Of(strip, "staging").ShouldSatisfyAllConditions(s => s.State.ShouldBe(FlowStageStates.NotReached), s => s.Detail.ShouldBe("after merge"));
        (strip.Current, strip.WaitingOnPerson, strip.Unsure).ShouldBe(("code", false, true));
    }

    [Test]
    public void A_require_person_path_waits_for_an_approver_and_otherwise_an_agent_review_lets_it_proceed()
    {
        var flow = FlowFixtures.Set().Find("feature")!;
        var migration = Facts("Add lease table", ["src/Data/Migrations/20261212_Lease.cs", "src/Lease.cs"]);
        var waiting = FlowStripBuilder.Build(flow, FlowSources.Rules, "r", false, migration, State(ReviewRunStatus.Running));
        Of(waiting, "architecture").ShouldSatisfyAllConditions(
            s => s.State.ShouldBe(FlowStageStates.Waiting), s => s.WaitingOn.ShouldBe("@th237.arch"), s => s.Detail!.ShouldContain("Migrations"));
        (waiting.Current, waiting.WaitingOnPerson).ShouldBe(("architecture", true));

        var approved = FlowStripBuilder.Build(flow, FlowSources.Rules, "r", false, migration, State(ReviewRunStatus.Running,
            new FlowArchitectureFact("architecture", ArchitectureReviewers.Person, ArchitectureDecisions.Approved, "th237.arch", DateTime.UtcNow, "abc123def4567", null)));
        Of(approved, "architecture").Detail!.ShouldContain("approved by th237.arch at plan revision abc123def4");
        approved.Current.ShouldBe("code");

        var plain = Facts("Add lease", ["src/Lease.cs"]);
        var pending = FlowStripBuilder.Build(flow, FlowSources.Rules, "r", false, plain, State(ReviewRunStatus.Running));
        Of(pending, "architecture").State.ShouldBe(FlowStageStates.Current);
        var agent = FlowStripBuilder.Build(flow, FlowSources.Rules, "r", false, plain, State(ReviewRunStatus.Running,
            new FlowArchitectureFact("architecture", ArchitectureReviewers.Agent, ArchitectureDecisions.Approved, "agent", DateTime.UtcNow, null, "Fits.")));
        Of(agent, "architecture").ShouldSatisfyAllConditions(s => s.State.ShouldBe(FlowStageStates.Done), s => s.Detail!.ShouldContain("agent architecture review"));
        var concerns = FlowStripBuilder.Build(flow, FlowSources.Rules, "r", false, plain, State(ReviewRunStatus.Running,
            new FlowArchitectureFact("architecture", ArchitectureReviewers.Agent, ArchitectureDecisions.ChangesRequested, "agent", DateTime.UtcNow, null, "Two caches.")));
        Of(concerns, "architecture").State.ShouldBe(FlowStageStates.Waiting);
    }

    [Test]
    public void A_ui_stage_is_advisory_and_never_blocks_the_merge()
    {
        var flow = FlowFixtures.Set().Find("feature")!;
        var facts = Facts("Add lease page", ["client/src/Lease.tsx"]);
        var strip = FlowStripBuilder.Build(flow, FlowSources.Rules, "r", false, facts, State(ReviewRunStatus.Approved,
            new FlowArchitectureFact("ui", ArchitectureReviewers.Person, ArchitectureDecisions.ChangesRequested, "th237.dana", DateTime.UtcNow, null, "Spacing.")));

        Of(strip, "ui").ShouldSatisfyAllConditions(s => s.State.ShouldBe(FlowStageStates.Done), s => s.Advisory.ShouldBeTrue(),
            s => s.Detail!.ShouldContain("never blocks"));
        (Of(strip, "code").State, Of(strip, "merge").State, strip.Current).ShouldBe((FlowStageStates.Done, FlowStageStates.Current, "merge"));
        strip.Stages.Where(s => s.Review == FlowReviewKinds.Ui).ShouldAllBe(s => s.State != FlowStageStates.Waiting && s.State != FlowStageStates.Failed);
    }

    [Test]
    public void The_code_stage_follows_the_review_run()
    {
        var flow = FlowFixtures.Set().Find("hotfix")!;
        var facts = Facts("Urgent fix", ["src/Login.cs"], "hotfix");
        string CodeState(FlowChangeState state) => Of(FlowStripBuilder.Build(flow, FlowSources.Label, "r", false, facts, state), "code").State;

        CodeState(FlowChangeState.Nothing).ShouldBe(FlowStageStates.NotReached);
        CodeState(State(ReviewRunStatus.Queued)).ShouldBe(FlowStageStates.Current);
        CodeState(State(ReviewRunStatus.AwaitingFixes) with { OpenFindings = 2 }).ShouldBe(FlowStageStates.Failed);
        CodeState(State(ReviewRunStatus.AtGate) with { GateWaitingOn = "@th237.bob" }).ShouldBe(FlowStageStates.Waiting);
        CodeState(State(ReviewRunStatus.Approved)).ShouldBe(FlowStageStates.Done);
        CodeState(State(ReviewRunStatus.Merged) with { Merged = true }).ShouldBe(FlowStageStates.Done);
        var gate = FlowStripBuilder.Build(flow, FlowSources.Label, "r", false, facts, State(ReviewRunStatus.AtGate) with { GateWaitingOn = "@th237.bob" });
        (gate.Current, gate.WaitingOnPerson, Of(gate, "code").WaitingOn).ShouldBe(("code", true, "@th237.bob"));
        var closed = FlowStripBuilder.Build(flow, FlowSources.Label, "r", false, facts, State(ReviewRunStatus.Closed) with { Closed = true });
        Of(closed, "merge").State.ShouldBe(FlowStageStates.Failed);
    }

    [Test]
    public void A_pinned_flow_round_trips_through_its_stored_json()
    {
        var flow = FlowFixtures.Set().Find("feature")! with { Location = ".antiphon/flows/feature.yaml", Sha = "base1" };
        var row = new ChangeFlow { DefinitionJson = JsonSerializer.Serialize(flow, FlowService.Json), Title = "t" };

        var back = FlowService.Definition(row);

        (back.Name, back.Revision, back.Layer, back.Location, back.Sha).ShouldBe((flow.Name, flow.Revision, flow.Layer, flow.Location, flow.Sha));
        back.Stages.Select(s => (s.Id, s.Review, s.Advisory, s.Sla)).ShouldBe(flow.Stages.Select(s => (s.Id, s.Review, s.Advisory, s.Sla)));
        back.Stage("architecture")!.RequirePerson!.Paths.ShouldBe(["**/Migrations/**"]);
        back.Stage("staging")!.Extras!.ContainsKey("environment").ShouldBeTrue();
        FlowService.Definition(new ChangeFlow { DefinitionJson = "{not json" }).Name.ShouldBe(FlowCatalog.BuiltinFlow.Name);
    }

    [Test]
    public void Planned_paths_and_approver_teams_are_read_as_written()
    {
        FlowRules.PlannedPaths("Edit `server/Domain/Card.cs` and server/Migrations/x.cs; see https://example.com/a/b.")
            .ShouldBe(["server/Domain/Card.cs", "server/Migrations/x.cs"]);
        var stage = new FlowStage("architecture", null, FlowReviewKinds.Architecture, null, null, "agent", new FlowApprovers(["platform"], []), null, false, null);
        FlowService.CanApprove(stage, new ReviewViewer("dana", null, ["acme/platform"]), "erin").ShouldBeTrue();
        FlowService.CanApprove(stage, new ReviewViewer("frank", null, ["acme/web"]), "erin").ShouldBeFalse();
        var open = stage with { Approvers = null };
        FlowService.CanApprove(open, new ReviewViewer("erin", null, []), "erin").ShouldBeFalse();
        FlowService.CanApprove(open, new ReviewViewer("frank", null, []), "erin").ShouldBeTrue();
    }

    private static FlowChangeState State(ReviewRunStatus status, params FlowArchitectureFact[] architecture) =>
        new(null, null, true, status == ReviewRunStatus.Merged, status == ReviewRunStatus.Closed, status, ReviewStage.Review, 0, null, architecture);

    private static FlowStageDto Of(FlowStripDto strip, string id) => strip.Stages.Single(s => s.Id == id);
}
