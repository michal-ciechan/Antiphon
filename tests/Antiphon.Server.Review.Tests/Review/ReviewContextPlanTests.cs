using System.Reflection;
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
        // GitHub #274: the next run of the same pull request has both files; the held one stays in the history as held and used.
        var reads = rows.Select(r => new ReviewContextMapRead(r.RunId, r.Iteration, r.GroupKey, r.Repo, 7, r.Path, r.Reads, r.Greps, r.InPack,
            r.PlanDecision, r.CreatedAt)).ToList();
        var map = new ReviewContextMapSettings();
        var history = ReviewContextMap.History(reads, [], map, "acme/widgets", 7, Guid.NewGuid(), 1, DateTime.UtcNow, 20)
            .Where(h => h.Path == hydrator).ToList();
        history.Select(h => (h.Path, h.Runs, h.HeldRuns)).ShouldBe([(hydrator, 1, 0)]);
        ReviewContextMap.History(reads, [], map, "acme/widgets", 7, Guid.NewGuid(), 1, DateTime.UtcNow, 20).Single(h => h.Path == "src/Billing/Tax.cs")
            .HeldRuns.ShouldBe(1, "a file the pack held that a reviewer opened is kept as held and used");
        ReviewContextMap.History(reads, [], map, "acme/widgets", 8, Guid.NewGuid(), 1, DateTime.UtcNow, 20)
            .ShouldBeEmpty("one pull request's lookups are not repo-wide (MinPullRequests 2)");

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

    /// <summary>
    /// GitHub #172 follow-up: each reviewer group that misses the shared prefix in the prompt cache writes it again, so with 4 groups
    /// and no cross-group hit recorded the budget is RunTokenBudget over 4 cache writes (80k / 4 = 20k); SharedTokenBudget caps it;
    /// RunTokenBudget 0 keeps SharedTokenBudget; an observed hit rate counts only over enough calls. The summary gives the expected
    /// extra tokens per run for both the miss and the hit case.
    /// </summary>
    [Test]
    public void The_shared_budget_is_sized_by_the_reviewer_groups_and_the_summary_gives_the_extra_tokens_per_run()
    {
        var four = new ReviewContextPlanBudget(40_000, 80_000, 4);
        (four.ExpectedWrites, four.Tokens, four.SizedByGroups).ShouldBe((4.0, 20_000, true));
        four.Basis().ShouldBe("20000 tokens: Review:ContextPlan:RunTokenBudget 80000 over 4 expected cache writes of 4 groups");
        new ReviewContextPlanBudget(40_000, 80_000, 2).Tokens.ShouldBe(40_000, "SharedTokenBudget caps the budget");
        new ReviewContextPlanBudget(40_000, 0, 8).Tokens.ShouldBe(40_000, "RunTokenBudget 0 sizes by SharedTokenBudget alone");
        new ReviewContextPlanSettings().RunTokenBudget.ShouldBe(80_000);

        (four with { PrefixHitRate = 0.9, PrefixHitSamples = 2 }).Tokens.ShouldBe(20_000, "two later calls are not enough to assume the cache hits");
        var hitting = new ReviewContextPlanBudget(40_000, 40_000, 4) { PrefixHitRate = 0.9, PrefixHitSamples = 5 };
        (hitting.ExpectedWrites, hitting.Tokens).ShouldBe((1.3, 30_769), "one write plus three groups' 10% miss share");

        four.ExtraCost(19_800).ShouldBe("+19.8k tokens x 4 groups = 79.2k written to the prompt cache if the shared prefix misses across groups; "
            + "19.8k written and 59.4k read if it hits");
        hitting.ExtraCost(30_000).ShouldEndWith("; expected at the observed hit rate: 39.0k written and 81.0k read");

        var summary = new ReviewContextPlanOutput("rules", four.Tokens, 19_800, []) { Budget = four }.Describe();
        summary.ShouldStartWith("Context plan (rules): 0 full, 0 snippet, 0 summary, 0 skip; shared 19.8k of 20.0k tokens\n");
        summary.ShouldContain("\nBudget: 20.0k = RunTokenBudget 80.0k / 4 expected cache writes (4 groups; at most SharedTokenBudget 40.0k); "
            + "no cross-group prefix hit recorded in earlier runs, so every group is expected to write the shared section\n");
        summary.ShouldContain("\nExpected extra per run: +19.8k tokens x 4 groups = 79.2k written to the prompt cache");

        var (entries, _, over) = ReviewContextPlanner.Fill(
            [new("src/A.cs", ReviewFileClass.Production, ReviewContextPlanRoles.Changed, ReviewContextPlanDecision.Full, "why", 25_000, "rule:x")],
            four.Tokens, four.Basis());
        over.ShouldBe(1);
        entries.Single().Reason.ShouldContain(
            "over the shared budget (20000 tokens: Review:ContextPlan:RunTokenBudget 80000 over 4 expected cache writes of 4 groups, 0 used)");
        new ReviewContextPlanSettingsValidator().Validate(null, new ReviewContextPlanSettings { RunTokenBudget = 500 }).Failed.ShouldBeTrue();
        new ReviewContextPlanSettingsValidator().Validate(null, new ReviewContextPlanSettings { RunTokenBudget = 0 }).Succeeded.ShouldBeTrue();
    }

    /// <summary>
    /// GitHub #172 follow-up: the plan counts the groups the group node will form for the selected checks (here security and
    /// data-loss in their own groups, rates in a third) and divides RunTokenBudget by them before filling the shared section.
    /// </summary>
    [Test]
    public async Task The_plan_sizes_its_budget_by_the_groups_the_group_node_will_form()
    {
        using var world = new PlanWorld(runTokenBudget: 3_000, ownGroupChecks: ["security", "data-loss"]);
        var walk = world.Walk();

        var result = await ReviewContextPlanSteps.PlanAsync(walk, walk.Workflow.Node("context-plan")!, new(), CancellationToken.None);

        var plan = result.Output.ShouldBeOfType<ReviewContextPlanOutput>();
        var budget = plan.Budget.ShouldNotBeNull();
        (budget.Groups, budget.PrefixHitRate, budget.ExpectedWrites).ShouldBe((3, (double?)null, 3.0));
        plan.BudgetTokens.ShouldBe(1_000, "3000 over 3 groups that each write the shared section");
        plan.SharedTokens.ShouldBeLessThanOrEqualTo(1_000);
        result.Summary.ShouldContain($"shared {plan.SharedTokens} of 1.0k tokens\nBudget: 1.0k = RunTokenBudget 3.0k / 3 expected cache writes (3 groups;");
        result.Summary.ShouldContain($"\nExpected extra per run: +{plan.SharedTokens} tokens x 3 groups = ");
    }

    /// <summary>
    /// GitHub #172 follow-up: the cross-group prefix hit is read from the reviewer calls after each iteration's first (the first
    /// writes the prefix); an output that does not read is skipped.
    /// </summary>
    [Test]
    public void The_cross_group_prefix_hit_is_read_from_the_reviewers_after_each_iterations_first()
    {
        var run = Guid.NewGuid();
        static string Output(ReviewPrefixCacheUse use) => ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { PrefixCache = use });

        var (rate, samples) = ReviewContextPlanSteps.PrefixHitRate(
        [
            new(run, 1, 1, Output(new ReviewPrefixCacheUse(0, 30_000, 4, 10_000, 0))),
            new(run, 1, 2, Output(new ReviewPrefixCacheUse(10_000, 2_000, 4, 10_000, 10_000))),
            new(run, 1, 3, Output(new ReviewPrefixCacheUse(0, 30_000, 4, 10_000, 0))),
            new(run, 2, 4, Output(new ReviewPrefixCacheUse(0, 30_000, 4, 10_000, 0))),
            new(run, 2, 5, "{\"prefixCache\": not json"),
        ]);

        (rate, samples).ShouldBe(((double?)0.5, 2));
        ReviewContextPlanSteps.PrefixHitRate([]).ShouldBe(((double?)null, 0));
    }

    /// <summary>
    /// GitHub #172 follow-up: collate records the iteration's context metrics on every run, the plan on or off: the shared section over
    /// the groups, the packs' tokens, the reviewers' prompt-cache reads and writes and prefix hit, their reads and the reads the plan
    /// avoided. They are on the run (the run API reads them), in the summary slot and in the trace.
    /// </summary>
    [Test]
    public void Context_metrics_are_recorded_for_every_run_with_the_reads_the_plan_avoided()
    {
        var now = DateTime.UtcNow;
        var plan = new ReviewContextPlanOutput("rules", 20_000, 9_900,
        [
            new("src/A.cs", ReviewFileClass.Production, ReviewContextPlanRoles.Changed, ReviewContextPlanDecision.Full, "changed", 900,
                ReviewContextPlanner.RuleChangedProduction),
            new(Consumer, ReviewFileClass.Production, ReviewContextPlanRoles.Consumer, ReviewContextPlanDecision.Snippet, "consumer", 300,
                ReviewContextPlanner.RuleConsumer),
            new(Declared, ReviewFileClass.Production, ReviewContextPlanRoles.Declared, ReviewContextPlanDecision.Full, "declared", 200,
                ReviewContextPlanner.RuleDeclared) { Checks = ["rates"] },
            new(Neighbour, ReviewFileClass.Production, ReviewContextPlanRoles.Related, ReviewContextPlanDecision.Skip, "related", 0,
                ReviewContextPlanner.RuleRelated),
        ]);
        ReviewGroup[] groups = [new("security", ["security"], false, "deep", 100), new("deep", ["rates"], false, "deep", 100)];
        var packs = new PacksOutput("hash", [new PackRef("security", "h1", 50_000), new PackRef("deep", "h2", 52_000)], 0, 0) { ContextPlanTokens = 9_900 };
        ReviewNodeExecution Reviewer(string group, int sequence, long read, long write, ReviewPrefixCacheUse use) => new()
        {
            Id = Guid.NewGuid(), NodeId = "reviewer", ItemKey = group, Iteration = 1, Sequence = sequence, Status = ReviewNodeStatus.Succeeded,
            Kind = ReviewNodeKind.Agent, StartedAt = now, CompletedAt = now, PromptCacheReadTokens = read, PromptCacheWriteTokens = write,
            OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { PrefixCache = use }),
        };
        List<ReviewNodeExecution> reviewers =
        [
            Reviewer("security", 5, 4_000, 60_000, new ReviewPrefixCacheUse(4_000, 60_000, 4, 45_000, 0)),
            Reviewer("deep", 6, 50_000, 12_000, new ReviewPrefixCacheUse(45_000, 12_000, 4, 45_000, 45_000)),
        ];
        static ReviewContextRead Row(string group, string path, int reads, int greps, bool inPack, string? decision) =>
            new() { GroupKey = group, Path = path, Reads = reads, Greps = greps, InPack = inPack, PlanDecision = decision };
        var capture = new ReviewContextReadCapture(
            [Row("security", "src/A.cs", 1, 0, true, "full"), Row("security", "src/Other.cs", 2, 1, false, null), Row("security", Neighbour, 1, 0, false, "skip")],
            ["deep", "security"]);

        var metrics = ReviewContextMetrics.From(1, plan, groups, packs, reviewers, capture);

        (metrics.PlanMode, metrics.Groups, metrics.PackTokens, metrics.SharedPlanTokens, metrics.ExtraPlanTokens)
            .ShouldBe(("rules", 2, 102_000L, 9_900L, 19_800L));
        (metrics.CacheReadTokens, metrics.CacheWriteTokens, metrics.PrefixTokens, metrics.PrefixHitTokens)
            .ShouldBe((54_000L, 72_000L, (long?)90_000, (long?)45_000));
        (metrics.ReadsRecorded, metrics.Reads, metrics.HeldReads, metrics.MissedReads, metrics.OpenedSkipped).ShouldBe((true, 5, 1, 4, 1));
        metrics.ReadsAvoided.ShouldBe(4, "security did not open the consumer (the declared file is the deep group's); deep opened none of its three");
        metrics.Text().ShouldBe("plan rules: shared 9.9k x 2 groups = 19.8k extra; packs 102.0k tokens; prompt cache 54.0k read, 72.0k written; "
            + "prefix hit 45.0k of 90.0k; reads 5 (1 of files the pack held, 4 outside it), 4 avoided, 1 file opened that the plan skipped");

        var off = ReviewContextMetrics.From(1, null, groups, packs with { ContextPlanTokens = null }, reviewers, ReviewContextReadCapture.None);
        (off.PlanMode, off.SharedPlanTokens, off.ReadsAvoided, off.ReadsRecorded, off.PackTokens).ShouldBe(("off", 0L, 0, false, 102_000L));
        off.Text().ShouldBe("plan off, 2 groups; packs 102.0k tokens; prompt cache 54.0k read, 72.0k written; prefix hit 45.0k of 90.0k; "
            + "reads not recorded (no retained transcripts)");

        var iteration = new ReviewIteration { Iteration = 1, Round = 1, StartedAt = now.AddSeconds(-30), Trigger = "opened" };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Round = 1, StartedAt = now.AddSeconds(-60), UpdatedAt = now, Iterations = [iteration],
            Subject = new ReviewSubject { Repo = "acme/widgets", Title = "t" },
        };
        run.Nodes.AddRange(reviewers);
        run.Nodes.Add(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "collate", Kind = ReviewNodeKind.Join, Iteration = 1, Sequence = 7,
            Status = ReviewNodeStatus.Succeeded, StartedAt = now, CompletedAt = now,
            OutputJson = ReviewWalk.ToJson(new CollateOutput([], [], []) { ContextMetrics = metrics }),
        });

        ReviewContextMetrics.Of(run).ShouldHaveSingleItem().ShouldBe(metrics);
        var display = ReviewCostDisplay.For(new ReviewPolicySettings { ShowCost = "footer" });
        ReviewRunUsage.From(run, iteration, now).Slot("reviewers.context", display).ShouldBe(metrics.Text());
        var span = ReviewTraceMapper.Map(run, now).Spans.Single(s => s.Attributes.Any(a => a.Key == "antiphon.node.id" && Equals(a.Value, "collate")));
        var attributes = span.Attributes.ToDictionary(a => a.Key, a => a.Value);
        attributes["antiphon.context_metrics.plan_mode"].ShouldBe("rules");
        attributes["antiphon.context_metrics.pack_tokens"].ShouldBe(102_000L);
        attributes["antiphon.context_metrics.cache_write_tokens"].ShouldBe(72_000L);
        attributes["antiphon.context_metrics.reads_avoided"].ShouldBe(4L);
    }

    /// <summary>
    /// GitHub #275: with the prefetch on, each expected group gets the unchanged files its group opened in two pull requests in its own
    /// tail (not the shared section), never a file prefetched for it twice and never used; the model mode adds a weaker file it picks;
    /// with the plan off the prefetch runs alone, with no shared section.
    /// </summary>
    [Test]
    public async Task The_prefetch_puts_a_groups_repeatedly_opened_file_in_its_tail_and_runs_with_the_plan_off()
    {
        var ct = CancellationToken.None;
        using var probe = new PlanWorld();
        var probeWalk = probe.Walk();
        var expected = await ReviewSelectionSteps.ExpectedGroupsAsync(probeWalk, await ReviewSelectionSteps.SelectedChecksAsync(probeWalk, ct), ct);
        var group = expected[0].Key;
        var now = DateTime.UtcNow;
        var reads = new PrefetchReads();
        reads.Reads.AddRange(new[] { 1, 2 }.Select(pr =>
            new ReviewContextMapRead(Guid.NewGuid(), 1, group, "acme/widgets", pr, "src/Cache/Hydrator.cs", 1, 0, false, null, now.AddDays(-1))));
        reads.Reads.Add(new ReviewContextMapRead(Guid.NewGuid(), 1, group, "acme/widgets", 3, Neighbour, 1, 0, false, null, now.AddDays(-1)));
        reads.Outcomes.AddRange(new[] { 4, 5 }.Select(pr =>
            new ReviewContextMapPrefetch(Guid.NewGuid(), 1, group, "acme/widgets", pr, "src/Rates/Unused.cs", false, now.AddDays(-1))));

        using var world = new PlanWorld(prefetch: new ReviewContextPrefetchSettings { Mode = ReviewContextPrefetchMode.Rules });
        var walk = world.Walk(store: PrefetchReads.Store(reads));
        var result = await ReviewContextPlanSteps.PlanAsync(walk, walk.Workflow.Node("context-plan")!, new(), ct);

        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        var plan = result.Output.ShouldBeOfType<ReviewContextPlanOutput>();
        var prefetch = plan.Prefetch.ShouldNotBeNull();
        var own = prefetch.For(group).ShouldNotBeNull();
        own.Items.ShouldHaveSingleItem().Path.ShouldBe("src/Cache/Hydrator.cs");
        own.Items[0].Reason.ShouldContain("opened by this group in 2 pull requests");
        own.Items[0].By.ShouldBe(ReviewContextPrefetchItem.ByRule);
        prefetch.SkippedIgnored.ShouldBe(1, "src/Rates/Unused.cs was prefetched twice and never used");
        result.Summary.ShouldContain("Prefetch (rules, auto): 1 file for 1 of");
        var pack = await ReviewContextPlanPack.BuildAsync(walk, plan, expected, ct);
        pack.GroupTails[group].ShouldContain("## Prefetched for these checks (context plan)");
        pack.GroupTails[group].ShouldContain(world.Files["src/Cache/Hydrator.cs"].TrimEnd());
        pack.Shared.ShouldNotContain("Hydrator");
        pack.HeldFor(group).ShouldContain("src/Cache/Hydrator.cs");

        // The model mode adds the weaker file (one pull request) it picks for the group.
        using var modelWorld = new PlanWorld(prefetch: new ReviewContextPrefetchSettings { Mode = ReviewContextPrefetchMode.Model });
        modelWorld.Decisions.Pick("file_1_hold", "full", DecisionQuestionKind.Choice).Pick("file_1_group", group, DecisionQuestionKind.Choice);
        var modelWalk = modelWorld.Walk(store: PrefetchReads.Store(reads));
        var modelPlan = (await ReviewContextPlanSteps.PlanAsync(modelWalk, modelWalk.Workflow.Node("context-plan")!, new(), ct))
            .Output.ShouldBeOfType<ReviewContextPlanOutput>().Prefetch.ShouldNotBeNull();
        var picked = modelPlan.For(group).ShouldNotBeNull().Items.Single(i => i.Path == Neighbour);
        (picked.By, picked.Decision).ShouldBe((ReviewContextPrefetchItem.ByModel, ReviewContextPlanDecision.Full));
        picked.Reason.ShouldContain("model chose full for this group");
        modelPlan.ModelPicked.ShouldBe(1);
        modelWorld.Decisions.Requests.ShouldContain(r => r.Questions.Any(q => q.Name == "file_1_group"));

        // With the plan off, the prefetch runs alone: no shared section, no coverage, the tail still holds the file.
        using var offWorld = new PlanWorld(ReviewContextPlanMode.Off, prefetch: new ReviewContextPrefetchSettings { Mode = ReviewContextPrefetchMode.Rules });
        var offWalk = offWorld.Walk(store: PrefetchReads.Store(reads));
        var off = await ReviewContextPlanSteps.PlanAsync(offWalk, offWalk.Workflow.Node("context-plan")!, new(), ct);
        var offPlan = off.Output.ShouldBeOfType<ReviewContextPlanOutput>();
        (offPlan.Mode, offPlan.PrefetchOnly, offPlan.PlanLedger.Count).ShouldBe(("off", true, 0));
        off.Summary.ShouldStartWith("Context plan off (Review:ContextPlan:Mode): no shared section\nPrefetch (rules, auto): 1 file");
        var offPack = await ReviewContextPlanPack.BuildAsync(offWalk, offPlan, expected, ct);
        offPack.Shared.ShouldBe("");
        offPack.GroupTails[group].ShouldContain(world.Files["src/Cache/Hydrator.cs"].TrimEnd());

        // Both off: the node skips, as before.
        using var bothOff = new PlanWorld(ReviewContextPlanMode.Off);
        (await ReviewContextPlanSteps.PlanAsync(bothOff.Walk(), bothOff.Walk().Workflow.Node("context-plan")!, new(), ct)).Kind
            .ShouldBe(NodeResultKind.Skipped);
    }

    [Test]
    public async Task Model_can_prefetch_just_the_changed_symbol_hit_with_one_line_on_each_side()
    {
        var ct = CancellationToken.None;
        using var world = new PlanWorld(ReviewContextPlanMode.Off, prefetch: new ReviewContextPrefetchSettings
        {
            Mode = ReviewContextPrefetchMode.Model, ModelCandidates = 1, GroupTokenBudget = 1000, Placement = ReviewContextPrefetchPlacement.Group,
        });
        world.Host.FileContents[("head", Consumer)] = """
            class TaxReport
            {
                decimal Render(Billing.Tax tax)
                {
                    var subtotal = RoundTaxExtra();
                    // before the calculation
                    var result = tax.RoundTax(subtotal);
                    // after the calculation
                    return result;
                }
            }
            """ + "\n// " + new string('x', 5000);
        var walk = world.Walk(store: PrefetchReads.Store(new()));
        var groups = await ReviewSelectionSteps.ExpectedGroupsAsync(walk, await ReviewSelectionSteps.SelectedChecksAsync(walk, ct), ct);
        var group = groups[0].Key;
        world.Decisions.Pick("file_1_hold", "grep", DecisionQuestionKind.Choice).Pick("file_1_group", group, DecisionQuestionKind.Choice);

        var result = await ReviewContextPlanSteps.PlanAsync(walk, walk.Workflow.Node("context-plan")!, new(), ct);

        var request = world.Decisions.Requests.ShouldHaveSingleItem();
        request.Questions.Count.ShouldBe(2, "the hit shares the file's place in ModelCandidates and the single decision call");
        request.State.ShouldContain(Consumer);
        request.State.ShouldContain("tax.RoundTax(subtotal)");
        request.State.ShouldContain("before the calculation");
        request.State.ShouldContain("after the calculation");
        request.State.ShouldNotContain("RoundTaxExtra");
        request.State.ShouldNotContain("return result");
        request.State.ShouldNotContain("Math.Round(amount");
        request.Questions.Single(q => q.Name == "file_1_hold").Options.Select(o => o.Value).ShouldContain("grep");
        var stored = ReviewWalk.ToJson(result.Output.ShouldBeOfType<ReviewContextPlanOutput>());
        stored.ShouldNotContain("tax.RoundTax(subtotal)", Case.Sensitive, "the ledger stores ranges, never the matched source");
        var plan = ReviewWalk.Output<ReviewContextPlanOutput>(new() { OutputJson = stored }).ShouldNotBeNull();
        var item = plan.Prefetch.ShouldNotBeNull().For(group).ShouldNotBeNull().Items.ShouldHaveSingleItem();
        (item.Path, item.Decision, item.By).ShouldBe((Consumer, ReviewContextPlanDecision.Snippet, "model"));
        item.Reason.ShouldContain("grep");
        var unit = item.Units.ShouldNotBeNull().ShouldHaveSingleItem();
        (unit.StartLine, unit.EndLine).ShouldBe((6, 8));
        item.Tokens.ShouldBeInRange(1, 1000);
        var pack = await ReviewContextPlanPack.BuildAsync(walk, plan, groups, ct);
        pack.Shared.ShouldBeEmpty();
        pack.GroupTails[group].ShouldContain("before the calculation");
        pack.GroupTails[group].ShouldContain("tax.RoundTax(subtotal)");
        pack.GroupTails[group].ShouldContain("after the calculation");
        pack.GroupTails[group].ShouldNotContain("return result");
        pack.GroupTails[group].ShouldNotContain("RoundTaxExtra");
        pack.HeldFor(group).ShouldContain(Consumer);
    }

    [Test]
    public async Task Map_only_grep_candidates_are_bounded_and_respect_the_group_budget()
    {
        var ct = CancellationToken.None;
        using var world = new PlanWorld(ReviewContextPlanMode.Off, prefetch: new ReviewContextPrefetchSettings
        {
            Mode = ReviewContextPrefetchMode.Model, GroupTokenBudget = 1000, MaxItemsPerGroup = 1, ModelCandidates = 1,
        });
        const string path = "guide/rounding.md";
        world.Host.FileContents[("head", path)] = "RoundTax(first)\r\nfirst context\r\n\r\n\r\nRoundTax(second)\r\nsecond context\r\n\r\n\r\nRoundTax(third)";
        var reads = new PrefetchReads();
        var walk = world.Walk(store: PrefetchReads.Store(reads));
        var group = (await ReviewSelectionSteps.ExpectedGroupsAsync(walk, await ReviewSelectionSteps.SelectedChecksAsync(walk, ct), ct))[0].Key;
        foreach (var pr in new[] { 1, 2 })
            reads.Reads.Add(new(Guid.NewGuid(), 1, group, "acme/widgets", pr, "src/Cache/Hydrator.cs", 1, 0, false, null, DateTime.UtcNow));
        reads.Reads.Add(new(Guid.NewGuid(), 1, group, "acme/widgets", 1, path, 1, 0, false, null, DateTime.UtcNow));
        world.Decisions.Pick("file_1_hold", "grep", DecisionQuestionKind.Choice).Pick("file_1_group", group, DecisionQuestionKind.Choice);

        var result = await ReviewContextPlanSteps.PlanAsync(walk, walk.Workflow.Node("context-plan")!, new(), ct);

        var state = world.Decisions.Requests.ShouldHaveSingleItem().State;
        state.ShouldContain(path);
        state.ShouldContain("RoundTax(first)");
        state.ShouldContain("first context");
        state.ShouldContain("RoundTax(second)");
        state.ShouldNotContain("RoundTax(third)");
        var own = result.Output.ShouldBeOfType<ReviewContextPlanOutput>().Prefetch.ShouldNotBeNull().For(group).ShouldNotBeNull();
        own.Items.ShouldHaveSingleItem().Path.ShouldBe("src/Cache/Hydrator.cs");
        var listed = own.Listed.ShouldHaveSingleItem();
        (listed.Path, listed.Decision, listed.Tokens, listed.PullRequests).ShouldBe((path, ReviewContextPlanDecision.Summary, 0, 1));
        listed.Reason.ShouldContain("MaxItemsPerGroup 1");
    }

    private static ReviewContextMapRead Opened(string group, string path, int pr = 1) =>
        new(Guid.NewGuid(), 1, group, "acme/widgets", pr, path, 1, 0, false, null, DateTime.UtcNow);

    private static async Task<ReviewContextPrefetchOutput> PickGrepAsync(PlanWorld world, ReviewWalk walk, ReviewGroup[] groups, string target)
    {
        world.Decisions.Pick("file_1_hold", "grep", DecisionQuestionKind.Choice).Pick("file_1_group", target, DecisionQuestionKind.Choice);
        var changed = new ReviewContextPlanCandidate(Production[2], ReviewFileClass.Production, ReviewContextPlanRoles.Changed, 100)
        {
            Symbols = ["RoundTax"],
        };
        var (output, _) = await ReviewContextPrefetchPlanner.PlanAsync(walk,
            new(ReviewContextPrefetchMode.Model, 1000, 2, ReviewContextPrefetchPlacement.Auto, 0.6, 8, 30, "decisions-default"),
            groups, [], [], [changed], new HashSet<string>(), null, CancellationToken.None);
        return output;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Prefetch_excludes_sensitive_and_invalid_files_before_decision_and_on_ledger_replay(bool replay)
    {
        using var world = new PlanWorld();
        const string safe = "guide/rounding.md";
        string[] blocked = ["conf/.env.local", "keys/client.PEM", "src/../outside.md", "/rooted.md", @"dir\escape.md",
            "dir//empty.md", "dir/./dot.md", "C:drive.md", "bad\nname.md"];
        var sensitive = new Dictionary<string, string>
        {
            ["guide/match.md"] = "RoundTax(amount) // Bearer synthetic-match-marker",
            ["guide/context.md"] = "RoundTax(amount)\nAPI_KEY = \"synthetic-neighbour-marker\"",
            ["guide/header.md"] = "Password=synthetic-before-marker;\nRoundTax(amount)",
            ["guide/rule.md"] = "RoundTax(amount)\n-----BEGIN PRIVATE KEY-----\nsynthetic-private-marker",
        };
        foreach (var path in blocked)
            world.Host.FileContents[("head", path)] = "RoundTax(amount) // synthetic-path-marker";
        foreach (var (path, body) in sensitive)
            world.Host.FileContents[("head", path)] = body;
        world.Host.FileContents[("head", safe)] = "RoundTax(allowed)";
        var opened = new List<string>();
        world.Host.ReadFailure = path => { opened.Add(path); return null; };
        var reads = new PrefetchReads();
        var walk = world.Walk(store: PrefetchReads.Store(reads));
        ReviewGroup[] groups = [new("deep", [], false, "deep", 100)];
        var paths = blocked.Concat(sensitive.Keys).Append(safe).ToList();
        ReviewContextPrefetchOutput output;
        if (replay)
        {
            // A plan persisted before the policy must be checked again, even for names in the list.
            var items = paths.Select(path => new ReviewContextPrefetchItem(path, ReviewFileClass.Production,
                ReviewContextPlanDecision.Snippet, 40, "model", "grep")
            {
                Units = [new("grep:1", "RoundTax", 1, Math.Min(2, world.Host.FileContents[("head", path)].Split('\n').Length), 16)],
            }).ToList();
            output = new("model", "auto", 1000, 2)
            {
                Groups = [new ReviewContextPrefetchGroup("deep", 800, items) { Listed = [items[0] with { Decision = ReviewContextPlanDecision.Summary }] }],
                Shared = [items.Single(i => i.Path == "guide/rule.md") with { Decision = ReviewContextPlanDecision.Full, Units = null }],
            };
        }
        else
        {
            reads.Reads.AddRange(paths.Select(path => Opened("deep", path)));
            reads.Reads.Add(Opened("deep", "guide/rule.md", 2));
            output = await PickGrepAsync(world, walk, groups, "deep");
            var request = world.Decisions.Requests.ShouldHaveSingleItem();
            request.State.ShouldContain("RoundTax(allowed)");
            request.State.ShouldNotContain("synthetic-");
            request.Questions.Count.ShouldBe(2, "only the safe file is eligible, even if the model would skip others");
            output.Groups.Single().Items.ShouldHaveSingleItem().Path.ShouldBe(safe);
            foreach (var path in blocked.Concat(sensitive.Keys))
                request.State.ShouldNotContain(path);
        }

        var plan = new ReviewContextPlanOutput("off", 0, 0, []) { Prefetch = output };
        var pack = await ReviewContextPlanPack.BuildAsync(walk, plan, groups, CancellationToken.None);
        var rendered = pack.Shared + pack.GroupTails["deep"];
        rendered.ShouldContain("RoundTax(allowed)");
        rendered.ShouldNotContain("synthetic-");
        foreach (var path in blocked.Concat(sensitive.Keys))
            rendered.ShouldNotContain(path);
        pack.HeldFor("deep").ShouldBe([safe]);
        opened.Intersect(blocked).ShouldBeEmpty("reject invalid and sensitive paths before reading the host");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Mixed_full_and_grep_picks_keep_the_budgeted_text_in_either_group_order(bool reverse)
    {
        using var world = new PlanWorld();
        world.Host.FileContents[("head", Consumer)] = "RoundTax(amount)\nnext line\nfull-only " + new string('x', 3500);
        world.Host.FileContents[("head", Neighbour)] = "second-file " + new string('y', 3100);
        var reads = new PrefetchReads();
        reads.Reads.AddRange([Opened("deep", Consumer), Opened("deep", Consumer, 2), Opened("style", Consumer),
            Opened("style", Neighbour), Opened("style", Neighbour, 2)]);
        var walk = world.Walk(store: PrefetchReads.Store(reads));
        ReviewGroup[] groups = [new("deep", [], false, "deep", 100), new("style", [], false, "deep", 100)];
        if (reverse)
            Array.Reverse(groups);
        var output = await PickGrepAsync(world, walk, groups, "style");
        var plan = new ReviewContextPlanOutput("off", 0, 0, []) { Prefetch = output };
        var pack = await ReviewContextPlanPack.BuildAsync(walk, plan, groups, CancellationToken.None);
        var deep = pack.Shared + pack.GroupTails["deep"];
        var style = pack.Shared + pack.GroupTails["style"];
        deep.ShouldContain("full-only");
        style.ShouldContain("second-file");
        style.ShouldContain("1: RoundTax(amount)");
        style.ShouldNotContain("full-only");
        foreach (var group in output.Groups)
        {
            group.Tokens.ShouldBe(group.Items.Sum(i => i.Tokens) + output.Shared.Sum(i => i.Tokens));
            group.Tokens.ShouldBeInRange(1, 1000);
            (pack.Shared.Length + pack.GroupTails[group.Group].Length).ShouldBeLessThanOrEqualTo(4000);
        }
    }

    [Test]
    public async Task Long_grep_lines_show_the_whole_identifier_in_the_decision_and_rebuilt_pack()
    {
        using var world = new PlanWorld();
        world.Host.FileContents[("head", Consumer)] = "RoundTaxExtra(first) " + new string('x', 320) + " tax.RoundTax(actual); " + new string('y', 320);
        var reads = new PrefetchReads();
        reads.Reads.Add(Opened("deep", Consumer));
        var walk = world.Walk(store: PrefetchReads.Store(reads));
        ReviewGroup[] groups = [new("deep", [], false, "deep", 100)];
        var output = await PickGrepAsync(world, walk, groups, "deep");
        var plan = new ReviewContextPlanOutput("off", 0, 0, []) { Prefetch = output };
        var pack = await ReviewContextPlanPack.BuildAsync(walk, plan, groups, CancellationToken.None);
        foreach (var text in new[] { world.Decisions.Requests.ShouldHaveSingleItem().State, pack.GroupTails["deep"] })
        {
            text.ShouldContain("tax.RoundTax(actual)");
            text.ShouldNotContain("RoundTaxExtra");
            text.ShouldContain("1: ...");
            text.ShouldNotContain(new string('y', 180));
        }
    }

    /// <summary>GitHub #275: the map's reads and prefetch outcomes for the plan; everything else is not used.</summary>
    private sealed class PrefetchReads : IReviewContextReadStore
    {
        public List<ReviewContextMapRead> Reads { get; } = [];
        public List<ReviewContextMapPrefetch> Outcomes { get; } = [];

        public static IReviewWalkStore Store(PrefetchReads reads)
        {
            var store = DispatchProxy.Create<IReviewWalkStore, WalkStoreProxy>();
            ((WalkStoreProxy)(object)store).Reads = reads;
            return store;
        }

        public Task<(IReadOnlyList<ReviewContextMapRead> Rows, bool Truncated)> MapReadsAsync(IReadOnlyCollection<string> repos, DateTime since, int max,
            CancellationToken ct) => Task.FromResult<(IReadOnlyList<ReviewContextMapRead>, bool)>((Reads, false));

        public Task<(IReadOnlyList<ReviewContextMapPrefetch> Rows, bool Truncated)> MapPrefetchesAsync(IReadOnlyCollection<string> repos, DateTime since,
            int max, CancellationToken ct) => Task.FromResult<(IReadOnlyList<ReviewContextMapPrefetch>, bool)>((Outcomes, false));

        public Task<IReadOnlyList<ReviewContextMapPin>> PinsAsync(string repo, CancellationToken ct) => Task.FromResult<IReadOnlyList<ReviewContextMapPin>>([]);

        public Task<IReadOnlyList<ReviewPrefixCacheOutput>> PrefixCacheOutputsAsync(string repo, Guid runId, int iteration, int runs, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewPrefixCacheOutput>>([]);

        public Task ReplaceAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextRead> rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<(IReadOnlyList<ReviewContextMapSearch> Rows, bool Truncated)> MapSearchesAsync(IReadOnlyCollection<string> repos, DateTime since, int max,
            CancellationToken ct) => throw new NotSupportedException();
        public Task SetPinAsync(ReviewContextMapPin pin, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RemovePinAsync(string repo, string kind, string key, CancellationToken ct) => throw new NotSupportedException();
        public Task ReplaceLookupsAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextLookup> rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ReviewContextLookup>> LookupsAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();
        public Task ReplacePrefetchesAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextPrefetch> rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ReviewContextPrefetch>> PrefetchesAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ReviewContextRead>> ForRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>A walk store whose only member is <see cref="IReviewWalkStore.ContextReads"/>.</summary>
    public class WalkStoreProxy : DispatchProxy
    {
        internal IReviewContextReadStore? Reads { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_ContextReads" ? Reads : throw new NotSupportedException(targetMethod?.Name);
    }

    private sealed class PlanWorld : IDisposable
    {
        private readonly ServiceProvider _services;

        public ScriptedCodeHost Host { get; } = new();
        public ScriptedDecisions Decisions { get; } = new();
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        public PlanWorld(ReviewContextPlanMode mode = ReviewContextPlanMode.Rules, int? runTokenBudget = null, List<string>? ownGroupChecks = null,
            ReviewContextPrefetchSettings? prefetch = null)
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
                .AddSingleton(Options.Create(new ReviewPolicySettings { PackDiffTokenBudget = 6_000, OwnGroupChecks = ownGroupChecks ?? [] }))
                .AddSingleton(Options.Create(new ReviewContextPlanSettings
                {
                    Mode = mode, RunTokenBudget = runTokenBudget ?? new ReviewContextPlanSettings().RunTokenBudget,
                    Prefetch = prefetch ?? new ReviewContextPrefetchSettings(),
                }))
                .AddSingleton(Options.Create(new ReviewContextSelectionSettings()))
                .AddSingleton(new ReviewCheckCatalogue(Options.Create(new ReviewSettings { IncludeSeeds = false }), NullLogger<ReviewCheckCatalogue>.Instance))
                .AddSingleton(new CodeHostRouter([Host], Options.Create(hosts)))
                .AddSingleton<IReviewUnitSplitter, ReviewCSharpUnitSplitter>()
                .AddSingleton<IReviewUnitSplitter, ReviewTextUnitSplitter>()
                .BuildServiceProvider();
        }

        public ReviewWalk Walk(ReviewRunOverrides? overrides = null, IReviewWalkStore? store = null)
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
            return new ReviewWalk(_services, store!, null!, run, new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head", Trigger = "opened" },
                workflow, TimeProvider.System);
        }

        public void Dispose() => _services.Dispose();
    }
}
