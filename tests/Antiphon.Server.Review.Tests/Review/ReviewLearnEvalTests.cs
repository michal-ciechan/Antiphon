using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #192: the A/B eval gate's pure parts. A classified signal becomes a learn case by its classification (a wrong direction: a must-find
/// naming the expected direction plus a must-not-suggest on the rejected text); the new expectation kinds score; the decision merges only when
/// no golden must-find or must-not-post regresses, the new case passes and the classifier was sure; the estimate, the table, the candidate
/// layer file and the bundle path the variant writes.
/// </summary>
[Category("Unit")]
public class ReviewLearnEvalTests
{
    private const string Rejected = "Mark the label as temporary and remove it after the migration.";
    private const string Instruction = "Not temporary: add label X only with a documented reason that names the firewall needing the fixed IP.";
    private const string Followed = "Keep the label only with a documented reason that names the firewall needing the fixed IP.";
    private static readonly Guid RunId = Guid.Parse("1a2b3c4d-0000-0000-0000-000000000001");

    private static ReviewLearnCaseInput Input(ReviewReplyIntent outcome, string? suggestion = Rejected, string key = "F1") =>
        new(ReviewHost.GitHub, "acme/widgets", 19200, new string('a', 40), new string('b', 40), RunId, key, "deploy/values.yaml", 12,
            ReviewSeverity.Major, "Label X added without a reason", suggestion, "The label is added with no reason.", outcome,
            outcome is ReviewReplyIntent.WrongDirection or ReviewReplyIntent.StandingInstruction, Instruction);

    private static ReviewEvalRunState Run(params ReviewEvalFinding[] findings) =>
        new(Guid.NewGuid(), ReviewRunStatus.Closed, [], [], findings, 0.04m);

    private static ReviewEvalFinding Finding(string? suggestion, string file = "deploy/values.yaml", int line = 13) =>
        new("F1", file, line, ReviewSeverity.Major, "Label X added without a reason", "The label is added with no reason.", true) { Suggestion = suggestion };

    [Test]
    public void A_wrong_direction_reply_gives_a_case_that_fails_on_the_original_prompts_and_passes_with_the_patch()
    {
        var c = ReviewLearnCases.Update(null, Input(ReviewReplyIntent.WrongDirection), out var problem);
        problem.ShouldBeNull();
        (c.Repo, c.PrNumber, c.BaseSha, c.HeadSha).ShouldBe(("acme/widgets", (int?)19200, new string('a', 40), new string('b', 40)),
            "GitHub #212: a PR case is pinned at the base and head the finding was raised at");
        var find = c.Expect.MustFind.ShouldHaveSingleItem();
        (find.File, find.MinSeverity, find.Direction, find.Source).ShouldBe(("deploy/values.yaml", "major", Instruction, "run 1a2b3c4d F1"));
        find.Lines.ShouldBe([7, 17]);
        c.Expect.MustNotSuggest.ShouldHaveSingleItem().Text.ShouldBe(Rejected);
        c.Name = "widgets-19200-x";

        // The original prompts give the rejected suggestion: the problem is found, but the case fails on the direction and the suggestion.
        var before = ReviewEvals.Score(c, Run(Finding(Rejected)));
        before.Passed.ShouldBeFalse();
        before.Checks.Where(k => !k.Passed).Select(k => k.Expectation.Split(' ')[0] + " " + k.Expectation.Split(' ')[1])
            .ShouldBe(["direction of", "must not"]);
        before.Recall.ShouldBe(1.0);

        // With the patch the reviewer takes the person's direction.
        var after = ReviewEvals.Score(c, Run(Finding(Followed)));
        after.Passed.ShouldBeTrue(string.Join("; ", after.Checks.Select(k => $"{k.Expectation}: {k.Passed} {k.Detail}")));

        // The file round-trips with the new kinds; a later reading of the same finding replaces its expectations.
        var parsed = ReviewEvals.Parse(ReviewEvals.Write(c, ReviewLearnCases.Header(Input(ReviewReplyIntent.WrongDirection))));
        parsed.Expect.MustNotSuggest.ShouldHaveSingleItem().Source.ShouldBe("run 1a2b3c4d F1");
        parsed.Expect.MustFind.Single().Direction.ShouldBe(Instruction);
        var corrected = ReviewLearnCases.Update(parsed, Input(ReviewReplyIntent.FalsePositive), out _);
        (corrected.Expect.MustFind.Count, corrected.Expect.MustNotSuggest.Count, corrected.Expect.MustNotPost.Count).ShouldBe((0, 0, 1));
        ReviewLearnCases.Update(corrected, Input(ReviewReplyIntent.Accepted, key: "F2"), out _).Expect.MustFind.ShouldHaveSingleItem().Source
            .ShouldBe("run 1a2b3c4d F2");
        ReviewLearnCases.Update(null, Input(ReviewReplyIntent.WrongDirection, suggestion: null), out var noSuggestion).Expect.MustNotSuggest.ShouldBeEmpty();
        noSuggestion.ShouldNotBeNull();
        ReviewLearnCases.CaseName(ReviewHost.GitHub, "acme/widgets", 19200, null).ShouldStartWith("widgets-19200-");
    }

