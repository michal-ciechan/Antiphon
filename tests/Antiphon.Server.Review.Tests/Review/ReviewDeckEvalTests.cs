using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #220: a deck eval case is a pinned pull request, the metrics count words, identifiers, references and claims, and a blind
/// pairwise judge sees Deck 1 and Deck 2 with no variant names. The report carries the win rate and the generation cost.
/// </summary>
[Category("Unit")]
public sealed class ReviewDeckEvalTests
{
    private const string BaseSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HeadSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    // Leading spaces on the context lines are the diff. A raw string would strip them.
    private const string Diff =
        "diff --git a/src/Retry.cs b/src/Retry.cs\n" +
        "--- a/src/Retry.cs\n" +
        "+++ b/src/Retry.cs\n" +
        "@@ -10,3 +10,4 @@ class Retry\n" +
        " public void Run()\n" +
        "-        return 1;\n" +
        "+        var limit = MaxAttempts;\n" +
        " }\n";

    private const string Body = "Tested manually against staging.";

    [Test]
    public void Load_requires_a_pinned_base_and_head()
    {
        var root = Path.Combine(Path.GetTempPath(), "deck-eval-" + Guid.NewGuid().ToString("N"));
        try
        {
            Write(root, "pinned", "alpha.yaml",
                "host: GitHub\nrepo: acme/widgets\nprNumber: 7\n" +
                $"baseSha: {BaseSha}\nheadSha: {HeadSha}\nexpect: {{}}\n");
            var cases = ReviewDeckEvals.Load(root, "pinned");
            cases.Count.ShouldBe(1);
            cases[0].Name.ShouldBe("alpha");
            (cases[0].BaseSha, cases[0].HeadSha).ShouldBe((BaseSha, HeadSha));

            Write(root, "open", "local.yaml", """
                host: Local
                repo: acme/widgets
                expect: {}
                """);
            Should.Throw<ArgumentException>(() => ReviewDeckEvals.Load(root, "open"))
                .Message.ShouldContain("baseSha and headSha");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Measure_counts_words_verbatim_identifiers_unresolved_references_and_factual_errors()
    {
        var metrics = ReviewDeckEvals.Measure(Story(), Diff, Body);

        metrics.WordsPerSlide.ShouldBe(31);
        metrics.VerbatimIdentifierShare.ShouldBe(0.5);
        metrics.UnresolvedReferences.ShouldBe(2);
        metrics.FactualErrors.ShouldBe(2);
    }

    [Test]
    public async Task A_pairwise_run_hides_variant_names_and_reports_the_win_rate_and_cost()
    {
        var cases = Cases("alpha", "beta");
        var house = Variant("house", "Repo voice wins.", "Company voice only.");
        var plain = Variant("plain", "Company voice only.", "Repo voice wins.");
        house.PromptFor().Instructions.ShouldContain("Repo voice wins.");
        house.PromptFor().Instructions.ShouldNotContain("Company voice only.");

        const int seed = 7;
        var views = new List<ReviewDeckJudgeView>();
        var reports = await ReviewDeckEvals.RunAsync(cases, [house, plain], Generate, Judge, humanJudge: null, seed, CancellationToken.None);

        views.Count.ShouldBe(2);
        views.ShouldAllBe(v => v.LeftLabel == ReviewDeckEvals.DeckOne && v.RightLabel == ReviewDeckEvals.DeckTwo
            && !v.LeftJson.Contains("house") && !v.RightJson.Contains("plain") && !v.LeftJson.Contains("plain") && !v.RightJson.Contains("house"));

        var expected = new Dictionary<string, int> { ["house"] = 0, ["plain"] = 0 };
        foreach (var name in cases.Select(c => c.Name))
            expected[ReviewDeckEvals.Swap(name, seed) ? "plain" : "house"]++;

        var houseReport = reports.Single(r => r.Variant == "house");
        var plainReport = reports.Single(r => r.Variant == "plain");
        houseReport.WordsPerSlide.ShouldBe(31);
        houseReport.VerbatimIdentifierShare.ShouldBe(0.5);
        houseReport.UnresolvedReferences.ShouldBe(4);
        houseReport.FactualErrors.ShouldBe(4);
        houseReport.CostUsd.ShouldBe(0.8m);
        houseReport.Pairs.ShouldBe(2);
        houseReport.Wins.ShouldBe(expected["house"]);
        houseReport.WinRate.ShouldBe(expected["house"] / 2d);
        plainReport.CostUsd.ShouldBe(0.2m);
        plainReport.Wins.ShouldBe(expected["plain"]);
        plainReport.WinRate.ShouldBe(expected["plain"] / 2d);
        (houseReport.Wins + plainReport.Wins).ShouldBe(2);

        Task<ReviewDeckJudgeVote> Judge(ReviewDeckJudgeView view, CancellationToken _)
        {
            views.Add(view);
            return Task.FromResult(new ReviewDeckJudgeVote(ReviewDeckEvals.DeckOne, "clearer", 9m));
        }
    }

    [Test]
    public async Task A_model_and_a_human_who_disagree_tie()
    {
        var reports = await ReviewDeckEvals.RunAsync(Cases("alpha"), [Variant("house", "Repo voice wins.", "Company voice only."),
            Variant("plain", "Company voice only.", "Repo voice wins.")], Generate,
            (_, _) => Task.FromResult(new ReviewDeckJudgeVote(ReviewDeckEvals.DeckOne, "model")),
            (_, _) => Task.FromResult(new ReviewDeckJudgeVote(ReviewDeckEvals.DeckTwo, "human")), 1, CancellationToken.None);

        reports.ShouldAllBe(r => r.Wins == 0 && r.Pairs == 1 && r.WinRate == 0);
    }

    private static Task<ReviewDeckEvalSample> Generate(ReviewEvalCase evalCase, ReviewDeckEvalVariant variant, CancellationToken _) =>
        Task.FromResult(new ReviewDeckEvalSample(Story(), variant.Name == "house" ? 0.4m : 0.1m, Diff, Body));

    private static IReadOnlyList<ReviewEvalCase> Cases(params string[] names) =>
        names.Select(name => new ReviewEvalCase { Name = name, Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, BaseSha = BaseSha, HeadSha = HeadSha }).ToList();

    private static ReviewDeckEvalVariant Variant(string name, string repoLine, string companyLine)
    {
        var org = new ReviewBundle(ReviewLayerKinds.Org, "acme", ReviewHost.GitHub, "acme", "", new string('c', 40), true, null,
            new Dictionary<string, string> { ["prompts/pr-deck/style.md"] = $"<!-- @section: claims -->\n{companyLine}\n" }, []);
        var repo = new ReviewBundle(ReviewLayerKinds.Repo, "acme/widgets", ReviewHost.GitHub, "acme/widgets", "", new string('d', 40), true, null,
            new Dictionary<string, string> { ["prompts/pr-deck/style.md"] = $"<!-- @section: claims -->\n{repoLine}\n" }, []);
        return new ReviewDeckEvalVariant(name, [org, repo]);
    }

    private static DeckStory Story()
    {
        var pr = new DeckPr("GitHub", "acme/widgets", 7, "Retry", BaseSha, HeadSha, null, null, null, []);
        var summary = new DeckSummaryBlock(
            new DeckText("Adds MaxAttempts", "verified"),
            new DeckText("checked on staging", "documented"),
            [
                new DeckText("unobtainium capacitor", "verified"),
                new DeckText("quantum ledger", "documented"),
                new DeckText("maybe later", "inferred"),
            ],
            new DeckTotals(1, 1, 1, 0, 0),
            new DeckRisk("low", new DeckText("low risk here", "inferred")));
        var flow = new DeckFlowBlock("f1", "Call path",
            [new DeckFlowNode("n1", "limit", "changed", [], new DeckRef("src/Retry.cs", 11, true), "MaxAttempts", "verified")], []);
        var question = new DeckQuestionBlock("minor", new DeckText("See src/missing.cs:4 please", "inferred"), "please check `NoSuchSymbol`",
            [new DeckRef("gone.cs", 9, false)], "model", null);
        var plan = new DeckPlanBlock([new DeckText("ship it", "inferred")]);
        var card = new DeckCardBlock("uses `NoSuchSymbol`", new DeckText("fine", "inferred"));
        return new DeckStory(1, pr, [new DeckSlide("Review", "Retry change", "single", [[summary, flow, question, plan, card]])]);
    }

    private static void Write(string root, string suite, string file, string yaml)
    {
        var folder = Path.Combine(root, suite);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, file), yaml.ReplaceLineEndings("\n"));
    }
}
