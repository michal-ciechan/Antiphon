using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #327: large pull requests. A file over a quarter of the budget waits for the smaller files of its class; an added file that does
/// not fit is outlined (its declarations with line numbers) instead of one <c>@@ -0,0</c> header; pack tiers and a repo's
/// PackDiffTokenBudget raise the budgets for large changes only; coverage says what each reviewer group saw.
/// </summary>
[Category("Unit")]
public sealed class ReviewPackSizeTests
{
    private static string Section(string path, int bodyChars) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n+{new string('x', bodyChars)}\n";

    private static string Added(string path, params string[] lines) =>
        $"diff --git a/{path} b/{path}\nnew file mode 100644\n--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{lines.Length} @@\n"
        + string.Concat(lines.Select(l => "+" + l + "\n"));

    private static ReviewPackDiff Build(params (string Path, string Section)[] files) => Build(files, 2_000);

    private static ReviewPackDiff Build((string Path, string Section)[] files, int budget, bool forDeck = false) =>
        ReviewPackDiff.Build(files.Select(f => f.Path).ToList(), files.ToDictionary(f => f.Path, f => f.Section), budget, forDeck: forDeck);

    private static ReviewPackDiffState State(ReviewPackDiff diff, string path) => diff.Files.Single(f => f.Path == path).State;

    [Test]
    public void C327_while_a_class_does_not_fit_a_large_file_waits_for_the_smaller_ones_of_its_class()
    {
        // Rank order alone would take the large file and one small one; the smaller files first take four.
        var diff = Build(("src/Big.cs", Section("src/Big.cs", 1_200)), ("src/A.cs", Section("src/A.cs", 300)), ("src/B.cs", Section("src/B.cs", 300)),
            ("src/C.cs", Section("src/C.cs", 300)), ("src/D.cs", Section("src/D.cs", 300)));
        new[] { "src/A.cs", "src/B.cs", "src/C.cs", "src/D.cs" }.ShouldAllBe(p => State(diff, p) == ReviewPackDiffState.Full);
        State(diff, "src/Big.cs").ShouldBe(ReviewPackDiffState.Headers);

        // Class order still comes first: a large production file that fits beats a small test file.
        var ranked = Build([("src/Big.cs", Section("src/Big.cs", 1_200)), ("tests/BigTests.cs", Section("tests/BigTests.cs", 300))], 1_500);
        (State(ranked, "src/Big.cs"), State(ranked, "tests/BigTests.cs")).ShouldBe((ReviewPackDiffState.Full, ReviewPackDiffState.Headers));
    }

    [Test]
    public void C327_an_added_file_over_the_budget_is_outlined_with_its_declarations_and_their_line_numbers()
    {
        string[] service =
        [
            "namespace Shop;", "", "public sealed class OrderService(IStore store)", "{",
            "    public async Task<Order> PlaceAsync(Cart cart, CancellationToken ct)", "    {", "        var order = new Order(cart);",
            $"        var note = \"{new string('n', 9_000)}\";", "        return order;", "    }", "", "    private readonly int _limit = 5;", "}",
        ];
        (string, string)[] files =
        [
            ("src/Fit.cs", Section("src/Fit.cs", 7_000)),
            ("src/Service/OrderService.cs", Added("src/Service/OrderService.cs", service)),
            ("src/Small.cs", Section("src/Small.cs", 400)),
            ("src/Old.cs", Section("src/Old.cs", 3_000)),
            ("config/orders.json", Added("config/orders.json", "{", "  \"limit\": 5,", $"  \"blob\": \"{new string('b', 1_000)}\",", "  \"currency\": \"GBP\"", "}")),
        ];
        var diff = Build(files, 8_000);

        (State(diff, "src/Small.cs"), State(diff, "src/Fit.cs")).ShouldBe((ReviewPackDiffState.Full, ReviewPackDiffState.Full));
        State(diff, "src/Service/OrderService.cs").ShouldBe(ReviewPackDiffState.Outlined);
        State(diff, "src/Old.cs").ShouldBe(ReviewPackDiffState.Headers, "a modified file keeps its hunk headers");
        State(diff, "config/orders.json").ShouldBe(ReviewPackDiffState.Outlined);
        var text = string.Concat(diff.Parts.Select(p => p.Text));
        text.ShouldContain("### src/Service/OrderService.cs: production file added, over the diff budget, +13 lines; outline of its declarations");
        text.ShouldContain("@@ -0,0 +1,13 @@\n    1: namespace Shop;\n    3: public sealed class OrderService(IStore store)\n"
            + "    5:     public async Task<Order> PlaceAsync(Cart cart, CancellationToken ct)\n   12:     private readonly int _limit = 5;\n");
        text.ShouldNotContain("nnnnnnnnnn");
        text.ShouldContain("### config/orders.json: config file added, over the diff budget, +5 lines; its first 5 lines",
            customMessage: "a file with no declaration shows its first lines");
        text.ShouldContain("    2:   \"limit\": 5,\n    3:   \"blob\": \"bbbb");
        text.ShouldNotContain(new string('b', 200), customMessage: "a long line is cut");
        diff.Classes.Single(c => c.Class == ReviewFileClass.Production).Describe().ShouldBe("2 of 4 production files (1 outlined, 1 as hunk headers)");
        diff.LeftOut.Select(f => f.Path).ShouldContain("src/Service/OrderService.cs", "an outlined file is still one to open");

        // A deck keeps hunk headers, and outlines stop at a quarter of the budget.
        State(Build(files, 8_000, forDeck: true), "src/Service/OrderService.cs").ShouldBe(ReviewPackDiffState.Headers);
        State(Build([files[0], files[1]], 600), "src/Service/OrderService.cs").ShouldBe(ReviewPackDiffState.Headers, "no room for its outline");
    }