    [Test]
    public void A_must_not_suggest_matches_a_pattern_in_its_window_and_a_case_without_text_or_pattern_is_refused()
    {
        var c = new ReviewEvalCase { Name = "p" };
        c.Expect.MustNotSuggest.Add(new ReviewEvalSuggestionExpectation { File = "values.yaml", Lines = [10, 14], Pattern = "temporar(y|ily)" });
        ReviewEvals.Score(c, Run(Finding("Make it temporary."))).Passed.ShouldBeFalse();
        ReviewEvals.Score(c, Run(Finding("Make it temporary.", line: 40))).Passed.ShouldBeTrue("outside the line window");
        ReviewEvals.Score(c, Run(Finding("Document the reason."))).Passed.ShouldBeTrue();

        var root = Path.Combine(Path.GetTempPath(), "antiphon-learn-eval-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "s"));
            File.WriteAllText(Path.Combine(root, "s", "bad.yaml"), "repo: acme/widgets\nprNumber: 1\nexpect:\n  mustNotSuggest:\n    - file: a.cs\n");
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "s")).ParamName.ShouldBe("bad.expect.mustNotSuggest[0]");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static (ReviewEvalScore Baseline, ReviewEvalScore Candidate) Ab(bool candidateFindsGolden, bool candidateFixesNew)
    {
        var golden = new ReviewEvalCase { Name = "lease-golden" };
        golden.Expect.MustFind.Add(new ReviewEvalFindingExpectation { File = "src/Lease.cs", MinSeverity = "major" });
        var fresh = ReviewLearnCases.Update(null, Input(ReviewReplyIntent.WrongDirection), out _);
        fresh.Name = "widgets-19200-x";
        var lease = new ReviewEvalFinding("F1", "src/Lease.cs", 12, ReviewSeverity.Major, "Released before the save", "", true);
        var baseline = ReviewEvals.Summarise("base0001", "ab-x", [ReviewEvals.Score(golden, Run(lease)), ReviewEvals.Score(fresh, Run(Finding(Rejected)))]);
        var candidate = ReviewEvals.Summarise("cand0001", "ab-x", [
            ReviewEvals.Score(golden, candidateFindsGolden ? Run(lease) : Run()),
            ReviewEvals.Score(fresh, Run(Finding(candidateFixesNew ? Followed : Rejected))),
        ]);
        return (baseline, candidate with { Diff = ReviewEvals.Diff(candidate, baseline) });
    }

    private static ReviewLearnSignal Signal(double? confidence, string classifier = "model") => new()
    {
        Id = Guid.NewGuid(), Kind = "reply-intent", FindingKey = "F1", ActorLogin = "dana", Outcome = ReviewReplyIntent.WrongDirection,
        Classifier = classifier, Confidence = confidence,
    };

