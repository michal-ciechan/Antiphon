using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #172: the context-plan node decides per file what the shared reviewer pack holds besides the diff (full, snippet,
/// summary or skip) from file classes, references to the changed code, the checks' declared files and earlier runs' reads.
/// </summary>
[Category("Unit")]
public class ReviewContextPlanTests
{
    private static readonly string[] Production = ["src/Billing/Invoice.cs", "src/Billing/Ledger.cs", "src/Billing/Tax.cs"];
    private const string NewTest = "tests/Billing.Tests/TaxTests.cs";
    private const string Consumer = "src/Reports/TaxReport.cs";
    private const string Neighbour = "src/Billing/Currency.cs";
    private const string Declared = "src/Rates/Rates.cs";

    /// <summary>
    /// The issue's PR: 218 approval snapshots (over the pack diff budget), 3 production files and 1 new test. The plan holds every
    /// changed production file and the test in full, summarises the snapshots, holds the consumer's units that call the changed
    /// method, skips the folder neighbour, and gives every file a reason and the rule that chose it.
    /// </summary>
    [Test]
    public async Task A_218_snapshot_PR_holds_every_changed_production_file_and_its_new_test_in_full_and_summarises_the_snapshots()
    {
        using var world = new PlanWorld();
        var walk = world.Walk();

        var result = await ReviewContextPlanSteps.PlanAsync(walk, walk.Workflow.Node("context-plan")!, new(), CancellationToken.None);

        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        var plan = result.Output.ShouldBeOfType<ReviewContextPlanOutput>();
        plan.Mode.ShouldBe("rules");
        var ledger = plan.PlanLedger.ToDictionary(e => e.Path);
        foreach (var path in Production)
            (ledger[path].Decision, ledger[path].By).ShouldBe((ReviewContextPlanDecision.Full, ReviewContextPlanner.RuleChangedProduction), path);
        (ledger[NewTest].Decision, ledger[NewTest].By).ShouldBe((ReviewContextPlanDecision.Full, ReviewContextPlanner.RuleChangedTest));
        var snapshots = plan.PlanLedger.Where(e => e.Class == ReviewFileClass.Snapshot).ToList();
        snapshots.Count.ShouldBe(218);
        snapshots.ShouldAllBe(e => e.Decision == ReviewContextPlanDecision.Summary && e.By == ReviewContextPlanner.RuleSummarisedClass);
        (ledger[Consumer].Decision, ledger[Consumer].Role).ShouldBe((ReviewContextPlanDecision.Snippet, ReviewContextPlanRoles.Consumer));
        ledger[Consumer].Reason.ShouldContain("names RoundTax");
        ledger[Consumer].Units.ShouldNotBeNull().ShouldContain(u => u.Name.EndsWith("Render", StringComparison.Ordinal));
        (ledger[Neighbour].Decision, ledger[Neighbour].By).ShouldBe((ReviewContextPlanDecision.Skip, ReviewContextPlanner.RuleRelated));
        (ledger[Declared].Decision, ledger[Declared].Role).ShouldBe((ReviewContextPlanDecision.Full, ReviewContextPlanRoles.Declared));

        plan.PlanLedger.ShouldAllBe(e => e.Reason.Length > 0 && e.By.Length > 0, "every file has a reason and the rule that chose it");
        plan.PlanLedger.Select(e => (ReviewFileClassifier.Rank(e.Class), e.Path)).ShouldBe(
            plan.PlanLedger.Select(e => (ReviewFileClassifier.Rank(e.Class), e.Path)).OrderBy(k => k.Item1).ThenBy(k => k.Path, StringComparer.Ordinal),
            "the ledger is in the shared section's order: class, then path");
        plan.SharedTokens.ShouldBeLessThanOrEqualTo(plan.BudgetTokens);
        result.Summary.ShouldStartWith("Context plan (rules): 5 full, 1 snippet, 218 summary, 1 skip;");
    }

