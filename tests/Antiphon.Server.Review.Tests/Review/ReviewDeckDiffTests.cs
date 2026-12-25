using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewDeckDiffTests
{
    private const string Answer = """
        {"summary":{"headline":"Invoice totals","why":"Rounding","risk":{"level":"low","reason":"local"}},"flows":[],"questions":[],"rollout":[]}
        """;

    private static string Section(string path, string marker, int padding = 0) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -0,0 +1 @@\n+{marker}{new string('x', padding)}\n";

    private static ReviewDeckInputs Inputs(string? diff) => new("github", "acme/widgets", 7, "Rounding", "base", "head", null, null, null,
        diff, [new("logo.png", CodeHostFileStatus.Modified, 0, 0)], null, null, [], null, null, null);

    private static string Diff(CompletionRequest request) => request.Inputs.Single(i => i.Name == "deck.diff").Body;

    private static DeckStory Story(ReviewDeckDraft draft) => new(ReviewDeckSchema.Version,
        ReviewDeckBuilder.PrBlock(draft.Inputs, draft.FocusFile), [new DeckSlide("The change", "Totals", "single", [])]);

    private static Task<string?> NoFile(string path, CancellationToken ct) => Task.FromResult<string?>(null);

    private static (string Path, string State)[] Coverage(JsonElement story)
    {
        story.TryGetProperty("diffCoverage", out var files).ShouldBeTrue("readers need the coverage of the actual deck.diff input");
        return files.EnumerateArray().Select(f => (f.GetProperty("path").GetString()!, f.GetProperty("state").GetString()!)).ToArray();
    }

    [Test]
    [Arguments("reviewer", "outline", false)]
    [Arguments("reviewer", "summary", true)]
    [Arguments("reviewer", "questions", true)]
    [Arguments("reviewer", "rollout", false)]
    [Arguments("release", "outline", false)]
    [Arguments("release", "rollout", true)]
    public void Short_calls_keep_body_selected_checks_host_results_and_test_rows_beside_the_ranked_diff(string kind, string section, bool first)
    {
        var diff = Section("A/InvoiceTests.cs", "[Test] public void Old_clients_can_read_invoices() {} // ", 9_000)
            + Section("src/Invoice.cs", "RoundAfterSumming()");
        var inputs = Inputs(diff) with
        {
            Body = "Older clients ignore the new value. No configuration change. Tested manually on staging.\n"
                + new string('b', 7_000) + "BODY_TAIL",
            Selection = new SelectOutput("repo", [],
            [
                new("API-1", "Read legacy invoices", "api", ReviewSeverity.Minor, 0.8, true, "applies"),
                new("API-2", "Unselected", "api", ReviewSeverity.Major, 0.1, false, "unrelated"),
            ]),
            Signals = new([new("linux-build", "completed", "failure"), new("smoke", "in_progress", null)], []),
        };
        var draft = ReviewDeckBuilder.Prepare(inputs, ReviewFileClassifier.Default, kind);
        var kicker = section switch { "questions" => "Questions", "rollout" => "Rollout", _ => "The change" };
        var story = Story(draft) with { Slides = [new(kicker, "Totals", "single", [])], DiffCoverage = draft.Diff.Coverage };
        var request = section == "outline" ? ReviewDeckBuilder.OutlineRequest(draft)
            : ReviewDeckBuilder.SlideRequest(draft, story, 0, section, first);
        var parts = request.Inputs.ToDictionary(i => i.Name, i => i.Body);
        parts["deck.diff"].ShouldContain("+RoundAfterSumming()");
        parts["deck.diff"].ShouldNotContain("Old_clients_can_read_invoices");
        parts.Values.ShouldAllBe(v => !v.Contains("diffCoverage"));
        parts.Keys.ShouldContain("deck.body");
        parts["deck.body"].ShouldContain("Older clients ignore the new value. No configuration change.");
        parts["deck.body"].Length.ShouldBeLessThanOrEqualTo(6_000);
        parts["deck.body"].ShouldEndWith("[Truncated]");
        parts["deck.body"].ShouldNotContain("BODY_TAIL");
        parts["deck.checks"].ShouldBe("API-1 [Minor] Read legacy invoices");
        parts["deck.check-runs"].ShouldContain("linux-build: failure");
        parts["deck.check-runs"].ShouldContain("smoke: in_progress");
        parts["deck.tests"].ShouldContain("unit in-pr: Old_clients_can_read_invoices");
        parts["deck.tests"].ShouldContain("manual documented: Tested manually on staging.");
        if (section != "outline")
            parts["deck.story"].ShouldContain("Totals");
    }

    [Test]
    public void Decks_from_before_the_context_change_miss_even_a_replaced_prompt_cache()
    {
        foreach (var kind in ReviewDeckKinds.PerPr)
        {
            var layer = new Dictionary<string, string> { [$"prompts/pr-deck/slide-{kind.Id}.md"] = "Use the billing vocabulary." };
            foreach (var prompt in new[] { ReviewDeckPrompts.Resolve(kind.Id), ReviewDeckPrompts.Resolve(kind.Id, instanceFiles: layer) })
            {
                var oldInput = System.Text.Encoding.UTF8.GetBytes($"ranked-diff-v1:24000\n{prompt.Instructions}");
                var oldHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(oldInput))[..12];
                prompt.Version.ShouldNotEndWith(oldHash);
            }
        }
    }

    [Test]
    public void Large_inputs_share_the_slide_context_budget_without_losing_a_source()
    {
        var longText = new string('x', 15_000);
        // #318 summarises arguments as a count. Use a long test title to exercise the test-row budget too.
        var diff = Section("tests/InvoiceTests.cs", $"[Arguments({longText})]")
            + Section("tests/InvoiceTotals.test.ts", "test('case insensitive currency codes', () => {})")
            + Section("tests/Validation.test.ts", $"test('rejects long invoice number {longText}', () => {{}})");
        var inputs = Inputs(diff) with
        {
            Body = "Rollout " + longText,
            Selection = new SelectOutput("repo", [], [new("CHK", longText, "api", ReviewSeverity.Minor, 0.9, true, "")]),
            Signals = new([new("build", "completed", "success"), new(longText, "completed", "failure")], []),
        };
        var draft = ReviewDeckBuilder.Prepare(inputs, ReviewFileClassifier.Default);
        var story = Story(draft) with { Pr = ReviewDeckBuilder.PrBlock(inputs, null) with { Title = "Invoices " + longText } };
        var request = ReviewDeckBuilder.SlideRequest(draft, story, 0, "summary");
        var context = request.Inputs.Where(i => i.Name is "deck.story" or "deck.body" or "deck.checks" or "deck.tests" or "deck.check-runs")
            .ToDictionary(i => i.Name, i => i.Body);
        context.Count.ShouldBe(5);
        context.Values.Sum(v => v.Length).ShouldBeLessThanOrEqualTo(12_000);
        context["deck.story"].ShouldContain("Invoices");
        context["deck.body"].ShouldStartWith("Rollout");
        context["deck.checks"].ShouldStartWith("CHK");
        context["deck.check-runs"].ShouldContain("build: success");
        draft.Request.Inputs.Single(i => i.Name == "deck.tests").Body.Length.ShouldBeGreaterThan(12_000);
        context["deck.tests"].ShouldContain("unit in-pr: 1 new case");
        context["deck.tests"].ShouldContain("unit in-pr: case insensitive currency codes");
        context["deck.tests"].ShouldEndWith("[Truncated]");
    }

    [Test]
    public void Short_calls_distinguish_unavailable_inputs_from_missing_test_evidence()
    {
        var draft = ReviewDeckBuilder.Prepare(Inputs(null), ReviewFileClassifier.Default);
        foreach (var request in new[] { ReviewDeckBuilder.OutlineRequest(draft), ReviewDeckBuilder.SlideRequest(draft, Story(draft), 0, "summary") })
        {
            var parts = request.Inputs.ToDictionary(i => i.Name, i => i.Body);
            parts.Keys.ShouldContain("deck.body");
            parts["deck.body"].ShouldBe("[Unavailable]");
            parts["deck.checks"].ShouldBe("[Unavailable]");
            parts["deck.check-runs"].ShouldBe("[Unavailable]");
            parts["deck.tests"].ShouldContain("unit missing: No unit testing");
            parts["deck.diff"].ShouldBe("[Unavailable]");
        }
    }

    [Test]
    [Arguments("outline")]
    [Arguments("write")]
    [Arguments("regenerate")]
    [Arguments("reviewer")]
    [Arguments("release")]
    [Arguments("summary")]
    public void Every_call_leads_with_production_and_accounts_for_summaries_and_overflow(string call)
    {
        var diff = Section("A/InvoiceTests.cs", "testBody", 26_000) + Section("B.g.cs", "generatedBody")
            + Section("C.snap", "snapshotBody") + Section("docs/change.md", "docsBody")
            + Section("src/Invoice.cs", "computeTotal") + Section("src/Large.cs", "hugeBody", 30_000)
            + "@@ -19 +20 @@ SecondHunk\n-before\n+after\n";
        var kind = call is "release" or "summary" ? call : "reviewer";
        var draft = ReviewDeckBuilder.Prepare(Inputs(diff), ReviewFileClassifier.Default, kind);
        var request = call switch
        {
            "outline" => ReviewDeckBuilder.OutlineRequest(draft),
            "write" or "regenerate" => ReviewDeckBuilder.SlideRequest(draft, Story(draft), 0, "summary", first: call == "write"),
            _ => draft.Request,
        };

        var body = Diff(request);
        body.Contains("+computeTotal", StringComparison.Ordinal).ShouldBeTrue($"{call} lost the production change behind the leading test");
        body.IndexOf("+computeTotal", StringComparison.Ordinal).ShouldBeLessThan(body.IndexOf("+docsBody", StringComparison.Ordinal));
        body.ShouldContain("1 test file changed");
        body.ShouldContain("1 generated file changed");
        body.ShouldContain("1 snapshot/fixture file changed");
        body.ShouldContain("src/Large.cs: production file over the diff budget");
        body.ShouldContain("@@ -19 +20 @@ SecondHunk");
        foreach (var marker in new[] { "testBody", "snapshotBody", "generatedBody", "hugeBody", "+after" })
            body.ShouldNotContain(marker);
        body.ShouldContain("A/InvoiceTests.cs");
        body.ShouldContain("logo.png");
        draft.Hunks.Hunks.Single(h => h.Path == "src/Invoice.cs").Id.ShouldBe("h5", "links still address the original diff");
    }

    [Test]
    public async Task Header_like_hunk_lines_cannot_rekey_production_as_a_later_test()
    {
        const string production = "src/Counter.cs";
        const string test = "tests/CounterTests.cs";
        var diff = $"diff --git a/{production} b/{production}\n--- a/{production}\n+++ b/{production}\n"
            + "@@ -1 +1,2 @@\n--- count;\n+++ count;\n+Save(count);\n"
            + Section(test, "++ count;") + "@@ -0,0 +3 @@\n+" + new string('x', 25_000) + "\n";
        var inputs = Inputs(diff) with
        {
            Files = [new(production, CodeHostFileStatus.Modified, 2, 1), new(test, CodeHostFileStatus.Modified, 2, 0)],
        };
        var draft = ReviewDeckBuilder.Prepare(inputs, ReviewFileClassifier.Default);
        var body = Diff(draft.Request);
        body.ShouldContain("--- count;\n+++ count;\n+Save(count);");
        body.ShouldContain("1 test file changed, +2 -0 lines");
        draft.Hunks.Hunks.First().Lines.Select(l => l.Text).ShouldBe(["-- count;", "++ count;", "Save(count);"]);
        var deck = await ReviewDeckBuilder.AssembleAsync(draft, Answer, NoFile, default);
        Coverage(JsonSerializer.SerializeToElement(deck.Story, ReviewWalk.Json)).ShouldBe([(production, "full"), (test, "summarised")]);
    }

    [Test]
    public async Task Git_header_tabs_are_not_part_of_host_paths_or_rename_sources()
    {
        const string before = "src/Old name.cs";
        const string after = "src/New name.cs";
        var inputs = Inputs($"diff --git a/{before} b/{after}\n--- a/{before}\t\n+++ b/{after}\t\n@@ -1 +1 @@\n-old\n+new\n")
            with { Files = [new(after, CodeHostFileStatus.Renamed, 1, 1)] };
        var draft = ReviewDeckBuilder.Prepare(inputs, ReviewFileClassifier.Default);
        Diff(draft.Request).ShouldContain("@@ -1 +1 @@\n-old\n+new");
        Diff(draft.Request).ShouldNotContain("noText");
        var deck = await ReviewDeckBuilder.AssembleAsync(draft, Answer, NoFile, default);
        Coverage(JsonSerializer.SerializeToElement(deck.Story, ReviewWalk.Json)).ShouldBe([(after, "full")]);
        var file = deck.Hunks.Files.Single();
        (file.Path, file.OldPath, file.Status).ShouldBe((after, before, "renamed"));
    }

    [Test]
    public void Quoted_Git_paths_match_the_decoded_host_path()
    {
        const string path = "src/café.cs";
        const string diff = """
            diff --git "a/src/caf\303\251.cs" "b/src/caf\303\251.cs"
            --- "a/src/caf\303\251.cs"
            +++ "b/src/caf\303\251.cs"
            @@ -1 +1 @@
            -old
            +new
            """;
        var draft = ReviewDeckBuilder.Prepare(Inputs(diff) with { Files = [new(path, CodeHostFileStatus.Modified, 1, 1)] },
            ReviewFileClassifier.Default);
        Diff(draft.Request).ShouldContain("-old\n+new");
        draft.Diff.Coverage.ShouldBe([new DeckDiffFile(path, "full")]);
        draft.Hunks.Files.Single().OldPath.ShouldBeNull();
    }

    [Test]
    public async Task Repeated_path_keeps_both_sections_under_one_host_coverage_entry()
    {
        const string path = "src/Counter.cs";
        var inputs = Inputs(Section(path, "firstChange") + Section(path, "secondChange"))
            with { Files = [new(path, CodeHostFileStatus.Modified, 2, 0)] };
        var draft = ReviewDeckBuilder.Prepare(inputs, ReviewFileClassifier.Default);
        Diff(draft.Request).ShouldContain("+firstChange");
        Diff(draft.Request).ShouldContain("+secondChange");
        var deck = await ReviewDeckBuilder.AssembleAsync(draft, Answer, NoFile, default);
        Coverage(JsonSerializer.SerializeToElement(deck.Story, ReviewWalk.Json)).ShouldBe([(path, "full")]);
        deck.Hunks.Files.Single().Additions.ShouldBe(2);
        deck.Hunks.Hunks.Select(h => h.Lines.Single().Text).ShouldBe(["firstChange", "secondChange"]);
    }

    [Test]
    public async Task Incremental_model_context_omits_coverage_overrides_but_keeps_the_previous_slide()
    {
        var draft = ReviewDeckBuilder.Prepare(Inputs(Section("Invoice.cs", "newTotal")), ReviewFileClassifier.Default);
        var result = await ReviewDeckBuilder.AssembleAsync(draft, Answer, NoFile, default);
        var slides = result.Story.Slides.ToList();
        slides[0] = slides[0] with { DiffCoverage = [new("Invoice.cs", "headers")] };
        var story = result.Story with { Slides = slides };
        var previous = new ReviewDeckPrevious(new ReviewDeck { HeadSha = "old" }, story, result.Hunks, ReviewDeckIncremental.Keys(story));
        var delta = new ReviewDeckInterdiff("old", "head", "interdiff", null, draft.Inputs.Diff);
        var plan = ReviewDeckIncremental.Plan(draft, previous, delta, 100_000);
        var body = plan.Calls.Single().Request.Inputs.Single(i => i.Name == "deck.previous").Body;
        body.ShouldContain("Invoice totals");
        body.ShouldNotContain("diffCoverage");
    }

    [Test]
    public async Task Story_distinguishes_whole_outline_and_rewritten_slide_and_keeps_host_only_files()
    {
        var draft = ReviewDeckBuilder.Prepare(Inputs(Section("A.snap", "snapshot", 25_000) + Section("src/B.cs", "large", 9_000)
            + Section("src/C.cs", "small")), ReviewFileClassifier.Default);
        var whole = await ReviewDeckBuilder.AssembleAsync(draft, Answer, NoFile, CancellationToken.None);
        var outline = await ReviewDeckBuilder.AssembleOutlineAsync(draft, """{"headline":"Totals"}""", NoFile, CancellationToken.None);
        var (slide, _) = await ReviewDeckBuilder.AssembleSlideAsync(draft, Answer, "summary", 0, NoFile, CancellationToken.None);

        Coverage(JsonSerializer.SerializeToElement(whole.Story, ReviewWalk.Json)).ShouldBe(
            [("A.snap", "summarised"), ("src/B.cs", "full"), ("src/C.cs", "full"), ("logo.png", "noText")]);
        var shortCoverage = new[] { ("A.snap", "summarised"), ("src/B.cs", "headers"), ("src/C.cs", "full"), ("logo.png", "noText") };
        var json = JsonSerializer.SerializeToElement(outline.Story, ReviewWalk.Json);
        Coverage(json).ShouldBe(shortCoverage);
        Coverage(JsonSerializer.SerializeToElement(slide, ReviewWalk.Json)).ShouldBe(shortCoverage);
        ReviewDeckSchema.Validate(json).ShouldBeEmpty();
        JsonDocument.Parse(ReviewDeckSchema.Json).RootElement.GetProperty("properties").TryGetProperty("diffCoverage", out _).ShouldBeTrue();
    }

    [Test]
    public async Task Missing_diff_marks_every_known_file_as_unavailable()
    {
        var draft = ReviewDeckBuilder.Prepare(Inputs(null), ReviewFileClassifier.Default);
        Diff(draft.Request).ShouldBe("[Unavailable]");
        Diff(ReviewDeckBuilder.OutlineRequest(draft)).ShouldBe("[Unavailable]");
        var deck = await ReviewDeckBuilder.AssembleAsync(draft, Answer, NoFile, CancellationToken.None);
        Coverage(JsonSerializer.SerializeToElement(deck.Story, ReviewWalk.Json)).ShouldBe([("logo.png", "noText")]);
    }

    [Test]
    public async Task Layered_budget_drives_real_prompt_version_and_whole_and_short_inputs()
    {
        var resolved = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
        [
            new(ReviewPolicyLayering.TeamLayer, "billing", JsonNode.Parse("""{"deck":{"diffChars":6000,"generation":"lazy"}}""")!.AsObject()),
            new(ReviewPolicyLayering.RepoLayer, "file", JsonNode.Parse("""{"deck":{"diffChars":1500}}""")!.AsObject()),
        ]);
        resolved.Warnings.ShouldBeEmpty();
        resolved.Values.Single(v => v.Path == "deck.diffChars").Source.ShouldBe("repo");
        var run = new ReviewRun { Subject = new ReviewSubject { Repo = "acme/widgets" }, EffectivePolicy = ReviewPolicyLayering.StampOf(resolved) };
        using var services = new ServiceCollection().AddSingleton(Options.Create(new ReviewPolicySettings())).BuildServiceProvider();
        var walk = new ReviewWalk(services, null!, null!, run, new ReviewIteration(), ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        ReviewDeckSteps.DeckPolicy(walk)!.Generation.ShouldBe("lazy");
        var inputs = Inputs(Section("src/Invoice.cs", "mediumBody", 800) + Section("src/Tax.cs", "smallBody", 100)
            + Section("src/History.cs", "largeBody", 1_600));
        foreach (var kind in ReviewDeckKinds.PerPr)
        {
            var prompt = await ReviewDeckPrompts.ForWalkAsync(walk, kind.Id, CancellationToken.None);
            prompt.Version.ShouldNotBe(ReviewDeckKinds.PromptVersionOf(kind.Id), "a different diff budget must miss the default cache");
            prompt.Stamp.Version.ShouldBe(prompt.Version);
            var draft = ReviewDeckBuilder.Prepare(inputs, ReviewFileClassifier.Default, kind.Id, prompt);
            Diff(draft.Request).ShouldContain("+smallBody");
            Diff(draft.Request).ShouldNotContain("+largeBody");
            Diff(draft.Request).Contains("+mediumBody", StringComparison.Ordinal).ShouldBe(kind.Id != "summary");
            var shortDiff = Diff(ReviewDeckBuilder.OutlineRequest(draft));
            shortDiff.ShouldContain("+smallBody");
            shortDiff.ShouldNotContain("+mediumBody");
            shortDiff.ShouldContain("src/Invoice.cs: production file over the diff budget");
            Diff(ReviewDeckBuilder.SlideRequest(draft, Story(draft), 0, "summary")).ShouldBe(shortDiff);
        }
    }

    [Test]
    public void Invalid_instance_and_repo_budgets_name_the_key_and_the_minimum_is_accepted()
    {
        var invalid = JsonSerializer.Deserialize<ReviewPolicySettings>("""
            {"deck":{"diffChars":499},"repos":{"acme/widgets":{"deck":{"diffChars":0}}}}
            """, ReviewWalk.Json)!;
        var problems = ReviewPolicySettingsValidator.Problems(invalid);
        problems.ShouldContain(p => p.Contains("Policy:Deck:DiffChars 499", StringComparison.Ordinal));
        problems.ShouldContain(p => p.Contains("Repos:acme/widgets:Deck:DiffChars 0", StringComparison.Ordinal));
        ReviewPolicySettingsValidator.Problems(JsonSerializer.Deserialize<ReviewPolicySettings>("""{"deck":{"diffChars":500}}""", ReviewWalk.Json)!)
            .ShouldBeEmpty();
    }
}
