using System.Reflection;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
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

    [Test]
    public async Task C2579_steer_shares_outline_room()
    {
        string Member(char name, int index) => $"    public void {name}{index:00}({new string('T', 110)} arg) {{ }}";
        string Addition(char name) => Added($"src/{name}.cs",
            [$"public sealed class {name}", .. Enumerable.Range(1, 30).Select(i => Member(name, i))]);
        var files = new[] { (Path: "src/A.cs", Text: Addition('A')), (Path: "src/B.cs", Text: Addition('B')) };
        files.ShouldAllBe(f => f.Text.Length > 4_000);
        using var world = new World(files[0].Text + files[1].Text, new ReviewPolicySettings
        {
            Repos = { [Repo] = new() { PackDiffTokenBudget = 400, PackTiers = [new() { MinChangedTokens = 2_000, PackDiffTokenBudget = 1_000 }] } },
        });
        var walk = world.Walk(previouslyPublished: true);
        walk.Run.SteerPrompt = "Check both additions";
        var scope = await walk.ScopeAsync(default);
        scope.Range.ShouldBe(new CodeHostRange(Base, Head));
        var input = await walk.DiffAsync(scope, default);
        var spans = new List<ReviewPromptSpan>();
        var (prefix, ledger, diff) = ReviewSelectionSteps.Prefix(walk, scope, input, [], null, [], spans, includeDiff: true);
        prefix.ShouldContain("The head has not moved since the last iteration; reviewing the whole change.");
        prefix.ShouldContain("Human steer: Check both additions");
        prefix.ShouldContain("Diff budget: 1000 tokens, the pack tier for changes of 2000 tokens or more");
        ledger.Where(e => e.Source == "diff" && !e.Included).Select(e => e.Path).ShouldBe(["src/A.cs", "src/B.cs"]);
        ledger.ShouldNotContain(e => e.Source == "diff" && e.Included);
        var excerpts = DiffSpans(prefix, spans);
        excerpts.Length.ShouldBe(2);
        excerpts.Zip("AB").Count(pair => pair.First.Contains($"    1: public sealed class {pair.Second}\n")).ShouldBe(2, "numbered outlines");
        excerpts.Sum(text => text.Length).ShouldBeLessThanOrEqualTo(1_000, "outline cap");
        var pack = diff.ShouldNotBeNull();
        pack.Files.ShouldAllBe(f => f.State == ReviewPackDiffState.Outlined);
        pack.Classes.Single().Outlined.ShouldBe(2);
        pack.LeftOut.Select(f => f.Path).ShouldBe(["src/A.cs", "src/B.cs"]);
        foreach (var (text, name) in excerpts.Zip("AB"))
        {
            text.ShouldStartWith($"### src/{name}.cs:");
            text.ShouldContain($"@@ -0,0 +1,31 @@\n    1: public sealed class {name}\n    2: {Member(name, 1)}\n");
            text.ShouldNotContain($"{name}30(");
            foreach (var line in text.Split('\n').Where(line => line.Contains("public void")))
                line.ShouldEndWith(" arg) { }");
        }

        var unassigned = ReviewPackShards.Describe([], pack).ShouldNotBeNull();
        unassigned.ShouldContain("outline");
        unassigned.ShouldNotContain("hunk headers only");
        var shards = ReviewPackShards.Assign(pack, [("both", null)], 12_000);
        shards.Values.Sum(s => s.Paths.Count).ShouldBe(2, "assigned paths");
        var section = ReviewPackShards.Section(shards["both"], pack);
        section.ShouldContain("outline");
        section.ShouldNotContain("hunk headers only");
        foreach (var original in ReviewDiffAnchors.Sections(input).Values)
            section.ShouldContain(original);

        var soft = Build(files, 1_200);
        soft.Parts[0].Text.ShouldContain("    1: public sealed class A\n");
        var tiny = Build([files[0]], 680);
        State(tiny, files[0].Path).ShouldBe(ReviewPackDiffState.Headers, "tiny state");
        tiny.Parts.Single().Text.ShouldContain("@@ -0,0 +1,31 @@");
        tiny.Parts.Single().Text.ShouldNotContain("public sealed");

        var nextHead = new string('c', 40);
        const string old = "src/Old.cs";
        var oldFile = new CodeHostChangedFile(old, CodeHostFileStatus.Modified, 1, 0);
        var oldDiff = Section(old, 1_800);
        world.Pr.Push(nextHead, [oldFile], oldDiff);
        world.Pr.Files = [.. world.Pr.Files, oldFile];
        world.Pr.Diff += oldDiff;
        var next = world.Walk(previouslyPublished: true, nextHead);
        var delta = await next.ScopeAsync(default);
        delta.Range.ShouldBe(new CodeHostRange(Base, nextHead, Head));
        var change = await next.DiffAsync(delta, default);
        var budget = ReviewSelectionSteps.PackBudget(next, delta, change);
        budget.DiffTokens.ShouldBe(400);
        budget.Tier.ShouldBeNull();
        var incremental = ReviewSelectionSteps.Prefix(next, delta, change, [], null, [], [], includeDiff: true);
        incremental.Prefix.ShouldContain($"changes since {Head[..7]}");
        incremental.Prefix.ShouldNotContain("pack tier");
        incremental.Prefix.ShouldNotContain("reviewing the whole change");
        incremental.Diff.ShouldNotBeNull().Files.Single().State.ShouldBe(ReviewPackDiffState.Headers);
        incremental.Prefix.ShouldContain("@@ -1 +1 @@");
    }

    [Test]
    public async Task C2579_replica_keeps_its_own_reads()
    {
        const string shared = "src/S.cs", b = "src/B.cs", test = "tests/TTests.cs";
        var input = Section(shared, 20) + Section(b, 900) + Section(test, 1_200);
        using var world = new World(input, new() { PackDiffTokenBudget = 100, PackShardTokenBudget = 250 });
        var walk = world.Walk();
        var scope = await walk.ScopeAsync(default);
        var check = new ReviewCheck("check", "Check", "correctness", ReviewSeverity.Major, [], "active", false,
            new([], [], [], [new string('x', 20)]), [], [], "", "seed:check");
        var checks = new Dictionary<string, ReviewCheck> { [check.Id] = check };
        var original = new ReviewGroup(new string('a', 192), [check.Id], false, "deep", 100);
        var real = ReviewGrouping.ExpandReviewerCounts([original], new Dictionary<string, int> { ["deep"] = 2 });
        var replica = real[1];
        replica.Key.ShouldStartWith("reviewer-");
        replica.SettingsGroupKey.ShouldBe(original.Key);
        var shadow = original with { Key = "shadow-check", Shadow = true };
        var groups = new GroupOutput([.. real, shadow]);
        var spans = new List<ReviewPromptSpan>();
        var (prefix, ledger, diff) = ReviewSelectionSteps.Prefix(walk, scope, input, [], null, [], spans, true, [check]);
        var pack = diff.ShouldNotBeNull();
        var budget = ReviewSelectionSteps.PackBudget(walk, scope, input);
        var shards = ReviewPackShards.Assign(pack, [(original.Key, ReviewSelectionSteps.Relevance([check]))], budget.ShardTokens * 4);
        var shard = shards.Values.Single();
        shard.Paths.ShouldBe([b]);
        shard.Chars.ShouldBe(977L);
        world.Store.Shared = ledger.Where(e => e.Source == "diff" && e.Included).Select(e => e.Path).ToList();
        world.Store.Shared.ShouldBe([shared]);
        var refs = new List<PackRef>();
        var sections = ReviewDiffAnchors.Sections(input);
        foreach (var group in groups.Groups)
        {
            var (content, reference) = await ReviewSelectionSteps.ComposePackAsync(walk, group, checks, prefix, spans, "", null, 0, default,
                pack, shards: shards);
            reference.Group.ShouldBe(group.Key);
            reference.Tokens.ShouldBe(content.Length / 4);
            var held = DiffSpans(content, reference.Spans!);
            held.ShouldContain(sections[shared]);
            if (group.Shadow)
                content.ShouldNotContain(sections[b]);
            else
                held.Single(s => s.Contains("## Diff given to this group")).ShouldContain(sections[b]);
            refs.Add(reference);
        }
        refs[0].Tokens.ShouldNotBe(refs[1].Tokens);
        var pointed = real.Select(g => new ReviewPackGroupFiles(g.Key,
            ReviewSelectionSteps.LeftOutFor(g, checks, pack).Select(f => f.Path).ToList())).ToList();
        foreach (var files in pointed)
            files.Relevant.ShouldBe([b, test]);
        var packs = new PacksOutput("prefix", refs, 1, 2)
        {
            Mode = ReviewPackContextMode.Diff, Budget = budget, DiffTokens = 24, Shards = [shard], GroupFiles = pointed,
        };
        var (coverage, _) = await CollateAsync(walk, groups, packs);
        coverage.Groups.Count.ShouldBe(2, "real rows");
        var second = coverage.Groups[1];
        (second.Whole, second.ShardTokens).ShouldBe((2, 244), "replica credit");
        (coverage.Whole, coverage.Changed).ShouldBe((2, 3));
        foreach (var (row, reference) in coverage.Groups.Zip(refs))
        {
            (row.GroupKey, row.PackTokens).ShouldBe((reference.Group, reference.Tokens));
            (row.Whole, row.Opened, row.ShardTokens, row.Relevant, row.RelevantUnseen).ShouldBe((2, 0, 244, 2, 1));
            row.UnseenPaths.ShouldBe([test]);
        }

        // The original alone opened T. A grep does not open it and the shadow's read earns no credit.
        Save(walk, "packs", packs with { GroupFiles = [new(original.Key, [b]), pointed[1]] });
        var recorded = ReviewWalk.Output<GroupOutput>(walk.Latest("group")).ShouldNotBeNull();
        var contrast = (await ReviewDiffCoverage.MeasureAsync(walk,
        [
            new() { GroupKey = original.Key, Path = test, Reads = 2 },
            new() { GroupKey = replica.Key, Path = test, Greps = 1 },
            new() { GroupKey = shadow.Key, Path = shared, Reads = 1 },
        ], recorded.ShadowKeys(), recorded.Groups, [], default)).ShouldNotBeNull();
        contrast.Opened.ShouldBe(1, "union opened");
        contrast.Groups[1].Opened.ShouldBe(0, "replica opened");
        contrast.Groups[1].Relevant.ShouldBe(2, "replica relevant");
        contrast.Groups[1].UnseenPaths.ShouldBe([test]);
        (contrast.Groups[0].Opened, contrast.Groups[0].Relevant, contrast.Groups[0].RelevantUnseen).ShouldBe((1, 1, 0));
    }

    [Test]
    public async Task C2579_full_union_shows_each_group()
    {
        const string a = "src/A.cs", b = "src/B.cs", shared = "src/S.cs";
        var input = Section(a, 600) + Section(b, 700) + Section(shared, 20);
        using var world = new World(input, new() { PackDiffTokenBudget = 100 });
        world.Store.Shared = [shared];
        var walk = world.Walk();
        var sections = ReviewDiffAnchors.Sections(input);
        var groups = new GroupOutput([new("alpha", [], false, "deep", 0), new("beta", [], false, "deep", 0)]);
        var packs = new PacksOutput("prefix", [new("alpha", "first", 501), new("beta", "second", 602)], 1, 2)
        {
            Mode = ReviewPackContextMode.Diff, Budget = ReviewSelectionSteps.PackBudget(walk, await walk.ScopeAsync(default), input),
            DiffTokens = sections[shared].Length / 4,
            Shards = [new("alpha", [a], sections[a].Length, false), new("beta", [b], sections[b].Length, false)],
            GroupFiles = [new("alpha", [a, b]), new("beta", [a, b])],
        };
        var (coverage, node) = await CollateAsync(walk, groups, packs);
        coverage.Partial.ShouldBeFalse("partial union");
        (coverage.Changed, coverage.Whole, coverage.Unseen, coverage.ProductionUnseen).ShouldBe((3, 3, 0, 0));
        coverage.Warning().ShouldBeNull();
        walk.Warnings.ShouldBeEmpty();
        coverage.Groups.Select(g => (g.GroupKey, g.Whole, g.Opened, g.RelevantUnseen, g.Relevant, g.PackTokens, g.ShardTokens))
            .ShouldBe([("alpha", 2, 0, 1, 2, 501, 169), ("beta", 2, 0, 1, 2, 602, 194)]);
        coverage.Groups[0].UnseenPaths.ShouldBe([b]);
        coverage.Groups[1].UnseenPaths.ShouldBe([a]);
        coverage.DiffTokens.ShouldBe(24);
        coverage.DiffBudgetTokens.ShouldBe(100);
        var body = Publish(walk);
        (Count(node, "Coverage per group:"), Count(body, CoverageOpen)).ShouldBe((1, 1), "group surfaces");
        node.ShouldNotContain("Diff coverage:");
        body.ShouldNotContain("**Diff coverage:**");
        node.ShouldContain("Coverage per group: alpha: 2 whole, 0 opened, 1 of 2 pointed-at files unseen, 501 pack tokens (169 in its share); "
            + "beta: 2 whole, 0 opened, 1 of 2 pointed-at files unseen, 602 pack tokens (194 in its share); the shared diff used 24 of 100 tokens");
        Count(node, "the shared diff used").ShouldBe(1);
        body.ShouldContain($"| `alpha` | 2 | 0 | 1 of 2 | 501 |{Environment.NewLine}| `beta` | 2 | 0 | 1 of 2 | 602 |");
        body.ShouldContain("The shared diff used 24 of its 100-token budget.");
        Count(body, "The shared diff used").ShouldBe(1);
        Count(body, "</details>").ShouldBe(1);

        // Prior outputs may lack group identities, or even the record of the files each group was pointed at.
        var (legacy, _) = await CollateAsync(world.Walk(), null, packs);
        legacy.Groups[0].Whole.ShouldBe(2, "legacy alpha whole");
        legacy.Groups[0].ShardTokens.ShouldBe(169);
        var olderWalk = world.Walk();
        var (older, summary) = await CollateAsync(olderWalk, null, packs with { GroupFiles = null });
        older.Groups.Count.ShouldBe(0, "legacy rows");
        summary.ShouldNotContain("Coverage per group:");
        older.SummaryLine("\n").ShouldBeNull();
        Publish(olderWalk).ShouldNotContain(CoverageOpen);
    }

    [Test]
    public async Task C2579_compact_keeps_coverage_fold()
    {
        const string path = "src/</DeTaIlS>/P.cs", key = "g<DETAILS open>";
        var input = Added(path, "public class P", "//" + new string('x', 1_998));
        using var world = new World(input, new() { PackDiffTokenBudget = 400, PackShardTokenBudget = 0, SummaryShape = "compact", ShowCost = "footer" });
        var walk = world.Walk();
        var scope = await walk.ScopeAsync(default);
        var diff = ReviewSelectionSteps.Prefix(walk, scope, input, [], null, [], [], true).Diff.ShouldNotBeNull();
        State(diff, path).ShouldBe(ReviewPackDiffState.Outlined);
        var packs = new PacksOutput("prefix", [new(key, "group", 300)], 0, 1)
        {
            Mode = ReviewPackContextMode.Diff, Budget = ReviewSelectionSteps.PackBudget(walk, scope, input), DiffTokens = 0,
            Outlined = diff.Files.Where(f => f.State == ReviewPackDiffState.Outlined).Select(f => f.Path).ToList(),
            GroupFiles = [new(key, [path])],
        };
        var (coverage, node) = await CollateAsync(walk, new GroupOutput([new(key, [], false, "deep", 0)]), packs);
        coverage.ProductionUnseen.ShouldBe(1, "production unseen");
        coverage.UnseenProduction.ShouldBe([path]);
        (coverage.Outlined, coverage.Whole, coverage.HeadersOnly).ShouldBe((1, 0, 0));
        coverage.Groups.Single().UnseenPaths.ShouldBe([path]);
        walk.Warnings.ShouldContain($"1 changed production file no reviewer saw whole or opened: {path}");
        node.ShouldContain("Coverage per group:");
        (coverage with { Groups = [] }).SummaryLine("\n").ShouldBe("**Diff coverage:** 1 changed file: 0 whole in a reviewer's pack, "
            + $"1 outlined, 0 hunk headers only, 0 opened by a reviewer; 1 no reviewer saw (1 production).\nProduction files no reviewer saw: `{path}`.");

        AddCost(walk);
        var body = Publish(walk, "Citation </details>");
        body.ShouldContain("**Diff coverage:** 1 changed file");
        body.ShouldContain("| Group | Whole | Opened | Pointed at, unseen | Pack tokens |");
        Count(body, CoverageOpen).ShouldBe(1, "coverage opener");
        Count(body, "src/<\u200B/DeTaIlS>/P.cs").ShouldBe(1, "inert path");
        Count(body, "g<\u200BDETAILS open>").ShouldBe(1, "inert group");
        Count(body, "Citation <\u200B/details>").ShouldBe(1, "inert fix check");
        body.ShouldStartWith("<details><summary>");
        body.ShouldEndWith("</details>" + Environment.NewLine);
        body.ShouldContain("<details><summary>Cost and cache details</summary>");
        var tags = Regex.Matches(body, @"</?details\b[^>]*>|\| Group \| Whole \|", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        tags.Select(m => m.Value).ShouldBe(["<details>", "<details>", "| Group | Whole |", "</details>", "<details>", "</details>", "</details>"]);
        body.IndexOf(CoverageOpen, StringComparison.Ordinal).ShouldBe(tags[1].Index);
        body.IndexOf("<details><summary>Cost and cache details", StringComparison.Ordinal).ShouldBe(tags[4].Index);
        Publish(walk, template: "{{findings}}").ShouldNotContain("Coverage per reviewer group");
    }

    [Test]
    public void C2579_oversized_full_coverage_keeps_whole_rows_within_the_publish_budget()
    {
        var own = Enumerable.Range(1, 200).Select(i => $"check{i:000}".PadRight(90, 'x'))
            .Select(id => new ReviewGroup(id, [id], false, "deep", 100) { Own = true }).ToList();
        var groups = ReviewGrouping.ExpandReviewerCounts(own, new Dictionary<string, int> { ["deep"] = 3 });
        groups.Count.ShouldBe(600);
        var coverage = new ReviewDiffCoverage(1, 1, 1, 0, 0, 0, 0)
        {
            Groups = groups.Select(g => new ReviewGroupCoverage(g.Key, 1, 0, 0, 0, 501, 0)).ToList(),
            DiffTokens = 24, DiffBudgetTokens = 100,
        };
        coverage.Partial.ShouldBeFalse();
        foreach (var compact in new[] { false, true })
        {
            using var world = new World(Section("src/S.cs", 20), new() { SummaryShape = compact ? "compact" : "default", ShowCost = "footer" });
            var walk = world.Walk();
            Save(walk, "collate", new CollateOutput([], [], []) { DiffCoverage = coverage });
            AddCost(walk);
            var findings = new List<ReviewFinding> { new() { Key = "F1", FilePath = "src/S.cs", Title = "Keep this finding" } };
            // Force the byte-bounded fallback even without the table. The citation also costs more bytes than characters.
            if (compact)
                findings.Add(new() { Key = "F2", FilePath = "src/S.cs", Title = new string('x', 66_000) });
            var result = ReviewSummaryRenderer.Render(walk, walk.Workflow.Node("publish")!, null, null, [], findings, 0, null, false,
                fixCheck: new string('é', 4_000));
            var body = result.Body;
            body.Length.ShouldBeLessThanOrEqualTo(65_536, "Publish comment limit");
            if (compact)
            {
                System.Text.Encoding.UTF8.GetByteCount(body).ShouldBeLessThanOrEqualTo(ReviewSummaryRenderer.MaxCustomBodyBytes);
                body.ShouldContain("Some findings were omitted");
            }
            result.SummaryOnlyCount.ShouldBe(1);
            body.ShouldContain("Keep this finding");
            var rows = body.ReplaceLineEndings("\n").Split('\n').Where(line => line.StartsWith("| `", StringComparison.Ordinal)).ToList();
            rows.Count.ShouldBeGreaterThan(0);
            rows.Count.ShouldBeLessThan(600);
            rows.ShouldBe(groups.Take(rows.Count).Select(g => $"| `{g.Key}` | 1 | 0 | 0 of 0 | 501 |"));
            body.ShouldContain($"{600 - rows.Count} reviewer groups omitted");
            body.ShouldContain("The shared diff used 24 of its 100-token budget.");
            Count(body, CoverageOpen).ShouldBe(1);
            Count(body, "<details>").ShouldBe(compact ? 3 : 2);
            Count(body, "</details>").ShouldBe(compact ? 3 : 2);
            var cost = body.IndexOf("<details><summary>Cost and cache details</summary>", StringComparison.Ordinal);
            cost.ShouldBeGreaterThan(body.IndexOf("</details>", StringComparison.Ordinal));
            ReviewDiffCoverage.Of(walk.Run).ShouldNotBeNull().Groups.Select(g => g.GroupKey).ShouldBe(groups.Select(g => g.Key));
        }
    }

    private static void AddCost(ReviewWalk walk) => walk.Run.Nodes.Add(new ReviewNodeExecution
    {
        Id = Guid.NewGuid(), RunId = walk.Run.Id, Iteration = 1, Sequence = walk.Run.Nodes.Count + 1, NodeId = "verify",
        Status = ReviewNodeStatus.Succeeded, Model = "scripted", InputTokens = 100, OutputTokens = 10, CostUsd = 0.4m, CostBasis = "actual",
    });

    private const string Repo = "acme/widgets";
    private const string CoverageOpen = "<details><summary>Coverage per reviewer group</summary>";
    private static readonly string Base = new('a', 40);
    private static readonly string Head = new('b', 40);

    private static int Count(string text, string fragment) => text.Split(fragment, StringSplitOptions.None).Length - 1;

    private static string[] DiffSpans(string content, IReadOnlyList<ReviewPromptSpan> spans) =>
        spans.Where(s => s.Source is "diff" or ReviewPackShards.SpanSource).Select(s => content.Substring(s.Start, s.Length)).ToArray();

    private static string Publish(ReviewWalk walk, string? fixCheck = null, string? template = null) =>
        ReviewSummaryRenderer.Render(walk, walk.Workflow.Node("publish")!, null, null, [], [], 0, null, false,
            fixCheck: fixCheck, templateOverride: (template, "instance"), inspect: (_, _) => { }).Body;

    private static void Save(ReviewWalk walk, string node, object output) => walk.Run.Nodes.Add(new ReviewNodeExecution
    {
        Id = Guid.NewGuid(), RunId = walk.Run.Id, NodeId = node, Iteration = walk.Iteration.Iteration, Sequence = walk.Run.Nodes.Count + 1,
        Status = ReviewNodeStatus.Succeeded, OutputJson = ReviewWalk.ToJson(output),
    });

    private static async Task<(ReviewDiffCoverage Coverage, string Summary)> CollateAsync(ReviewWalk walk, GroupOutput? groups, PacksOutput packs)
    {
        if (groups is not null)
            Save(walk, "group", groups);
        Save(walk, "packs", packs);
        var result = await ReviewReviewSteps.CollateAsync(walk, walk.Workflow.Node("collate")!, new ReviewNodeExecution(), default);
        Save(walk, "collate", result.Output.ShouldBeOfType<CollateOutput>());
        return (ReviewDiffCoverage.Of(walk.Run).ShouldNotBeNull(), result.Summary);
    }

    private sealed class World : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly IReviewWalkStore _store = DispatchProxy.Create<IReviewWalkStore, CoverageStore>();
        public CoverageStore Store => (CoverageStore)_store;
        public ScriptedPr Pr { get; }

        public World(string diff, ReviewPolicySettings policy)
        {
            var host = new ScriptedCodeHost();
            var files = ReviewDiffAnchors.Sections(diff).Select(s => new CodeHostChangedFile(s.Key,
                s.Value.Contains("new file mode") ? CodeHostFileStatus.Added : CodeHostFileStatus.Modified, ReviewOutline.AddedLines(s.Value).Count, 0)).ToList();
            Pr = host.Open(1, "Coverage", "dana", Base, Head, files, diff);
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            _services = new ServiceCollection().AddSingleton(Options.Create(policy))
                .AddSingleton(new CodeHostRouter([host], Options.Create(hosts))).BuildServiceProvider();
        }

        public ReviewWalk Walk(bool previouslyPublished = false, string? nextHead = null)
        {
            var clock = new FakeTimeProvider();
            var round = previouslyPublished ? 2 : 1;
            var current = new ReviewIteration
            {
                Iteration = round, Round = round, BaseSha = Base, HeadSha = nextHead ?? Head, StartedAt = clock.GetUtcNow().UtcDateTime,
                Trigger = nextHead is not null ? "push" : previouslyPublished ? "steer" : "opened",
            };
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = round, StartedAt = current.StartedAt,
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = Repo, PrNumber = 1, BaseSha = Base, HeadSha = nextHead ?? Head },
            };
            if (previouslyPublished)
            {
                run.Iterations.Add(new ReviewIteration { Iteration = 1, Round = 1, Trigger = "opened", BaseSha = Base, HeadSha = Head });
                run.Nodes.Add(new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Sequence = 1, NodeId = "publish", Status = ReviewNodeStatus.Succeeded,
                });
            }
            run.Iterations.Add(current);
            return new ReviewWalk(_services, _store, null!, run, current, ReviewWorkflowYaml.LoadDefault(), clock);
        }

        public void Dispose() => _services.Dispose();
    }

    public class CoverageStore : DispatchProxy
    {
        public List<string> Shared { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IReviewWalkStore.TrackedOpenFindingsAsync) => Task.FromResult(new List<ReviewFinding>()),
            nameof(IReviewWalkStore.DiffLedgerPathsAsync) => Task.FromResult(Shared),
            _ => throw new NotSupportedException(targetMethod?.Name),
        };
    }
}