    /// <summary>
    /// The shared section sits in the shared prefix: every group's pack starts with the same bytes, holding the production files
    /// and the test in full and the snapshots as one line; a file only one group's checks declared is in that group's tail only.
    /// </summary>
    [Test]
    public async Task The_shared_section_is_byte_identical_across_the_groups_and_a_group_only_file_goes_in_its_tail()
    {
        using var world = new PlanWorld();
        var walk = world.Walk();
        var plan = (await ReviewContextPlanSteps.PlanAsync(walk, walk.Workflow.Node("context-plan")!, new(), CancellationToken.None))
            .Output.ShouldBeOfType<ReviewContextPlanOutput>();
        walk.Run.Nodes.Add(new ReviewNodeExecution
        {
            NodeId = "context-plan", Kind = ReviewNodeKind.Decision, Status = ReviewNodeStatus.Succeeded, Iteration = 1, Sequence = 3,
            OutputJson = ReviewWalk.ToJson(plan),
        });
        ReviewContextPlanSteps.PlanOf(walk).ShouldNotBeNull().PlanLedger.Count.ShouldBe(plan.PlanLedger.Count);

        ReviewGroup[] groups =
        [
            new("security", ["security"], false, "deep", 100), new("data-loss", ["data-loss"], false, "deep", 100),
            new("deep", ["rates"], false, "deep", 100),
        ];
        var checks = (await walk.ChecksAsync(CancellationToken.None)).Checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var scope = await walk.ScopeAsync(CancellationToken.None);
        var spans = new List<ReviewPromptSpan>();
        var (prefix, _, packDiff) = ReviewSelectionSteps.Prefix(walk, scope, await walk.DiffAsync(scope, CancellationToken.None), [], null, [], spans,
            includeDiff: true, checks.Values.ToList());
        var planPack = await ReviewContextPlanPack.BuildAsync(walk, plan, groups, CancellationToken.None);
        var reversed = await ReviewContextPlanPack.BuildAsync(walk, plan, groups.Reverse().ToList(), CancellationToken.None);
        reversed.Shared.ShouldBe(planPack.Shared, "the shared section does not depend on the groups' order");
        prefix += planPack.Shared;

        var packs = new List<string>();
        foreach (var group in groups)
            packs.Add((await ReviewSelectionSteps.ComposePackAsync(walk, group, checks, prefix, spans, "policy", null, 4_000, CancellationToken.None,
                packDiff, planPack)).Content);

        packs.Select(p => p[..prefix.Length]).Distinct(StringComparer.Ordinal).Count().ShouldBe(1, "the shared section is the same bytes in every pack");
        var shared = planPack.Shared;
        foreach (var path in Production.Append(NewTest))
        {
            shared.ShouldContain($"\n### {path} (", Case.Sensitive, path);
            shared.ShouldContain(world.Files[path].TrimEnd(), Case.Sensitive, $"{path} is in the pack in full");
        }

        shared.ShouldContain("- 218 snapshot/fixture files changed: summarised");
        shared.ShouldNotContain("IntegrationTests/Approvals/Case001");
        shared.ShouldContain($"### {Consumer} (production, consumer; snippet)");
        shared.ShouldContain("TaxReport.Render");
        shared.ShouldNotContain($"### {Declared}", Case.Sensitive, "only the deep group's check declared it");
        packs[2][prefix.Length..].ShouldContain("## Context for these checks (context plan)");
        packs[2][prefix.Length..].ShouldContain(world.Files[Declared].TrimEnd());
        packs[0].ShouldNotContain(world.Files[Declared].TrimEnd());
        planPack.Held.ShouldContain(Declared);
    }

