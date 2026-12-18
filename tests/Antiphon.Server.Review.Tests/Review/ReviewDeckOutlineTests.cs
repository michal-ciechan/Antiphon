using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #314: a layer's <c>deck.outlines</c> sets a per-PR deck's slides and their order from the slides the engine makes: a story
/// slide (the summary and the first flow together, before and after) can open the deck, Read first and the Test plan can be left
/// out, and a word limit is told to the model and kept by code. Without an outline the built-in slides are unchanged.
/// </summary>
[Category("Unit")]
public sealed class ReviewDeckOutlineTests
{
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private const string Diff = """
        diff --git a/src/Retry.cs b/src/Retry.cs
        --- a/src/Retry.cs
        +++ b/src/Retry.cs
        @@ -10,4 +10,5 @@ public sealed class RetryController
             public IActionResult Retry(string id)
             {
        -        return _retries.Run(id);
        +        var limit = overrides?.MaxAttempts ?? 3;
        +        return _retries.Run(id, limit);
             }
        diff --git a/tests/RetryTests.cs b/tests/RetryTests.cs
        new file mode 100644
        --- /dev/null
        +++ b/tests/RetryTests.cs
        @@ -0,0 +1,3 @@
        +public class RetryTests
        +{
        +}
        """;

    private static readonly IReadOnlyList<CodeHostChangedFile> Files =
    [
        new("src/Retry.cs", CodeHostFileStatus.Modified, 2, 1),
        new("tests/RetryTests.cs", CodeHostFileStatus.Added, 3, 0),
    ];

    [Test]
    public async Task C314_an_approver_outline_sets_the_slides_and_their_order_and_a_story_slide_opens_the_deck()
    {
        var prompt = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, deck: Policy("""
            {"reviewer":[{"slide":"story","words":24},{"slide":"rollout"}]}
            """));
        prompt.Changed.ShouldBeTrue();
        prompt.Version.ShouldNotBe(ReviewDeckBuilder.PromptVersion, "the outline is part of the cache key");
        prompt.Instructions.ShouldContain("This deck's slides are set by its layer (deck.outlines), in this order:\n1. Before and after:", Case.Sensitive);
        prompt.Instructions.ShouldContain("At most 24 words.", Case.Sensitive);
        prompt.Instructions.ShouldContain("Write exactly one flow, for the Before and after slide.", Case.Sensitive);
        prompt.Instructions.ShouldContain("There is no Questions slide: answer asks and questions as [].", Case.Sensitive);

