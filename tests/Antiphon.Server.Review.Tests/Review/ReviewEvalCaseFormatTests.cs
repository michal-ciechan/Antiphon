using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #207: the eval case format's any-of phrases and pattern, several locations per expectation, gate and outcome expectations,
/// categorise and candidate expectations, soft expectations (reported, not counted), running selected cases, and validating a suite
/// without running it; existing case files stay valid and score as before, and a snapshot carrying the new fields scores them.
/// </summary>
[Category("Unit")]
public sealed class ReviewEvalCaseFormatTests
{
    private static ReviewEvalRunState Run(params ReviewEvalFinding[] findings) =>
        new(Guid.NewGuid(), ReviewRunStatus.Approved, ["reliability"], ["SEED-0001"], findings, 0.1m);

    private static ReviewEvalFinding Finding(string key, string file, int line, string title) =>
        new(key, file, line, ReviewSeverity.Major, title, "", true);

    private static ReviewEvalCase Case(string yaml)
    {
        var c = ReviewEvals.Parse(yaml);
        c.Name = "c207";
        return c;
    }

    [Test]
    public void Any_of_phrases_with_a_minimum_and_a_pattern_match_wording_that_varies()
    {
        var c = Case("""
            expect:
              mustFind:
                - file: src/Sync.cs
                  anyPhrases: [aborts, stops, bails]
                - file: src/Sync.cs
                  anyPhrases: [loop, retry, batch]
                  minPhrases: 2
                - file: src/Sync.cs
                  pattern: "abort(s|ed)?\\b"
            """);

        var score = ReviewEvals.Score(c, Run(Finding("F1", "src/Sync.cs", 40, "One failed call stops the retry loop")));
        score.Checks.Select(k => (k.Expectation, k.Passed)).ShouldBe([
            ("must find src/Sync.cs any of \"aborts\" \"stops\" \"bails\"", true),
            ("must find src/Sync.cs 2 of \"loop\" \"retry\" \"batch\"", true),
            ("must find src/Sync.cs /abort(s|ed)?\\b/", false),
        ]);
        score.Recall!.Value.ShouldBe(2.0 / 3, 0.0001);

        ReviewEvals.Score(c, Run(Finding("F1", "src/Sync.cs", 40, "Aborted: the loop")))
            .Checks.Select(k => k.Passed).ShouldBe([false, false, true], "neither listed word, one of two, and the pattern matches");
    }

    [Test]
    public void A_finding_in_any_of_several_locations_matches_and_the_label_names_them_all()
    {
        var c = Case("""
            expect:
              mustFind:
                - locations:
                    - { file: src/Sync.cs, lines: [38, 45] }
                    - { file: src/Retry.cs, lines: [10, 20] }
              mustNotPost:
                - file: src/Naming.cs
                  locations: [{ file: src/Other.cs }]
            """);

        var score = ReviewEvals.Score(c, Run(Finding("F1", "src/Retry.cs", 12, "abort"), Finding("F2", "src/Other.cs", 3, "naming")));
        score.Checks[0].ShouldBe(new ReviewEvalCheck("must find src/Sync.cs:38-45 or src/Retry.cs:10-20", true, "F1 major at src/Retry.cs:12") { FindingKey = "F1" });
        score.Checks[1].Expectation.ShouldBe("must not post src/Naming.cs or src/Other.cs");
        score.Checks[1].Passed.ShouldBeFalse("the file and lines given beside locations are one more place");
        ReviewEvals.Score(c, Run(Finding("F1", "src/Retry.cs", 30, "abort"))).Checks[0].Passed.ShouldBeFalse("outside both windows");

        // A case without the new fields keeps its labels, so a diff against an older eval lines up.
        new ReviewEvalFindingExpectation { File = "src/Sync.cs", Lines = [38, 45], Phrases = ["aborts"] }.ToString().ShouldBe("src/Sync.cs:38-45 \"aborts\"");
    }