    [Test]
    public void What_does_not_fit_the_shared_budget_is_summarised_and_says_so()
    {
        ReviewContextPlanEntry Full(string path, string role, ReviewFileClass kind, int tokens) =>
            new(path, kind, role, ReviewContextPlanDecision.Full, "why", tokens, "rule:x");
        var (entries, used, over) = ReviewContextPlanner.Fill(
        [
            Full("src/z/Consumer.cs", ReviewContextPlanRoles.Consumer, ReviewFileClass.Production, 600),
            Full("tests/ATests.cs", ReviewContextPlanRoles.Changed, ReviewFileClass.Test, 300),
            Full("src/A.cs", ReviewContextPlanRoles.Changed, ReviewFileClass.Production, 500),
        ], 1_000);

        (used, over).ShouldBe((800, 1));
        var dropped = entries.Single(e => e.Path == "src/z/Consumer.cs");
        dropped.Decision.ShouldBe(ReviewContextPlanDecision.Summary, "changed production and tests fill the budget first");
        dropped.Reason.ShouldContain("over the shared budget (Review:ContextPlan:SharedTokenBudget 1000, 800 used), summarised");
        dropped.By.ShouldBe("rule:x+budget");
        entries.Select(e => e.Path).ShouldBe(["src/A.cs", "src/z/Consumer.cs", "tests/ATests.cs"], "class, then path");
    }

    /// <summary>
    /// The model mode makes one decision call with the file list, signatures and the rules' reasons (no file bodies) and may change
    /// only what no hard rule settled.
    /// </summary>
    [Test]
    public async Task Model_mode_asks_one_decision_call_about_the_open_files_and_keeps_the_hard_rules()
    {
        using var world = new PlanWorld(ReviewContextPlanMode.Model);
        world.Decisions.Pick("file_2", "full", DecisionQuestionKind.Choice).Pick("file_1", "skip", DecisionQuestionKind.Choice);
        var walk = world.Walk();

        var result = await ReviewContextPlanSteps.PlanAsync(walk, walk.Workflow.Node("context-plan")!, new(), CancellationToken.None);

        var plan = result.Output.ShouldBeOfType<ReviewContextPlanOutput>();
        world.Decisions.Requests.Count.ShouldBe(1);
        var request = world.Decisions.Requests.Single();
        request.Questions.Select(q => q.Kind).Distinct().ShouldBe([DecisionQuestionKind.Choice]);
        request.Questions.Count.ShouldBe(3, "the consumer, the neighbour and the declared file; every changed file was settled by a hard rule");
        request.State.ShouldContain(Consumer);
        request.State.ShouldContain("changed Tax.RoundTax");
        request.State.ShouldContain("218 snapshot/fixture files");
        request.State.ShouldContain("member TaxReport.Render");
        request.State.ShouldNotContain("Math.Round(amount, 2)", Case.Sensitive, "signatures and reasons, not file bodies");
        var ledger = plan.PlanLedger.ToDictionary(e => e.Path);
        (ledger[Consumer].Decision, ledger[Consumer].By).ShouldBe((ReviewContextPlanDecision.Skip, ReviewContextPlanner.ByModel));
        (ledger[Neighbour].Decision, ledger[Neighbour].By).ShouldBe((ReviewContextPlanDecision.Full, ReviewContextPlanner.ByModel));
        ledger[Neighbour].Reason.ShouldStartWith("model chose full (the rules said skip:");
        ledger[Declared].By.ShouldBe(ReviewContextPlanner.RuleDeclared, "no answer keeps the rule");
        foreach (var path in Production)
            ledger[path].By.ShouldBe(ReviewContextPlanner.RuleChangedProduction);
        (plan.Chain, plan.ModelAdjusted).ShouldBe(("decisions-default", 2));
        result.Usage.ShouldNotBeNull().InputTokens.ShouldBeGreaterThan(0);
    }

    [Test]
    public async Task Off_by_default_and_an_eval_variant_turns_it_on_for_its_run()
    {
        using var world = new PlanWorld(ReviewContextPlanMode.Off);
        var off = await ReviewContextPlanSteps.PlanAsync(world.Walk(), world.Walk().Workflow.Node("context-plan")!, new(), CancellationToken.None);
        off.Kind.ShouldBe(NodeResultKind.Skipped);
        new ReviewContextPlanSettings().Mode.ShouldBe(ReviewContextPlanMode.Off);

        var overrides = new ReviewEvalVariantDefinition { ContextPlanMode = "rules" }.RunOverrides().ShouldNotBeNull();
        var walk = world.Walk(overrides);
        var on = await ReviewContextPlanSteps.PlanAsync(walk, walk.Workflow.Node("context-plan")!, new(), CancellationToken.None);
        on.Kind.ShouldBe(NodeResultKind.Succeeded);
        on.Output.ShouldBeOfType<ReviewContextPlanOutput>().Mode.ShouldBe("rules");
        new ReviewContextPlanSettingsValidator().Validate(null, new ReviewContextPlanSettings { SharedTokenBudget = 10 }).Failed.ShouldBeTrue();
    }