    [Test]
    public void A_patch_that_drops_an_existing_must_find_is_gated_and_a_clean_one_with_a_sure_classifier_merges()
    {
        var (baseline, candidate) = Ab(candidateFindsGolden: true, candidateFixesNew: true);
        var merge = ReviewLearnEvals.Decide(baseline, candidate, ["widgets-19200-x"], [Signal(0.9)], 0.7, "learn-1a2b3c4d");
        merge.Decision.ShouldBe(ReviewLearnEvals.Merge, string.Join("; ", merge.Reasons));
        var fresh = merge.Cases.Single(r => r.New);
        (fresh.BaselinePassed, fresh.CandidatePassed).ShouldBe((false, true));
        fresh.Improvements.ShouldContain(e => e.StartsWith("must not suggest ", StringComparison.Ordinal));
        merge.Variants.Select(v => v.Passed).ShouldBe([1, 2]);
        ReviewLearnEvals.Summary(merge).ShouldStartWith("A/B passed (merge): new case fails -> passes;");

        // Dropping the golden must-find (a merge-blocking regression) is not merged without a person.
        var (b2, c2) = Ab(candidateFindsGolden: false, candidateFixesNew: true);
        var dropped = ReviewLearnEvals.Decide(b2, c2, ["widgets-19200-x"], [Signal(0.9)], 0.7, "learn-1a2b3c4d");
        dropped.Decision.ShouldBe(ReviewLearnEvals.Gate);
        dropped.Reasons.ShouldHaveSingleItem().ShouldContain("The golden case lease-golden regresses: must find src/Lease.cs");
        dropped.Cases.Single(r => r.Case == "lease-golden").Regressions.ShouldHaveSingleItem();

        // A new case that still fails, a regex reading and a low confidence each gate; a person's correction is sure.
        var (b3, c3) = Ab(candidateFindsGolden: true, candidateFixesNew: false);
        ReviewLearnEvals.Decide(b3, c3, ["widgets-19200-x"], [Signal(0.9)], 0.7, "v").Reasons.ShouldHaveSingleItem()
            .ShouldStartWith("The new case widgets-19200-x does not pass with the patch");
        ReviewLearnEvals.Decide(baseline, candidate, ["widgets-19200-x"], [Signal(0.55)], 0.7, "v").Decision.ShouldBe(ReviewLearnEvals.Gate);
        ReviewLearnEvals.Decide(baseline, candidate, ["widgets-19200-x"], [Signal(null, "regex")], 0.7, "v").LowConfidence.ShouldHaveSingleItem();
        ReviewLearnEvals.Decide(baseline, candidate, ["widgets-19200-x"], [Signal(null, "user")], 0.7, "v").Decision.ShouldBe(ReviewLearnEvals.Merge);

        var proposal = new ReviewLearnProposal { Id = Guid.NewGuid(), EvalSuite = "ab-1a2b3c4d", EvalVariant = "learn-1a2b3c4d" };
        var table = ReviewLearnEvals.Table(proposal, dropped);
        table.ShouldContain("**Decision: gate.**");
        table.ShouldContain("| Variant | Eval | Cases passed | Must-find recall | Must-not-post failures | Noise | Placement | Cost |");
        table.ShouldContain("| `lease-golden` | passes | fails | regressed: must find src/Lease.cs");
        table.ShouldContain("| `widgets-19200-x` (new) | fails | passes |");
    }

    [Test]
    public void The_estimate_uses_earlier_case_costs_and_the_candidate_file_is_written_into_its_layer()
    {
        ReviewLearnEvals.Estimate(["a", "b", "c"], new Dictionary<string, decimal> { ["a"] = 0.2m, ["b"] = 0m }, 0.5m).ShouldBe(2 * (0.2m + 0.5m + 0.5m));
        ReviewLearnEvalService.BundleRelative(".antiphon/review/prompts/learn-1a2b3c4d.patch.md").ShouldBe("prompts/learn-1a2b3c4d.patch.md");
        ReviewLearnEvalService.BundleRelative("teams/payments/checks/learn/new-1.md").ShouldBe("checks/learn/new-1.md");
        ReviewLearnEvalService.BundleRelative("teams/payments/checks.patch.yaml").ShouldBe("checks.patch.yaml");

        var team = new ReviewBundle(ReviewLayerKinds.Team, "acme/payments", ReviewHost.GitHub, "acme/review", "teams/payments", new string('1', 40), true, null,
            new Dictionary<string, string> { ["layer.yaml"] = "name: payments\n" }, []);
        var hash = team.Hash;
        var file = new ReviewLayerFileOverride { Layer = "team", Path = "prompts/learn-1a2b3c4d.patch.md", Text = "---\npatches: check:X\n---\n@append prompt\nx\n" };
        var written = ReviewLayerFileOverride.Apply([team], [file]).ShouldHaveSingleItem();
        (written.Candidate, written.Files.Count).ShouldBe((true, 2));
        written.Hash.ShouldNotBe(hash, "the hash is of the files with the candidate");
        var repo = ReviewLayerFileOverride.Apply([team], [file with { Layer = "repo" }],
            () => new ReviewBundle(ReviewLayerKinds.Repo, "acme/widgets", ReviewHost.GitHub, "acme/widgets", ReviewBundleLayout.RepoRoot, new string('a', 40), true,
                null, new Dictionary<string, string>(), []));
        repo.Select(b => b.Kind).ShouldBe([ReviewLayerKinds.Team, ReviewLayerKinds.Repo]);
        repo[1].File("prompts/learn-1a2b3c4d.patch.md").ShouldNotBeNull();
        (file with { Path = "../x.md" }).Problem().ShouldNotBeNull();
        (file with { Layer = "facet" }).Problem().ShouldNotBeNull();
    }
}