    [Test]
    public void Gate_and_outcome_expectations_read_the_human_question_the_bot_approval_and_the_status()
    {
        var c = Case("""
            expect:
              needsHuman: true
              humanReasonsInclude: [LargeSizes, /check \S+ requires a human/]
              humanReasonsExclude: [HumanRequiredExternalContractAtLeast]
              botApproves: false
              statusIn: [at-gate, awaitingFixes]
            """);
        var gated = Run() with
        {
            Status = ReviewRunStatus.AtGate, NeedsHuman = true, BotApproved = false,
            HumanReasons = ["size XL is in LargeSizes", "check SEC-01 requires a human"],
        };
        var score = ReviewEvals.Score(c, gated);
        score.Passed.ShouldBeTrue(string.Join("; ", score.Checks.Where(k => !k.Passed).Select(k => $"{k.Expectation}: {k.Detail}")));
        score.Checks.Select(k => k.Expectation).ShouldBe([
            "human reasons include LargeSizes", "human reasons include /check \\S+ requires a human/",
            "human reasons exclude HumanRequiredExternalContractAtLeast", "needs human", "bot does not approve", "status in at-gate, awaitingFixes",
        ], ignoreOrder: true);

        var approved = ReviewEvals.Score(c, Run() with { NeedsHuman = false, BotApproved = true });
        approved.Checks.Where(k => !k.Passed).Select(k => k.Expectation).ShouldBe([
            "needs human", "human reasons include LargeSizes", "human reasons include /check \\S+ requires a human/", "bot does not approve",
            "status in at-gate, awaitingFixes",
        ], ignoreOrder: true);
        ReviewEvals.Score(c, Run() with { NeedsHuman = null }).Checks.Single(k => k.Expectation == "needs human").Detail
            .ShouldBe("the human-approval question did not run");
        // An older bundle has no bot-approval flag: an Approved status is the bot's approval.
        ReviewEvals.Score(Case("expect: { botApproves: true }"), Run()).Passed.ShouldBeTrue();
    }

    [Test]
    public void Categorise_and_candidate_expectations_read_the_change_kind_scores_excluded_categories_and_candidates()
    {
        var c = Case("""
            expect:
              categoriesExclude: [security]
              changeKindIn: [refactor, test]
              externalContractAtMost: 3
              reachAtLeast: 2
              dataAtMost: 2
              candidatesInclude: [SEED-0003]
            """);
        var run = Run() with
        {
            ChangeKind = "refactor", Blast = new ReviewEvalBlast(2, 3, null, 1, 1, 1), Candidates = ["SEED-0001", "SEED-0003"],
        };
        var score = ReviewEvals.Score(c, run);
        score.Checks.Select(k => (k.Expectation, k.Passed)).ShouldBe([
            ("category excludes security", true), ("change kind in refactor, test", true), ("reach at least 2", true),
            ("externalContract at most 3", true), ("data at most 2", false), ("candidates include SEED-0003", true),
        ]);
        score.Checks.Single(k => k.Expectation == "data at most 2").Detail.ShouldBe("data not scored");

        var failing = ReviewEvals.Score(c, run with
        {
            Categories = ["security"], ChangeKind = "feature", Blast = new ReviewEvalBlast(1, 4, 2, 1, 1, 1), Candidates = ["SEED-0001"],
        });
        failing.Checks.Count(k => k.Passed).ShouldBe(1, "only data at most 2 holds");
    }

    [Test]
    public void A_soft_expectation_is_reported_but_counts_in_neither_pass_recall_placement_nor_the_ab_gates()
    {
        var c = Case("""
            expect:
              mustFind:
                - file: src/Sync.cs
                  phrases: [aborts]
                - file: src/Cache.cs
                  phrases: [eviction]
                  placement: inline
                  soft: true
            softExpect:
              needsHuman: true
              categories: [security]
            """);
        var score = ReviewEvals.Score(c, Run(Finding("F1", "src/Sync.cs", 40, "aborts the loop")) with { NeedsHuman = false });

        score.Passed.ShouldBeTrue();
        score.Recall.ShouldBe(1.0, "the soft must-find is not in recall");
        score.Placement.ShouldBeNull("a soft placement is not in placement accuracy");
        score.SoftFailed.ShouldBe(4);
        score.Checks.Where(k => k.Soft).Select(k => k.Expectation).ShouldBe([
            "soft: must find src/Cache.cs \"eviction\"", "soft: place src/Cache.cs \"eviction\" inline", "soft: category security", "soft: needs human",
        ]);
        ReviewEvalComparisons.MissedMustFinds(score).ShouldBe(0, "a soft miss is not a must-find miss in a comparison or an A/B gate");

        // Only soft must-finds: no recall, as for a case with none.
        ReviewEvals.Score(Case("expect: { mustFind: [{ file: a.cs, soft: true }] }"), Run()).Recall.ShouldBeNull();

        // A written case keeps soft only where it is set.
        var written = ReviewEvals.Write(c);
        written.ShouldContain("soft: true");
        written.ShouldNotContain("soft: false");
        ReviewEvals.Parse(written).Expect.MustFind.Select(e => e.Soft).ShouldBe([false, true]);
    }