        var draft = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default, prompt: prompt);
        draft.Request.Instructions.ShouldBe(prompt.Instructions);
        var result = await ReviewDeckBuilder.AssembleAsync(draft, Answer(), Read, CancellationToken.None);

        result.Story.Slides.Select(s => s.Kicker).ShouldBe([ReviewDeckOutline.StoryKicker, "Rollout"],
            "no Read first, Questions or Test plan: the outline leaves them out");
        var story = result.Story.Slides[0];
        story.Layout.ShouldBe("two");
        var summary = story.Columns[0].ShouldHaveSingleItem().ShouldBeOfType<DeckSummaryBlock>();
        story.Columns[1].ShouldHaveSingleItem().ShouldBeOfType<DeckFlowBlock>().Title.ShouldBe("Retry request");
        summary.Points.ShouldBeEmpty("the summary point is left out to keep the slide within 24 words");
        story.Columns.Sum(c => c.Sum(ReviewDeckOutline.Words)).ShouldBeLessThanOrEqualTo(24);
        result.Problems.ShouldContain(p => p.StartsWith("Before and after: 1 item(s) left out to keep the slide within 24 words", StringComparison.Ordinal)
            && !p.Contains("still over", StringComparison.Ordinal));
        ReviewDeckBuilder.SectionOf(story).ShouldBe("story");
        ReviewDeckIncremental.Keys(result.Story).ShouldBe(["story", "rollout"]);

        // No outline: the built-in slides, as before.
        var plain = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default, prompt: ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer));
        (await ReviewDeckBuilder.AssembleAsync(plain, Answer(), Read, CancellationToken.None)).Story.Slides.Select(s => s.Kicker)
            .ShouldBe(["The change", "Call path", "Read first", "Questions", "Rollout", "Test plan"]);
    }

    [Test]
    public async Task C314_an_outline_first_deck_writes_the_story_slide_with_its_summary_and_flow_and_the_next_flow_keeps_its_id()
    {
        var prompt = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, deck: Policy("""
            {"reviewer":[{"slide":"story","words":120},{"slide":"flows"},{"slide":"change","files":false},{"slide":"tests"}]}
            """));
        var draft = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default, prompt: prompt);
        ReviewDeckBuilder.OutlineRequest(draft).Instructions.ShouldContain("1. Before and after:", Case.Sensitive);

        const string outline = "{\"headline\":\"Retry overrides\",\"flows\":[{\"title\":\"Request path\"},{\"title\":\"Worker path\"}],\"questions\":false}";
        var story = (await ReviewDeckBuilder.AssembleOutlineAsync(draft, outline, Read, CancellationToken.None)).Story;
        story.Slides.Select(s => s.Kicker).ShouldBe([ReviewDeckOutline.StoryKicker, "Call path", "The change", "Test plan"]);
        story.Slides[2].Layout.ShouldBe("single", "files: false leaves the file list out");
        story.Pending.ShouldBe([0, 1, 2]);

        var write = ReviewDeckBuilder.SlideRequest(draft, story, 0, "story", first: true);
        write.Inputs[0].Body.ShouldContain("write: summary, and flows with exactly one flow", Case.Sensitive);
        write.Instructions.ShouldContain("This slide holds at most 120 words of prose", Case.Sensitive);
        ReviewDeckBuilder.RejectSlideAnswer("story")("""{"summary":{"headline":"x","why":"y","risk":{"level":"low"}}}""").ShouldNotBeNull();

        var (written, _) = await ReviewDeckBuilder.AssembleSlideAsync(draft, Answer(), "story", ReviewDeckBuilder.FlowIndex(story, 0), Read, CancellationToken.None);
        written.ShouldNotBeNull().Kicker.ShouldBe(ReviewDeckOutline.StoryKicker);
        written.Columns[0].ShouldHaveSingleItem().ShouldBeOfType<DeckSummaryBlock>().Headline.Text.ShouldBe("Retry takes optional overrides");
        written.Columns[1].ShouldHaveSingleItem().ShouldBeOfType<DeckFlowBlock>().Id.ShouldBe("flow1");

        ReviewDeckBuilder.FlowIndex(story, 1).ShouldBe(1, "the story slide holds the first flow");
        var (flow, _) = await ReviewDeckBuilder.AssembleSlideAsync(draft, Answer(), "flows", ReviewDeckBuilder.FlowIndex(story, 1), Read, CancellationToken.None);
        flow.ShouldNotBeNull().Kicker.ShouldBe("Call path");
        flow.Columns.ShouldHaveSingleItem().ShouldHaveSingleItem().ShouldBeOfType<DeckFlowBlock>().Id.ShouldBe("flow2");
    }

    [Test]
    public void C314_the_validator_names_a_kind_without_outlines_an_unknown_or_repeated_slide_a_word_limit_and_files_off_the_change_slide()
    {
        var invalid = JsonSerializer.Deserialize<ReviewPolicySettings>("""
            {"deck":{"outlines":{"summary":[{"slide":"change"}],
              "reviewer":[{"slide":"story"},{"slide":"story"},{"slide":"config"},{"slide":"rollout","words":5,"files":false}]}},
             "repos":{"acme/widgets":{"deck":{"outlines":{"release":[{"slide":"flows"}]}}}}}
            """, ReviewWalk.Json)!;
        var problems = ReviewPolicySettingsValidator.Problems(invalid);
        problems.ShouldContain(p => p.Contains("Policy:Deck:Outlines:summary: only the reviewer and release decks take an outline.", StringComparison.Ordinal));
        problems.ShouldContain(p => p.Contains("Deck:Outlines:reviewer:1:Slide 'story' is listed twice.", StringComparison.Ordinal));
        problems.ShouldContain(p => p.Contains("Deck:Outlines:reviewer:2:Slide 'config' is not a reviewer deck slide", StringComparison.Ordinal));
        problems.ShouldContain(p => p.Contains("Deck:Outlines:reviewer:3:Words 5 is not between 20 and 1000.", StringComparison.Ordinal));
        problems.ShouldContain(p => p.Contains("Deck:Outlines:reviewer:3:Files applies only to the change slide.", StringComparison.Ordinal));
        problems.ShouldContain(p => p.Contains("Repos:acme/widgets:Deck:Outlines:release:0:Slide 'flows' is not a release deck slide", StringComparison.Ordinal));

        var valid = JsonSerializer.Deserialize<ReviewPolicySettings>("""
            {"deck":{"outlines":{"reviewer":[{"slide":"story","words":120},{"slide":"change","files":false}],"release":[{"slide":"rollout"}]}}}
            """, ReviewWalk.Json)!;
        ReviewPolicySettingsValidator.Problems(valid).ShouldNotContain(p => p.Contains("Outlines", StringComparison.Ordinal));
    }

    private static ReviewDeckDraft Outlined(ReviewDeckInputs inputs, string slides)
    {
        var evidence = new ReviewDeckEvidence(null, inputs.Findings, inputs.Categorisation, inputs.Selection);
        var prompt = ReviewDeckPrompts.Resolve("reviewer", deck: Policy("{\"reviewer\":" + slides + "}"));
        return ReviewDeckBuilder.Prepare(inputs with { FindingEvidence = evidence.Key }, ReviewFileClassifier.Default, prompt: prompt);
    }

    private static int CountWords(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static int SummaryWords(DeckSummaryBlock s) =>
        CountWords(s.Headline.Text) + CountWords(s.Why.Text) + s.Points.Sum(p => CountWords(p.Text)) + CountWords(s.Risk.Reason.Text);

    private static DeckFlowBlock Flow(DeckSlide slide) => slide.Columns.SelectMany(c => c).OfType<DeckFlowBlock>().ShouldHaveSingleItem();

    private const string Rule = """
        {"title":"Rule","nodes":[{"id":"old","label":"Unbounded","state":"removed"},
            {"id":"rule","label":"Limit","state":"changed","hunks":["h1"],"path":"src/Retry.cs","line":12},
            {"id":"new","label":"Bounded","state":"added"}],
         "edges":[{"from":"old","to":"rule","state":"removed"},{"from":"rule","to":"new","state":"added"}]}
        """;

    private const string Worker = """{"title":"Worker","nodes":[{"id":"worker","label":"Run","state":"same"}]}""";

    private static string DeckAnswer(string flows, string step = "Ship") => $$$"""
        {"summary":{"headline":"Retry limits","why":"Bound retries","points":[{"text":"Configurable"}],"risk":{"level":"low"}},
         "flows":[{{{flows}}}],"questions":[],"rollout":[{"text":"{{{step}}}","label":"documented"}],"contracts":[]}
        """;

    [Test]
    public async Task C2566_ApproverDeckCapsLastStep()
    {
        var draft = Outlined(Inputs() with { Body = "![Before](docs/old.png)\n![After](docs/new.png)" }, """
            [{"slide":"story","words":120},{"slide":"images"},{"slide":"read-first","words":120},{"slide":"flows"},{"slide":"rollout","words":120}]
            """);
        var exact = string.Join(" ", Enumerable.Repeat("go", 119)) + " ship";
        var result = await ReviewDeckBuilder.AssembleAsync(draft, DeckAnswer(Rule + "," + Worker, exact + " now"), Read, CancellationToken.None);
        var slides = result.Story.Slides;
        var step = slides[^1].Columns.Single().Single().ShouldBeOfType<DeckPlanBlock>().Steps.Single();
        CountWords(step.Text).ShouldBe(120);
        step.ShouldBe(new DeckText(exact + "…", "documented"));
        result.Problems.ShouldContain(p => p.StartsWith("Rollout:", StringComparison.Ordinal) && p.Contains("121 -> 120", StringComparison.Ordinal));
        result.Problems.ShouldNotContain(p => p.Contains("still over", StringComparison.Ordinal));
        draft.Inputs.Findings.ShouldHaveSingleItem();
        draft.Seeds.ShouldBeEmpty();
        ReviewDeckSchema.Validate(JsonSerializer.SerializeToElement(result.Story, ReviewWalk.Json)).ShouldBeEmpty();
        slides.Select(s => s.Kicker).ShouldBe(["Before and after", "Screenshots", "Read first", "Call path", "Rollout"]);
        slides[0].Layout.ShouldBe("two");
        slides[0].Columns.Count.ShouldBe(2);
        SummaryWords(slides[0].Columns[0].Single().ShouldBeOfType<DeckSummaryBlock>()).ShouldBeLessThanOrEqualTo(120);
        var path = slides[0].Columns[1].Single().ShouldBeOfType<DeckFlowBlock>();
        (path.Id, path.Title).ShouldBe(("flow1", "Rule"));
        path.Nodes.Select(n => (n.Label, n.State)).ShouldBe([("Unbounded", "removed"), ("Limit", "changed"), ("Bounded", "added")]);
        path.Edges.ShouldBe([new DeckFlowEdge("old", "rule", "removed"), new DeckFlowEdge("rule", "new", "added")]);
        slides[1].Layout.ShouldBe("two-even");
        slides[1].Columns.Select(c => c.Single().ShouldBeOfType<DeckImageBlock>().Src).ShouldBe(["docs/old.png", "docs/new.png"]);
        var focus = slides[2].Columns.Single();
        focus.OfType<DeckHunkBlock>().Single().Hunk.ShouldBe("h1");
        var card = focus.OfType<DeckCardBlock>().Single();
        (CountWords(card.Title) + CountWords(card.Body.Text)).ShouldBeLessThanOrEqualTo(120);
        (Flow(slides[3]).Title, Flow(slides[3]).Id).ShouldBe(("Worker", "flow2"));

        var shorter = await ReviewDeckBuilder.AssembleAsync(draft, DeckAnswer(Rule, exact), Read, CancellationToken.None);
        shorter.Story.Slides.Select(s => s.Kicker).ShouldBe(["Before and after", "Screenshots", "Read first", "Rollout"]);
        shorter.Story.Slides[^1].Columns.Single().Single().ShouldBeOfType<DeckPlanBlock>().Steps.Single().ShouldBe(new DeckText(exact, "documented"));
        shorter.Problems.ShouldNotContain(p => p.StartsWith("Rollout:", StringComparison.Ordinal));
    }

    [Test]
    public async Task C2566_StoryWritesAndRefreshFit()
    {
        const string outline = """[{"slide":"story","words":20},{"slide":"questions","words":20}]""";
        var inputs = Inputs();
        var draft = Outlined(inputs with { Findings = [] }, outline);
        var pending = (await ReviewDeckBuilder.AssembleOutlineAsync(draft,
            """{"headline":"Why we limit retries","flows":[{"title":"Rule"}],"questions":true}""", Read, CancellationToken.None)).Story;
        pending.Pending.ShouldBe([0, 1]);

        static DeckSummaryBlock Summary(DeckSlide slide) => slide.Columns[0].Single().ShouldBeOfType<DeckSummaryBlock>();
        static DeckStory Context(ReviewDeckDraft draft, DeckStory story, bool first)
        {
            var request = ReviewDeckBuilder.SlideRequest(draft, story, 0, "story", first);
            request.Instructions.ShouldContain("at most 20 words");
            return DeckStory.Read(request.Inputs.Single(i => i.Name == "deck.story").Body).ShouldNotBeNull();
        }

        var headline = string.Join(" ", Enumerable.Range(1, 21).Select(i => $"word{i}"));
        var firstAnswer = $$$"""
            {"summary":{"headline":"{{{headline}}}","why":"Bound retries","whyLabel":"documented","points":[{"text":"Optional"}],
                "risk":{"level":"low"}},"flows":[{{{Rule}}}]}
            """;
        var first = Context(draft, pending, first: true);
        var (written, problems) = await ReviewDeckBuilder.AssembleSlideAsync(draft, firstAnswer, "story",
            ReviewDeckBuilder.FlowIndex(first, 0), Read, CancellationToken.None);
        var summary = Summary(written.ShouldNotBeNull());
        var count = SummaryWords(summary);
        count.ShouldBeLessThanOrEqualTo(20);
        SummaryWords(Summary(pending.Slides[0])).ShouldBeLessThanOrEqualTo(20);
        summary.Points.ShouldBeEmpty();
        summary.Headline.Text.ShouldEndWith("…");
        headline.ShouldStartWith(summary.Headline.Text.TrimEnd('…') + " ");
        written.Title.ShouldBe(summary.Headline.Text);
        summary.Why.Text.ShouldNotBeNullOrWhiteSpace();
        (summary.Headline.Label, summary.Why.Label).ShouldBe(("inferred", "documented"));
        const string reason = "Categorise's highest blast-radius score is 3 of 5.";
        summary.Risk.ShouldBe(new DeckRisk("medium", new(reason, "verified")));
        summary.Totals.ShouldBe(new DeckTotals(2, 2, 1, 3, 0));
        var node = Flow(written).Nodes.Single(n => n.Id == "rule");
        node.Hunks.ShouldBe(["h1"]);
        node.Ref.ShouldBe(new DeckRef("src/Retry.cs", 12, true));
        problems.ShouldContain(p => p.StartsWith("Before and after: 1 item", StringComparison.Ordinal) && p.Contains($"32 -> {count}", StringComparison.Ordinal));

        var story = pending with { Slides = [written, pending.Slides[1]], Pending = [1] };
        var next = Context(draft, story, first: false);
        next.Slides[0].Title.ShouldBe(written.Title);
        const string title = "Retry limits are configurable";
        const string why = "Each caller can choose a smaller retry limit";
        var (regenerated, notes) = await ReviewDeckBuilder.AssembleSlideAsync(draft, $$$"""
            {"summary":{"headline":"{{{title}}}","why":"{{{why}}}","risk":{"level":"low"}},"flows":[{{{Rule}}}]}
            """, "story", ReviewDeckBuilder.FlowIndex(next, 0), Read, CancellationToken.None);
        var exact = Summary(regenerated.ShouldNotBeNull());
        SummaryWords(exact).ShouldBe(20);
        (exact.Headline.Text, exact.Why.Text).ShouldBe((title, why));
        notes.ShouldNotContain(p => p.StartsWith("Before and after:", StringComparison.Ordinal));

        story = story with { Slides = [regenerated, story.Slides[1]] };
        var finding = inputs.Findings.Single() with { Title = string.Join(" ", Enumerable.Repeat("risk", 18)) };
        var changed = Outlined(inputs with { Findings = [finding] }, outline);
        var refreshNotes = new List<string>();
        var refreshed = ReviewDeckBuilder.RefreshEvidence(story, changed, problems: refreshNotes);
        var updated = Summary(refreshed.Slides[0]);
        SummaryWords(updated).ShouldBeLessThanOrEqualTo(20);
        refreshNotes.ShouldContain(p => p.StartsWith("Before and after:", StringComparison.Ordinal)
            && p.Contains($"26 -> {SummaryWords(updated)}", StringComparison.Ordinal));
        updated.Risk.ShouldBe(new DeckRisk("medium", new(reason + " The worst verified finding is major.", "verified")));
        updated.Totals.ShouldBe(summary.Totals);
        ReviewWalk.ToJson(Flow(refreshed.Slides[0])).ShouldBe(ReviewWalk.ToJson(Flow(regenerated)));
        ReviewWalk.ToJson(refreshed.Slides[1]).ShouldBe(ReviewWalk.ToJson(story.Slides[1]));
        var question = Context(changed, story, first: false).Slides[1].Columns.Single().Single().ShouldBeOfType<DeckQuestionBlock>();
        (CountWords(question.Body.Text) + CountWords(question.Ask)).ShouldBeLessThanOrEqualTo(20);
        question.Body.ShouldBe(new DeckText(finding.Title, "verified"));
        question.Ask.ShouldStartWith("risk");
        question.Ask.ShouldEndWith("…");
        (question.Level, question.Source, question.CheckId).ShouldBe(("major", "finding", "SEED-0001"));
        question.Refs.ShouldBe([new DeckRef("src/Retry.cs", 12, true)]);
    }

    [Test]
    public async Task C2566_ReversedFlowsKeepIdentity()
    {
        var draft = Outlined(Inputs(), """[{"slide":"flows"},{"slide":"story"}]""");
        var whole = await ReviewDeckBuilder.AssembleAsync(draft, DeckAnswer(Rule + "," + Worker), Read, CancellationToken.None);
        var pending = await ReviewDeckBuilder.AssembleOutlineAsync(draft,
            """{"headline":"Retry limits","flows":[{"title":"Rule"},{"title":"Worker"}]}""", Read, CancellationToken.None);
        static void CheckOrder(DeckStory story)
        {
            story.Slides.Select(s => (s.Kicker, Flow(s).Id, Flow(s).Title))
                .ShouldBe([("Call path", "flow2", "Worker"), ("Before and after", "flow1", "Rule")]);
        }
        CheckOrder(whole.Story);
        CheckOrder(pending.Story);
        var saved = pending.Story;
        foreach (var suffix in new[] { "-written", "-regenerated" })
        {
            for (var index = 0; index < 2; index++)
            {
                var section = ReviewDeckBuilder.SectionOf(saved.Slides[index])!;
                var id = index == 0 ? "worker" : "rule";
                var answer = DeckAnswer(index == 0 ? Worker : Rule).Replace($"\"{id}\"", $"\"{id}{suffix}\"", StringComparison.Ordinal);
                var (slide, _) = await ReviewDeckBuilder.AssembleSlideAsync(draft, answer, section,
                    ReviewDeckBuilder.FlowIndex(saved, index), Read, CancellationToken.None);
                var flow = Flow(slide.ShouldNotBeNull());
                flow.Id.ShouldBe(index == 0 ? "flow2" : "flow1");
                flow.Nodes.ShouldContain(n => n.Id == id + suffix);
                var slides = saved.Slides.ToArray();
                slides[index] = slide;
                saved = DeckStory.Read(ReviewWalk.ToJson(saved with { Slides = slides, Pending = saved.Pending?.Where(i => i != index).ToList() }))!;
                CheckOrder(saved);
            }
        }
        var noBlock = saved.Slides[1] with { Columns = [saved.Slides[1].Columns[0]] };
        ReviewDeckBuilder.FlowIndex(saved with { Slides = [saved.Slides[0], noBlock] }, 1).ShouldBe(1);

        var keys = ReviewDeckIncremental.Keys(whole.Story);
        keys.ShouldBe(["flow1", "story"]);
        var previous = new ReviewDeckPrevious(new ReviewDeck { HeadSha = Head }, whole.Story, whole.Hunks, keys);
        var state = ReviewDeckIncremental.Start(previous, draft);
        var rebuilt = state.Answer();
        rebuilt.Flows!.Select(f => f.Title).ShouldBe(["Rule", "Worker"]);
        var current = await ReviewDeckBuilder.AssembleAsync(draft, rebuilt, Read, CancellationToken.None);
        var same = ReviewDeckIncremental.Compare(previous, current.Story, state);
        same.Carried.OrderBy(k => k.Key).Select(p => (p.Key, p.Value)).ShouldBe([(0, 0), (1, 1)]);
        same.Changes.Select(c => (c.Id, c.Status, c.CarriedFrom)).ShouldBe([("flow1", "unchanged", Head), ("story", "unchanged", Head)]);
        CheckOrder(same.Story);
        same.Story.Slides.SelectMany(s => Flow(s).Nodes).Select(n => n.Id).ShouldBe(["worker", "old", "rule", "new"]);

        state.Apply("""
            {"changes":[{"id":"flow1","change":"updated: worker changed"}],
             "flows":[{"id":"flow1","title":"Worker","nodes":[{"id":"queued","label":"Queue"}]}]}
            """, new HashSet<string> { "flow1" }, mayAdd: false);
        var patched = await ReviewDeckBuilder.AssembleAsync(draft, state.Answer(), Read, CancellationToken.None);
        var changed = ReviewDeckIncremental.Compare(previous, patched.Story, state);
        changed.Carried.Select(p => (p.Key, p.Value)).ShouldBe([(1, 1)]);
        changed.Changes.Select(c => (c.Id, c.Status)).ShouldBe([("flow1", "updated"), ("story", "unchanged")]);
        changed.Changes[0].Note.ShouldBe("worker changed");
        CheckOrder(changed.Story);
        Flow(changed.Story.Slides[0]).Nodes.Single().Id.ShouldBe("queued");
    }

    private static ReviewDeckPrevious Previous(ReviewDeckResult result) => ReviewDeckPrevious.Parse(new ReviewDeck
    {
        HeadSha = Head,
        StoryJson = ReviewWalk.ToJson(result.Story),
        HunksJson = ReviewWalk.ToJson(result.Hunks),
    }).ShouldNotBeNull();

    [Test]
    public async Task C2566_IncrementalKeepsEachFittedSummary()
    {
        const string outline = """[{"slide":"story","words":120},{"slide":"change","words":20}]""";
        var inputs = Inputs();
        var draft = Outlined(inputs, outline);
        var previous = Previous(await ReviewDeckBuilder.AssembleAsync(draft, Answer(), Read, CancellationToken.None));
        static DeckSummaryBlock Summary(DeckSlide slide) => slide.Columns[0].Single().ShouldBeOfType<DeckSummaryBlock>();
        previous.Keys.ShouldBe(["story", "change"]);
        previous.Story.Slides.Select(s => SummaryWords(Summary(s))).ShouldBe([27, 20]);

        var state = ReviewDeckIncremental.Start(previous, draft);
        var rebuilt = await ReviewDeckBuilder.AssembleAsync(draft, state.Answer(), Read, CancellationToken.None);
        rebuilt.Story.Slides.Select(s => Summary(s).Why.Text).ShouldBe(["Callers need a per-request limit", "Callers need…"]);
        Summary(rebuilt.Story.Slides[0]).Points.Single().Text.ShouldBe("Defaults stay at three");
        Summary(rebuilt.Story.Slides[1]).Points.ShouldBeEmpty();
        var same = ReviewDeckIncremental.Compare(previous, rebuilt.Story, state);
        same.Carried.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)).ShouldBe([(0, 0), (1, 1)]);
        same.Changes.Select(c => (c.Id, c.Status, c.CarriedFrom)).ShouldBe([("story", "unchanged", Head), ("change", "unchanged", Head)]);

        var changed = Outlined(inputs with { Categorisation = inputs.Categorisation! with { Reach = 4 } }, outline);
        var update = ReviewDeckIncremental.Start(previous, changed);
        var current = await ReviewDeckBuilder.AssembleAsync(changed, update.Answer(), Read, CancellationToken.None);
        foreach (var slide in current.Story.Slides)
        {
            var risk = Summary(slide).Risk;
            (risk.Level, risk.Reason.Label).ShouldBe(("high", "verified"));
            risk.Reason.Text.ShouldContain("score is 4 of 5");
        }
        ReviewDeckIncremental.Compare(previous, current.Story, update).Carried.ShouldBeEmpty();
    }

    private static DeckQuestionBlock Question(DeckStory story) =>
        story.Slides.Single().Columns.Single().Single().ShouldBeOfType<DeckQuestionBlock>();

    private static async Task<(ReviewDeckDraft Draft, ReviewDeckPrevious Previous)> ShortenedQuestionAsync()
    {
        var inputs = Inputs();
        var prefix = string.Join(" ", Enumerable.Range(1, 19).Select(i => $"word{i}"));
        var finding = inputs.Findings.Single() with { Title = prefix + " retries" };
        var draft = Outlined(inputs with { Findings = [finding] }, """[{"slide":"questions","words":20}]""");
        var previous = Previous(await ReviewDeckBuilder.AssembleAsync(draft, """
            {"summary":{"headline":"Retries","why":"Bound retries","risk":{"level":"low"}},"flows":[],
             "asks":[{"id":"q1","ask":"Intentional?"}],"questions":[],"rollout":[]}
            """, Read, CancellationToken.None));
        var question = Question(previous.Story);
        question.Body.ShouldBe(new DeckText(prefix + "…", "verified"));
        question.Ask.ShouldBe("Intentional?");
        return (draft, previous);
    }

    [Test]
    public async Task C2566_SlideContextKeepsAskForShortenedSeed()
    {
        var (draft, previous) = await ShortenedQuestionAsync();
        DeckQuestionBlock Context(ReviewDeckDraft current)
        {
            var request = ReviewDeckBuilder.SlideRequest(current, previous.Story, 0, "questions");
            return Question(DeckStory.Read(request.Inputs.Single(i => i.Name == "deck.story").Body).ShouldNotBeNull());
        }

        var question = Context(draft);
        question.Ask.ShouldBe("Intentional?");
        question.Body.ShouldBe(Question(previous.Story).Body);
        question.Refs.ShouldBe([new DeckRef("src/Retry.cs", 12, true)]);

        // A different finding can have the same check, location and visible prefix.
        var finding = draft.Inputs.Findings.Single();
        var replacement = finding with { Title = finding.Title.Replace("retries", "timeouts") };
        var changed = Outlined(draft.Inputs with { Findings = [replacement] }, """[{"slide":"questions","words":20}]""");
        Context(changed).Ask.ShouldBe("word1…");
    }

    [Test]
    public async Task C2566_IncrementalCarriesAskForShortenedSeed()
    {
        var (draft, previous) = await ShortenedQuestionAsync();
        var state = ReviewDeckIncremental.Start(previous, draft);
        var rebuilt = await ReviewDeckBuilder.AssembleAsync(draft, state.Answer(), Read, CancellationToken.None);
        Question(rebuilt.Story).Ask.ShouldBe("Intentional?");
        var same = ReviewDeckIncremental.Compare(previous, rebuilt.Story, state);
        same.Carried.Select(p => (p.Key, p.Value)).ShouldBe([(0, 0)]);
        same.Changes.Select(c => (c.Id, c.Status, c.CarriedFrom)).ShouldBe([("questions", "unchanged", Head)]);
    }

    [Test]
    public async Task C2566_EmptySelectionRemainsNavigable()
    {
        var images = Outlined(Inputs(), """[{"slide":"images"}]""");
        var result = await ReviewDeckBuilder.AssembleAsync(images, Answer(), Read, CancellationToken.None);
        ReviewDeckSchema.Validate(JsonSerializer.SerializeToElement(result.Story, ReviewWalk.Json)).ShouldBeEmpty();
        var slide = result.Story.Slides.ShouldHaveSingleItem();
        (slide.Kicker, slide.Layout).ShouldBe(("No content", "single"));
        var card = slide.Columns.Single().Single().ShouldBeOfType<DeckCardBlock>();
        card.Body.Label.ShouldBe("missing");
        card.Body.Text.ShouldNotBeNullOrWhiteSpace();
        (CountWords(card.Title) + CountWords(card.Body.Text)).ShouldBeLessThanOrEqualTo(20);
        result.Problems.ShouldContain(p => p.Contains("no content", StringComparison.OrdinalIgnoreCase));
        ReviewDeckBuilder.SectionOf(slide).ShouldBeNull();
        var pending = await ReviewDeckBuilder.AssembleOutlineAsync(images, """{"headline":"Retry limits"}""", Read, CancellationToken.None);
        pending.Story.Slides.Single().Kicker.ShouldBe("No content");
        pending.Story.Pending.ShouldBeEmpty();

        var plain = await ReviewDeckBuilder.AssembleAsync(Outlined(Inputs(), "[]"), Answer(), Read, CancellationToken.None);
        plain.Story.Slides.Select(s => s.Kicker).ShouldBe(["The change", "Call path", "Read first", "Questions", "Rollout", "Test plan"]);
        var summary = await ReviewDeckBuilder.AssembleAsync(Outlined(Inputs(), """[{"slide":"story"}]"""), DeckAnswer(""), Read, CancellationToken.None);
        summary.Story.Slides.Single().Columns.Single().Single().ShouldBeOfType<DeckSummaryBlock>();
        summary.Problems.ShouldContain(p => p.Contains("no flow", StringComparison.Ordinal));
    }

    private static ReviewDeckPolicySettings Policy(string outlines) =>
        new() { Outlines = JsonSerializer.Deserialize<Dictionary<string, List<ReviewDeckOutlineSlideSettings>>>(outlines, ReviewWalk.Json) };

    private static Task<string?> Read(string path, CancellationToken ct) =>
        Task.FromResult<string?>(string.Join("\n", Enumerable.Range(1, 60).Select(i => $"line {i}")));

    private static ReviewDeckInputs Inputs() => new("GitHub", "acme/widgets", 7, "Retry overrides", new string('a', 40), Head, "dana",
        "https://github.example/acme/widgets/pull/7", "Adds optional overrides.", Diff, Files,
        new CategorisationOutcome("feature", 3, 2, 1, 2, 1, 2, ["api"]), null,
        [new FindingCandidate("c1", "g", "SEED-0001", ReviewSeverity.Major, 0.9, "src/Retry.cs", 12, null, true, "var limit", "Unbounded default",
            "body", null, [], null)],
        "S", null, null);

    private static string Answer() => """
        {"summary":{"headline":"Retry takes optional overrides","why":"Callers need a per-request limit","whyLabel":"documented",
          "points":[{"text":"Defaults stay at three","label":"verified"}],"risk":{"level":"low","reason":"small"}},
         "flows":[{"title":"Retry request","nodes":[
            {"id":"api","label":"POST /retry","state":"same"},
            {"id":"run","label":"RetryService.Run","state":"changed","symbol":"_retries.Run","hunks":["h1"],"path":"src/Retry.cs","line":13}],
           "edges":[{"from":"api","to":"run","state":"same"}]}],
         "asks":[{"id":"q1","ask":"Why three attempts by default?"}],
         "questions":[],
         "rollout":[{"text":"Ship behind no flag; defaults unchanged","label":"inferred"}],
         "contracts":[]}
        """;
}