    /// <summary>
    /// A file a reviewer opened (its transcript's Read) that the pack did not hold is recorded for the run, and the next run's
    /// plan takes it as a candidate with that reason.
    /// </summary>
    [Test]
    public async Task A_file_reviewers_opened_outside_the_pack_is_recorded_and_becomes_a_candidate_on_the_next_run()
    {
        const string hydrator = "src/Cache/Hydrator.cs";
        using var world = new PlanWorld();
        var cwd = @"C:\work\antiphon-review-cli\run-1";
        var transcript = "{\"type\":\"antiphon_transcript_snapshot\",\"status\":\"final\"}\n"
            + "{\"type\":\"system\",\"subtype\":\"init\",\"cwd\":\"" + cwd.Replace(@"\", @"\\") + "\"}\n"
            + "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"t1\",\"name\":\"Read\",\"input\":{\"file_path\":\""
            + (cwd + @"\src\Cache\Hydrator.cs").Replace(@"\", @"\\") + "\"}},"
            + "{\"type\":\"tool_use\",\"id\":\"t2\",\"name\":\"Read\",\"input\":{\"file_path\":\"" + (cwd + @"\src\Billing\Tax.cs").Replace(@"\", @"\\") + "\"}}]}}\n";
        var known = world.Files.Keys.Concat(Production).ToHashSet(StringComparer.Ordinal);
        var firstRun = Guid.NewGuid();
        var plan = new ReviewContextPlanOutput("rules", 40_000, 900,
            [new("src/Billing/Tax.cs", ReviewFileClass.Production, ReviewContextPlanRoles.Changed, ReviewContextPlanDecision.Full, "changed", 900, "rule:changed-production")]);

        var rows = ReviewContextReadRecorder.Rows(firstRun, 1, "acme/widgets", DateTime.UtcNow, [("deep", transcript)], known,
            new HashSet<string>(StringComparer.Ordinal), plan);

        rows.Select(r => (r.Path, r.Reads, r.InPack, r.PlanDecision)).OrderBy(r => r.Path, StringComparer.Ordinal).ShouldBe(
            [("src/Billing/Tax.cs", 1, true, "full"), (hydrator, 1, false, (string?)null)]);
        var history = ReviewContextReadStore.Missed(rows, Guid.NewGuid(), 1, 20);
        history.Select(h => (h.Path, h.Runs)).ShouldBe([(hydrator, 1)], "only the file the pack did not hold is a candidate");

        var walk = world.Walk();
        var scope = await walk.ScopeAsync(CancellationToken.None);
        var settings = new ReviewContextPlanSettings { Mode = ReviewContextPlanMode.Rules };
        var candidates = await ReviewContextPlanSteps.GatherAsync(walk, scope, ReviewDiffAnchors.Sections(await walk.DiffAsync(scope, CancellationToken.None)),
            ReviewFileClassifier.Default, [], settings, history, CancellationToken.None);
        var entry = ReviewContextPlanner.Rules(candidates, ReviewFileClassifier.Default, settings).Single(e => e.Path == hydrator);
        (entry.Role, entry.Decision, entry.By).ShouldBe((ReviewContextPlanRoles.History, ReviewContextPlanDecision.Full, ReviewContextPlanner.RuleHistory));
        entry.Reason.ShouldContain("opened by reviewers in 1 earlier run while not in their pack");
    }

    /// <summary>The plan ledger is on the execution DTO and in the run trace, with a reason per file.</summary>
    [Test]
    public void The_ledger_is_on_the_execution_and_in_the_trace()
    {
        var now = DateTime.UtcNow;
        var plan = new ReviewContextPlanOutput("rules", 40_000, 1_200,
        [
            new("src/A.cs", ReviewFileClass.Production, ReviewContextPlanRoles.Changed, ReviewContextPlanDecision.Full,
                "production file, changed in this scope", 1_200, ReviewContextPlanner.RuleChangedProduction),
            new("Approvals/A.verified.txt", ReviewFileClass.Snapshot, ReviewContextPlanRoles.Changed, ReviewContextPlanDecision.Summary,
                "snapshot/fixture file, changed (+1 -0); summarised", 24, ReviewContextPlanner.RuleSummarisedClass),
        ]);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), StartedAt = now, UpdatedAt = now, Subject = new ReviewSubject { Repo = "acme/widgets", Title = "t" },
            Iterations = [new ReviewIteration { Iteration = 1, StartedAt = now, Trigger = "opened" }],
        };
        var node = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "context-plan", Iteration = 1, Sequence = 1, Kind = ReviewNodeKind.Decision,
            Status = ReviewNodeStatus.Succeeded, StartedAt = now, CompletedAt = now, Summary = plan.Describe(),
            OutputJson = NodeDecisionFields.StoredOutput(ReviewNodeKind.Decision, plan, null),
        };
        run.Nodes.Add(node);

        var dto = ReviewService.ToDto(node).ContextPlan.ShouldNotBeNull();
        dto.PlanLedger.Select(e => (e.Path, e.Decision, e.By)).ShouldBe(
            [("src/A.cs", ReviewContextPlanDecision.Full, ReviewContextPlanner.RuleChangedProduction),
             ("Approvals/A.verified.txt", ReviewContextPlanDecision.Summary, ReviewContextPlanner.RuleSummarisedClass)]);

        var span = ReviewTraceMapper.Map(run, now).Spans.Single(s => s.Attributes.Any(a => a.Key == "antiphon.node.id" && Equals(a.Value, "context-plan")));
        var attributes = span.Attributes.ToDictionary(a => a.Key, a => a.Value);
        attributes["antiphon.context_plan.mode"].ShouldBe("rules");
        attributes["antiphon.context_plan.full"].ShouldBe(1L);
        attributes["antiphon.context_plan.summary"].ShouldBe(1L);
        attributes["antiphon.context_plan.ledger"].ShouldBeOfType<string[]>().ShouldBe(
        [
            "full src/A.cs: production file, changed in this scope (1200 tokens, rule:changed-production)",
            "summary Approvals/A.verified.txt: snapshot/fixture file, changed (+1 -0); summarised (24 tokens, rule:summarised-class)",
        ]);
        ReviewService.ToDto(new ReviewNodeExecution { NodeId = "packs", OutputJson = "{\"prefixHash\":\"x\"}" }).ContextPlan.ShouldBeNull();
    }