    [Test]
    public void A_start_runs_the_named_cases_each_with_its_repeats_and_refuses_an_unknown_case()
    {
        var suite = new[] { "a", "b", "c" }.Select(n => new ReviewEvalCase { Name = n }).ToList();

        ReviewEvals.Plan(suite, null, 2, null, 10).Select(p => (p.Case.Name, p.Repeats)).ShouldBe([("a", 2), ("b", 2), ("c", 2)]);
        ReviewEvals.Plan(suite, [], 1, null, 10).Count.ShouldBe(3, "an empty list is the whole suite");
        ReviewEvals.Plan(suite, ["c", " a "], 1, new Dictionary<string, int> { ["c"] = 3 }, 10)
            .Select(p => (p.Case.Name, p.Repeats)).ShouldBe([("a", 1), ("c", 3)], "in the suite's order");

        Should.Throw<ArgumentException>(() => ReviewEvals.Plan(suite, ["a", "zz"], 1, null, 10)).ParamName.ShouldBe("cases");
        Should.Throw<ArgumentException>(() => ReviewEvals.Plan(suite, ["a"], 1, new Dictionary<string, int> { ["b"] = 2 }, 10)).ParamName.ShouldBe("caseRepeats");
        Should.Throw<ArgumentException>(() => ReviewEvals.Plan(suite, null, 1, new Dictionary<string, int> { ["b"] = 11 }, 10)).ParamName.ShouldBe("caseRepeats");

        // An eval of selected cases is scored over those cases, against its snapshots or (on request) the current files.
        var snapshots = new Dictionary<string, ReviewEvalCaseSnapshot> { ["c"] = new(ReviewEvals.CaseHash("repo: x"), "repo: x") };
        var current = suite.Select(s => new ReviewEvalCase { Name = s.Name, SourceHash = ReviewEvals.CaseHash("repo: x") }).ToList();
        ReviewEvals.CasesToScore(current, snapshots, ["c"], useCurrent: false).Select(s => s.Case.Name).ShouldBe(["c"]);
        ReviewEvals.CasesToScore(current, snapshots, ["c"], useCurrent: true).Select(s => s.Case.Name).ShouldBe(["c"]);
    }

    [Test]
    public void A_snapshot_with_the_new_fields_is_scored_from_the_snapshot_and_the_run_state_round_trips_in_a_bundle()
    {
        const string text = "repo: acme/widgets\nexpect:\n  mustFind:\n    - file: src/Sync.cs\n      anyPhrases: [aborts, stops]\n  needsHuman: false\n";
        var scored = ReviewEvals.CasesToScore(null, new Dictionary<string, ReviewEvalCaseSnapshot> { ["lease"] = new(ReviewEvals.CaseHash(text), text) },
            ["lease"], useCurrent: false).ShouldHaveSingleItem();
        var state = Run(Finding("F1", "src/Sync.cs", 4, "stops early")) with
        {
            NeedsHuman = false, HumanReasons = [], BotApproved = true, ChangeKind = "bugfix", Blast = new ReviewEvalBlast(1, 2, 3, 4, 5, 1),
            Candidates = ["SEED-0003"],
        };

        // The artifact bundle's JSON (an eval exported, then replayed or imported) keeps the new run facts.
        var json = JsonSerializer.Serialize(state, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var back = JsonSerializer.Deserialize<ReviewEvalRunState>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        (back.NeedsHuman, back.BotApproved, back.ChangeKind, back.Blast, back.Candidates.Single())
            .ShouldBe(((bool?)false, (bool?)true, (string?)"bugfix", state.Blast, "SEED-0003"));

        var score = ReviewEvals.Labelled(ReviewEvals.Score(scored.Case, back), scored);
        (score.Passed, score.Expectations).ShouldBe((true, ReviewEvalCaseSources.Snapshot));
    }

    [Test]
    public void The_outcome_projection_reads_the_human_question_bot_approval_categorise_and_select_from_the_run()
    {
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Status = ReviewRunStatus.AtGate, NeedsHumanApproval = true, BlastExternalContract = 4, BlastReach = 2,
            Subject = new ReviewSubject { Repo = "acme/widgets" },
        };
        ReviewNodeExecution Node(string id, int sequence, object output) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = id, Iteration = 1, Sequence = sequence, Status = ReviewNodeStatus.Succeeded,
            OutputJson = JsonSerializer.Serialize(output, ReviewWalk.Json),
        };
        var steps = new Dictionary<string, string>
        {
            ["categorise"] = "Categorise", ["select"] = "SelectChecks", ["needs-human-approval"] = "NeedsHumanApproval", ["bot-approve"] = "BotApprove",
        };
        var nodes = new[]
        {
            Node("categorise", 1, new CategorisationOutcome("refactor", 2, 4, 1, 1, 1, 1, ["reliability"])),
            Node("select", 2, new SelectOutput("catalogue", [], [
                new CheckSelection("SEED-0001", "t", "reliability", ReviewSeverity.Major, 0.9, true, "r"),
                new CheckSelection("SEED-0003", "t", "reliability", ReviewSeverity.Major, 0.1, false, "r"),
            ])),
            Node("needs-human-approval", 3, new ApprovalVerdict(true, ["blast radius: external contract 4 >= 4 (HumanRequiredExternalContractAtLeast)"], [])),
        };