    [Test]
    [Arguments("src/A.cs", "public sealed class OrderService", true)]
    [Arguments("src/A.cs", "    internal static string Name => \"x\";", true)]
    [Arguments("src/A.cs", "    public int Count { get; set; }", true)]
    [Arguments("src/A.cs", "[Test] public void Runs()", true)]
    [Arguments("src/a.ts", "export const handler = async (event) => {", true)]
    [Arguments("src/a.ts", "export default function App() {", true)]
    [Arguments("src/a.py", "async def fetch(url):", true)]
    [Arguments("src/a.go", "func (s *Server) Run(ctx context.Context) error {", true)]
    [Arguments("src/a.rs", "pub(crate) fn parse(input: &str) -> Result<()> {", true)]
    [Arguments("docs/a.md", "## Configuration", true)]
    [Arguments("src/A.cs", "        return new Order(cart);", false)]
    [Arguments("src/A.cs", "        new Order(cart);", false)]
    [Arguments("src/A.cs", "        if (cart is null) throw new ArgumentNullException();", false)]
    [Arguments("src/A.cs", "// public class Commented", false)]
    [Arguments("src/A.cs", "#region Helpers", false)]
    [Arguments("docs/a.md", "Some prose about class names.", false)]
    public void C327_the_outline_keeps_declarations_not_statements(string path, string line, bool declaration) =>
        ReviewOutline.IsSignature(path, line).ShouldBe(declaration);