    /// <summary>The eval columns: reads (held, missed), reads avoided against the baseline, plan quality, pack and cache tokens.</summary>
    [Test]
    public void The_eval_reads_avoided_recall_noise_and_cost_columns_are_computed()
    {
        static ReviewContextRead Row(string path, int reads, bool inPack, string? decision = null) =>
            new() { Path = path, Reads = reads, InPack = inPack, PlanDecision = decision };
        var baseline = ReviewEvalContextUse.From([Row("src/Tax.cs", 6, false), Row("src/Model.cs", 3, false), Row("src/Mapper.cs", 2, false)],
            86_000, 0, 258_000, 300_000);
        var planned = ReviewEvalContextUse.From([Row("src/Mapper.cs", 1, true, "snippet"), Row("src/Other.cs", 1, false, "skip")],
            40_000, 80_000, 40_000, 150_000);

        (baseline.Reads, baseline.HeldReads, baseline.MissedReads, baseline.PlanSkipShare).ShouldBe((11, 0, 11, 0.0));
        (planned.Reads, planned.HeldReads, planned.MissedReads, planned.OpenedSkipped, planned.PlanSkipShare).ShouldBe((2, 1, 1, 1, 0.5));
        planned.ReadsRecorded.ShouldBeTrue();

        var @case = new ReviewEvalCase { Name = "snapshots" };
        @case.Expect.MustFind.Add(new ReviewEvalFindingExpectation { File = "src/Tax.cs" });
        var state = new ReviewEvalRunState(Guid.NewGuid(), ReviewRunStatus.AwaitingFixes, [], [],
            [new ReviewEvalFinding("F1", "src/Tax.cs", 10, ReviewSeverity.Major, "converter throws", "body", true)], 0.42m);
        var score = ReviewEvals.Score(@case, state) with { Context = planned };
        (score.Recall, score.Noise, score.CostUsd).ShouldBe((1.0, 0, 0.42m));
        var summary = ReviewEvals.Summarise("e2", "golden", [score]);
        summary.Context.ShouldNotBeNull().Reads.ShouldBe(2);

        var comparison = ReviewEvalComparisons.Build("golden", ["snapshots"],
        [
            new("e1", "baseline", false, null, [new("snapshots", 1, score with { Context = baseline, CostUsd = 0.9m })]),
            new("e2", "context-plan", false, null, [new("snapshots", 1, score)]),
        ]);
        var (before, after) = (comparison.Columns[0], comparison.Columns[1]);
        (before.Reads.Mean, after.Reads.Mean).ShouldBe((11.0, 2.0));
        (before.ReadsAvoided, after.ReadsAvoided).ShouldBe((0.0, 9.0));
        (after.HeldReads.Mean, after.MissedReads.Mean, after.PlanSkipShare.Mean).ShouldBe((1.0, 1.0, 0.5));
        (before.FirstRequestTokens.Mean, after.FirstRequestTokens.Mean).ShouldBe((86_000.0, 40_000.0));
        (after.CacheReadTokens.Mean, after.CacheWriteTokens.Mean).ShouldBe((80_000.0, 40_000.0));
        (after.Recall.Mean, after.Noise.Mean, before.CostUsd.Mean, after.CostUsd.Mean).ShouldBe((1.0, 0.0, 0.9, 0.42));
        comparison.Cases.Single().Cells[1].Runs.Single().Context.ShouldBe(planned);
    }