        var state = ReviewEvalArtifactReplay.WithOutcome(ReviewEvalArtifactReplay.Project(run, [], ["SEED-0001"], [], 0m, 0m), run, nodes,
            id => steps.GetValueOrDefault(id));

        (state.NeedsHuman, state.BotApproved, state.ChangeKind, state.Blast!.ExternalContract, state.Blast.Reach)
            .ShouldBe(((bool?)true, (bool?)false, (string?)"refactor", (int?)4, (int?)2));
        state.Candidates.ShouldBe(["SEED-0001", "SEED-0003"]);
        state.HumanReasons.ShouldHaveSingleItem().ShouldContain("HumanRequiredExternalContractAtLeast");
        ReviewEvalArtifactReplay.WithOutcome(state, run, [.. nodes, Node("bot-approve", 4, new ApprovalRecord("abc", null, "antiphon", []))],
            id => steps.GetValueOrDefault(id)).BotApproved.ShouldBe(true);
    }

    [Test]
    public void Validate_reports_every_case_error_and_ignored_field_without_running_and_load_names_the_first()
    {
        var root = Directory.CreateTempSubdirectory("evals-207-");
        try
        {
            var suite = root.CreateSubdirectory("golden");
            File.WriteAllText(Path.Combine(suite.FullName, "good.yaml"), "repo: a/b\nexpect:\n  mustFind:\n    - file: a.cs\n      anyPhrases: [x]\n");
            File.WriteAllText(Path.Combine(suite.FullName, "typo.yaml"), "repo: a/b\nexpect:\n  mustFind:\n    - file: a.cs\n      anyPhrase: [x]\n  needsHumans: true\n");
            File.WriteAllText(Path.Combine(suite.FullName, "bad.yaml"), """
                repo: a/b
                expect:
                  mustFind:
                    - file: a.cs
                      minPhrases: 2
                      pattern: "("
                      locations: [{ lines: [9, 3] }, {}]
                  statusIn: [approvd]
                  externalContractAtMost: 7
                softExpect:
                  mustNotPost:
                    - file: a.cs
                      minSeverity: majr
                """);
            File.WriteAllText(Path.Combine(suite.FullName, "broken.yaml"), "expect: [unclosed\n");

            var result = ReviewEvals.Validate(root.FullName, "golden");
            (result.Valid, result.CaseCount, result.Invalid).ShouldBe((false, 4, 2));
            var byCase = result.Cases.ToDictionary(c => c.Case);
            byCase["good"].Valid.ShouldBeTrue();
            byCase["good"].Warnings.ShouldBeEmpty();
            byCase["typo"].Valid.ShouldBeTrue("an unknown field is ignored by a run, so it is a warning");
            byCase["typo"].Warnings.Select(w => w.Field).ShouldBe(["typo.expect.mustFind[0].anyPhrase", "typo.expect.needsHumans"]);
            byCase["broken"].Errors.ShouldHaveSingleItem().Message.ShouldContain("does not parse");
            byCase["bad"].Errors.Select(e => e.Field).ShouldBe([
                "bad.expect.mustFind[0].minPhrases", "bad.expect.mustFind[0].pattern", "bad.expect.mustFind[0].locations[0].lines",
                "bad.expect.mustFind[0].locations[1]", "bad.expect.statusIn", "bad.expect.externalContractAtMost",
                "bad.softExpect.mustNotPost[0].minSeverity",
            ]);

            // A start (Load) refuses the suite on its first field error, naming the field.
            File.Delete(Path.Combine(suite.FullName, "broken.yaml"));
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root.FullName, "golden")).ParamName.ShouldBe("bad.expect.mustFind[0].minPhrases");
            Should.Throw<DirectoryNotFoundException>(() => ReviewEvals.Validate(root.FullName, "missing"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public void The_shipped_case_files_stay_valid_with_no_warnings()
    {
        var result = ReviewEvals.Validate(Path.Combine(DockerStackDocuments.RepoRoot, "docs", "features", "012-review-engine", "evals"), "pipeline-local");
        result.Valid.ShouldBeTrue(string.Join("; ", result.Cases.SelectMany(c => c.Errors).Select(e => e.Message)));
        result.Warnings.ShouldBe(0, string.Join("; ", result.Cases.SelectMany(c => c.Warnings).Select(e => e.Message)));
        result.CaseCount.ShouldBe(3);
    }

    /// <summary>
    /// GitHub #350: the golden merge-from-base case pins CARD-2493's merged head against the master it merged, and forbids any posted
    /// finding on the endpoint that merge brought in, or on its registration. In a dry run, summary advice counts as posted (by placement).
    /// </summary>
    [Test]
    public void The_merge_from_base_case_forbids_the_merged_in_endpoint()
    {
        const string suite = "merge-from-base", endpoint = "server/Api/Endpoints/ReviewCostEndpoints.cs";
        var root = Path.Combine(DockerStackDocuments.RepoRoot, "docs", "features", "012-review-engine", "evals");
        var result = ReviewEvals.Validate(root, suite);
        result.Valid.ShouldBeTrue(string.Join("; ", result.Cases.SelectMany(c => c.Errors).Select(e => e.Message)));
        result.Warnings.ShouldBe(0, string.Join("; ", result.Cases.SelectMany(c => c.Warnings).Select(e => e.Message)));
        var item = ReviewEvals.Load(root, suite).ShouldHaveSingleItem();
        (item.Name, item.Host, item.Repo, item.PrNumber, item.BaseSha, item.HeadSha).ShouldBe(("card-2493-cost-endpoint", ReviewHost.Local,
            "antiphon-pipeline-local", (int?)null, "8c08bd728eb99f70094958ec90623cda65af6e50", "c45d86231715a4e64a2f329195b5faf040ed90b0"));
        item.Expect.MustFind.ShouldBeEmpty();
        item.Expect.MustNotPost.Select(e => (e.File, string.Join(",", e.Lines))).ShouldBe([(endpoint, ""), ("server/Program.cs", "474,474")]);

        ReviewEvalRunState Placed(string file, int line, string placement) =>
            Run(Finding("F1", file, line, "Cost report has no authorization") with { Posted = false, Placement = placement })
                with { PostedFromPlacement = true };
        ReviewEvals.Score(item, Placed(endpoint, 19, "summary")).Passed.ShouldBeFalse("summary advice on the merged-in endpoint");
        ReviewEvals.Score(item, Placed("server/Program.cs", 474, "inline")).Passed.ShouldBeFalse("a thread on the registration");
        ReviewEvals.Score(item, Placed("server/Program.cs", 480, "inline")).Passed.ShouldBeTrue("another Program.cs line is not labelled");
        ReviewEvals.Score(item, Placed("server/Application/Review/ReviewPoller.cs", 40, "inline")).Passed.ShouldBeTrue("the author's own file");
        ReviewEvals.Score(item, Placed(endpoint, 19, "below-bar")).Passed.ShouldBeTrue("an unposted finding");
    }
}