    [Test]
    public void C327_a_pack_tier_or_a_repo_budget_raises_the_pack_budgets_for_large_changes_only()
    {
        var policy = new ReviewPolicySettings
        {
            PackDiffTokenBudget = 24_000,
            PackTiers =
            [
                new() { MinChangedTokens = 100_000, PackDiffTokenBudget = 120_000, FullDiffTokens = 130_000 },
                new() { MinChangedTokens = 40_000, PackDiffTokenBudget = 60_000 },
            ],
        };
        policy.PackBudgetFor(10_000).ShouldBe(new ReviewPackBudget(24_000, 24_000, 0, 10_000, null));
        policy.PackBudgetFor(40_000).ShouldBe(new ReviewPackBudget(60_000, 24_000, 0, 40_000, 40_000), "fields a tier leaves unset keep the plain value");
        policy.PackBudgetFor(140_000).ShouldBe(new ReviewPackBudget(120_000, 24_000, 130_000, 140_000, 100_000));

        policy.Repos["acme/big"] = new() { PackDiffTokenBudget = 50_000, PackTiers = [] };
        policy.ForRepo("acme/big").Policy.PackBudgetFor(140_000).ShouldBe(new ReviewPackBudget(50_000, 24_000, 0, 140_000, null),
            "a repo's tiers replace the instance's whole");
        policy.ForRepo("acme/other").Policy.PackBudgetFor(140_000).DiffTokens.ShouldBe(120_000);

        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings
        {
            PackTiers = [new() { MinChangedTokens = -1 }, new() { MinChangedTokens = 5, PackDiffTokenBudget = 0 }, new() { MinChangedTokens = 5, FullDiffTokens = 190_000 }],
            Repos = { ["acme/x"] = new() { PackDiffTokenBudget = 0 } },
        }).ShouldBe(
        [
            "Review:Policy:PackTiers:0:MinChangedTokens must be 0 or more.",
            "Review:Policy:PackTiers:1:PackDiffTokenBudget must be above 0.",
            "Review:Policy:PackTiers:2:MinChangedTokens 5 is set by an earlier tier.",
            "Review:Policy:PackTiers:2:FullDiffTokens must be at most 150000 tokens, three quarters of ReviewerContextTokens (200000), so the pack leaves room in the reviewer's context window.",
            "Review:Policy:Repos:acme/x:PackDiffTokenBudget must be above 0.",
        ], ignoreOrder: true);
    }

    [Test]
    public void C327_coverage_says_what_each_reviewer_group_saw_and_counts_outlined_files()
    {
        string[] changed = ["src/A.cs", "src/B.cs", "src/C.cs", "src/New.cs", "tests/ATests.cs"];
        var groups = ReviewDiffCoverage.MeasureGroups(changed.ToHashSet(), new HashSet<string> { "src/A.cs" },
            [("security", 31_000), ("data", 36_000)],
            [new ReviewPackShard("data", ["src/B.cs"], 4_000, false)],
            [new ReviewPackGroupFiles("security", ["src/B.cs", "src/C.cs"]), new ReviewPackGroupFiles("data", ["src/B.cs", "src/C.cs", "src/New.cs"])],
            [
                new ReviewContextRead { GroupKey = "security", Path = "src/C.cs", Reads = 1 },
                new ReviewContextRead { GroupKey = "data", Path = "src/New.cs", Reads = 2 },
                new ReviewContextRead { GroupKey = "data", Path = "README.md", Reads = 1 },
            ]);
        groups.Select(g => (g.GroupKey, g.Whole, g.Opened, g.Relevant, g.RelevantUnseen, g.PackTokens, g.ShardTokens)).ShouldBe(
        [
            ("security", 1, 1, 2, 1, 31_000, 0),
            ("data", 2, 1, 3, 1, 36_000, 1_000),
        ]);
        groups[0].UnseenPaths.ShouldBe(["src/B.cs"], "whole only in the data group's share");
        groups[1].UnseenPaths.ShouldBe(["src/C.cs"]);

        var coverage = ReviewDiffCoverage.Measure(3, changed.Select(p => (p, p.StartsWith("tests/") ? ReviewFileClass.Test : ReviewFileClass.Production)).ToList(),
            new HashSet<string> { "src/A.cs", "src/B.cs" }, new HashSet<string> { "src/C.cs", "src/New.cs" }, [], new HashSet<string> { "src/New.cs" }) with
        {
            Groups = groups, DiffBudgetTokens = 24_000, DiffTokens = 23_900, PackTier = 40_000, ChangedTokens = 140_000,
        };
        (coverage.Whole, coverage.Outlined, coverage.HeadersOnly, coverage.Unseen).ShouldBe((2, 1, 2, 1));
        coverage.Describe().ShouldStartWith("5 changed files: 2 whole in a reviewer's pack, 1 outlined, 2 hunk headers only, 2 opened by a reviewer; 1 no reviewer saw (0 production)");
        coverage.DescribeGroups().ShouldBe("security: 1 whole, 1 opened, 1 of 2 pointed-at files unseen, 31,000 pack tokens; "
            + "data: 2 whole, 1 opened, 1 of 3 pointed-at files unseen, 36,000 pack tokens (1,000 in its share); "
            + "the shared diff used 23,900 of 24,000 tokens (pack tier 40,000+)");
        var summary = coverage.SummaryLine("\n")!;
        summary.ShouldContain("<details><summary>Coverage per reviewer group</summary>");
        summary.ShouldContain("| `security` | 1 | 1 | 1 of 2 | 31,000 |");
        summary.ShouldContain("The shared diff used 23,900 of its 24,000-token budget (the pack tier for changes of 40,000 tokens or more).");
    }

    [Test]
    public void C327_the_unseen_production_list_is_complete_for_the_run_page()
    {
        var changed = Enumerable.Range(0, 120).Select(i => ($"src/F{i:000}.cs", ReviewFileClass.Production)).ToList();
        var coverage = ReviewDiffCoverage.Measure(1, changed, new HashSet<string>(), new HashSet<string>(), []);
        coverage.UnseenProduction.Count.ShouldBe(120);
        coverage.SummaryLine("\n")!.ShouldContain("and 110 more.", customMessage: "the summary comment still names ten");
    }
}