    private sealed class PlanWorld : IDisposable
    {
        private readonly ServiceProvider _services;

        public ScriptedCodeHost Host { get; } = new();
        public ScriptedDecisions Decisions { get; } = new();
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        public PlanWorld(ReviewContextPlanMode mode = ReviewContextPlanMode.Rules)
        {
            Host.Capabilities = Host.Capabilities with { CanReadFiles = true };
            var snapshots = Enumerable.Range(1, 218).Select(i => $"IntegrationTests/Approvals/Case{i:000}.verified.txt").ToList();
            Files["src/Billing/Tax.cs"] = "namespace Billing;\n\npublic class Tax\n{\n    public decimal RoundTax(decimal amount) => Math.Round(amount, 2);\n}\n";
            Files["src/Billing/Invoice.cs"] = "namespace Billing;\n\npublic class Invoice\n{\n    public decimal TotalWithTax(decimal net) => net * 1.2m;\n}\n";
            Files["src/Billing/Ledger.cs"] = "namespace Billing;\n\npublic class Ledger\n{\n    public void PostEntries(int count) { }\n}\n";
            Files[NewTest] = "namespace Billing.Tests;\n\npublic class TaxTests\n{\n    public void Rounds_to_cents() { new Billing.Tax().RoundTax(1.005m); }\n}\n";
            Files[Consumer] = "namespace Reports;\n\npublic class TaxReport\n{\n    public string Render(Billing.Tax tax) => tax.RoundTax(10m).ToString();\n\n"
                + "    public string Title() => \"Tax\";\n}\n";
            Files[Neighbour] = "namespace Billing;\n\npublic class Currency\n{\n    public string Code() => \"GBP\";\n}\n";
            Files[Declared] = "namespace Rates;\n\npublic class Rates\n{\n    public decimal Standard() => 0.2m;\n}\n";
            Files["src/Cache/Hydrator.cs"] = "namespace Cache;\n\npublic class Hydrator\n{\n    public void Load() { }\n}\n";
            foreach (var (path, text) in Files)
                Host.FileContents[("head", path)] = text;
            foreach (var (id, related) in new[] { ("security", ""), ("data-loss", ""), ("rates", $"relatedFiles: ['{Declared}']\n") })
                Host.FileContents[("base", $".antiphon/review/checks/{id}.md")] =
                    $"---\nid: {id}\ntitle: Check {id}\nseverity: major\n{related}---\n# @model: Check\nInspect {id}.\n";

            static string Section(string path, string added) =>
                $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -5 +5 @@\n-old\n+{added}\n";
            var diff = string.Concat(snapshots.Select(p => $"diff --git a/{p} b/{p}\n--- a/{p}\n+++ b/{p}\n@@ -1 +1 @@\n-a\n+{new string('s', 400)}\n"))
                + string.Concat(Production.Select(p => Section(p, Files[p].Split('\n')[4])))
                + $"diff --git a/{NewTest} b/{NewTest}\nnew file mode 100644\n--- /dev/null\n+++ b/{NewTest}\n@@ -0,0 +1,6 @@\n"
                + string.Concat(Files[NewTest].TrimEnd().Split('\n').Select(l => "+" + l + "\n"));
            Host.Open(7, "Tax rounding", "dev", "base", "head",
                snapshots.Select(p => new CodeHostChangedFile(p, CodeHostFileStatus.Modified, 1, 1))
                    .Concat(Production.Select(p => new CodeHostChangedFile(p, CodeHostFileStatus.Modified, 1, 1)))
                    .Append(new CodeHostChangedFile(NewTest, CodeHostFileStatus.Added, 6, 0)).ToList(),
                diff);

            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            var decisionSettings = new ReviewDecisionSettings();
            decisionSettings.Providers["fake"] = new() { Dialect = "scripted" };
            decisionSettings.Chains["decisions-default"] = [new() { Provider = "fake" }];
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(decisionSettings))
                .AddSingleton(new DecisionChain([Decisions], Options.Create(decisionSettings), TimeProvider.System, NullLogger<DecisionChain>.Instance))
                .AddSingleton(Options.Create(new ReviewPolicySettings { PackDiffTokenBudget = 6_000 }))
                .AddSingleton(Options.Create(new ReviewContextPlanSettings { Mode = mode }))
                .AddSingleton(Options.Create(new ReviewContextSelectionSettings()))
                .AddSingleton(new ReviewCheckCatalogue(Options.Create(new ReviewSettings { IncludeSeeds = false }), NullLogger<ReviewCheckCatalogue>.Instance))
                .AddSingleton(new CodeHostRouter([Host], Options.Create(hosts)))
                .AddSingleton<IReviewUnitSplitter, ReviewCSharpUnitSplitter>()
                .AddSingleton<IReviewUnitSplitter, ReviewTextUnitSplitter>()
                .BuildServiceProvider();
        }

        public ReviewWalk Walk(ReviewRunOverrides? overrides = null)
        {
            var workflow = ReviewWorkflowYaml.LoadDefault();
            var select = new ReviewNodeExecution
            {
                NodeId = "select", Kind = ReviewNodeKind.Decision, Status = ReviewNodeStatus.Succeeded, Iteration = 1, Sequence = 2,
                OutputJson = ReviewWalk.ToJson(new SelectOutput("fixture", [],
                    new[] { "security", "data-loss", "rates" }.Select(id => new CheckSelection(id, id, "", ReviewSeverity.Major, null, true, "")).ToList())),
            };
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = 1, Nodes = [select], RunOverrides = overrides?.ToJson(),
                Subject = new ReviewSubject
                {
                    Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, Title = "Tax rounding", AuthorLogin = "dev", BaseSha = "base", HeadSha = "head",
                },
            };
            return new ReviewWalk(_services, null!, null!, run, new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head", Trigger = "opened" },
                workflow, TimeProvider.System);
        }

        public void Dispose() => _services.Dispose();
    }
}
