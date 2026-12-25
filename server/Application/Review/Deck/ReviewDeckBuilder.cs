using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>What a deck is built from: the intake snapshot, the diff at the pinned SHAs, categorise, select and the verified findings.</summary>
public sealed record ReviewDeckInputs(
    string Host,
    string Repo,
    int? Number,
    string Title,
    string BaseSha,
    string HeadSha,
    string? Author,
    string? Url,
    string? Body,
    string? Diff,
    IReadOnlyList<CodeHostChangedFile> Files,
    CategorisationOutcome? Categorisation,
    SelectOutput? Selection,
    IReadOnlyList<FindingCandidate> Findings,
    string? SizeBucket,
    CodeHostPullRequestSignals? Signals,
    string? Focus)
{
    internal string? FindingEvidence { get; init; }
}

/// <summary>A question seeded by code: a verified finding (with its file:line) or a high-risk selected check no finding answers.</summary>
public sealed record ReviewDeckSeed(string Id, string Level, string Body, string DefaultAsk, IReadOnlyList<DeckRef> Refs, string Source, string? CheckId)
{
    internal bool Matches(DeckQuestionBlock question, DeckEvidenceCompatibility evidence)
    {
        if (Source != question.Source || CheckId != question.CheckId || Level != question.Level || !Refs.SequenceEqual(question.Refs))
            return false;
        // Fitting can hide the end of a title. Only the matching evidence stamp can vouch for the missing words.
        var unchanged = evidence == DeckEvidenceCompatibility.Compatible ||
            (Source == "finding" && evidence == DeckEvidenceCompatibility.DecisionsChanged);
        return Body == question.Body.Text || (unchanged && ReviewDeckOutline.IsShortened(Body, question.Body.Text));
    }
}

/// <summary>The code-written half of a deck and the request for the model-written half.</summary>
public sealed record ReviewDeckDraft(ReviewDeckInputs Inputs, DeckHunks Hunks, IReadOnlyList<DeckTestRow> Tests, string? FocusFile,
    string FocusReason, IReadOnlyList<ReviewDeckSeed> Seeds, CompletionRequest Request, ReviewDeckDiff Diff, ReviewDeckDiff SlideDiff,
    string Kind = ReviewDeckKinds.Reviewer)
{
    /// <summary>GitHub #220: the resolved deck prompt, when generation resolved one. Null keeps the built-in request.</summary>
    public ReviewDeckPrompt? Prompt { get; init; }

    /// <summary>GitHub #315: the screenshots of the PR body whose files are in the PR's repository, paired before/after.</summary>
    public IReadOnlyList<DeckImageBlock> Images { get; init; } = [];

    /// <summary>GitHub #315: the body's images left out because their file is not in the PR's repository.</summary>
    public int ImagesDropped { get; init; }

    /// <summary>GitHub #317: the finding a <c>finding</c> deck explains; null for every other kind.</summary>
    public ReviewDeckFindingFacts? Finding { get; init; }

    /// <summary>GitHub #316: what the deck seeds as questions; <c>none</c> also leaves the model's own questions out.</summary>
    public string QuestionMode { get; init; } = ReviewDeckQuestions.Both;

    /// <summary>GitHub #316: whether the PR block shows the verified-findings chip.</summary>
    public bool FindingsChip { get; init; } = true;
}

/// <summary>An assembled deck and the engine's notes on what it dropped or downgraded from the model's answer.</summary>
public sealed record ReviewDeckResult(DeckStory Story, DeckHunks Hunks, IReadOnlyList<string> Problems);

/// <summary>
/// GitHub #217: builds the PR explainer deck. Code writes the <c>pr</c> block, the files list, the hunks JSON and the test rows found in
/// the diff, and seeds the questions from the verified findings (which carry file:line) plus high-risk selected checks no finding answers.
/// The model writes the summary, the flows, the questions' wording and the rollout plan (<see cref="ReviewDeckSchema"/> <c>$defs/answer</c>);
/// the engine then checks its identifiers and line references against the diff (and the file at the head SHA for a line outside it),
/// dropping hunk ids, paths and lines that do not resolve and labelling unverified claims <c>inferred</c>.
/// </summary>
public static class ReviewDeckBuilder
{
    public const string RequestMarker = "PR explainer deck";
    private const int MaxQuestions = 8;
    private const int MaxFlowNodes = 14;
    private const int MaxSlideContextChars = 12_000;

    internal static readonly JsonSerializerOptions AnswerJson = new(JsonSerializerDefaults.Web);

    internal const string AnswerShape = """
        {"summary":{"headline":"","why":"","whyLabel":"documented","points":[{"text":"","label":"inferred"}],"risk":{"level":"low|medium|high","reason":""}},
         "flows":[{"title":"","nodes":[{"id":"n1","label":"","state":"changed","symbol":"","hunks":["h1"],"path":"","line":1}],"edges":[{"from":"n1","to":"n2","state":"same"}]}],
         "asks":[{"id":"q1","ask":""}],
         "questions":[{"level":"minor","body":"","ask":"","label":"inferred","refs":[{"path":"","line":1}]}],
         "rollout":[{"text":"","label":"inferred"}],
         "contracts":[{"text":"","refs":[{"path":"","line":1}]}]}
        """;

    internal const string Rules = """
        Label every prose claim: "verified" only when the diff shows it, "documented" when only the PR body claims it, "inferred" for
        your own reading, "missing" when there is no evidence. Flow nodes name real identifiers from the diff in "symbol" and the hunk
        ids (h1, h2, ...) they come from; a node's state is added (after only), removed (before only), changed or same. A node's "label"
        names the step in at most five words (under 40 characters), never a sentence. A summary point stays "verified" only when it
        names its identifiers in backticks and each is in the diff. Every path and line you give must be a changed file and a line of
        the diff at the head, or of the file at the head.
        """;

    private static readonly string Instructions = $"""
        You write the model half of a {RequestMarker}: a short slide deck a reviewer reads before the diff. Code already wrote the PR
        block, the file list, the hunks and the test rows; you write the summary, up to two flow diagrams of the request or call path
        (before and after), the wording of the seeded questions, any extra questions, the rollout plan, and contracts other repos or
        callers may rely on that a person should check.
        {Rules}
        Answer with exactly one JSON object and nothing else:
        {AnswerShape}
        """;

    internal const string ReleaseShape = """
        {"summary":{"headline":"","why":"","whyLabel":"documented","points":[{"text":"","label":"inferred"}],"risk":{"level":"low|medium|high","reason":""}},
         "rollout":[{"text":"","label":"inferred"}],
         "config":[{"text":"","label":"verified"}],
         "rollback":[{"text":"","label":"inferred"}],
         "watch":[{"text":"","label":"inferred"}],
         "contracts":[{"text":"","refs":[{"path":"","line":1}]}]}
        """;

    internal const string SummaryShape = """
        {"summary":{"headline":"","why":"","whyLabel":"documented","points":[{"text":"","label":"inferred"}],"risk":{"level":"low|medium|high","reason":""}}}
        """;

    /// <summary>GitHub #219: the release (operations) deck's prompt: what on-call and the release manager ask about the same change.</summary>
    private static readonly string ReleaseInstructions = $"""
        You write the model half of a {RequestMarker} of kind release (an operations deck): what an on-call engineer and a release
        manager need before this pull request ships. Code already wrote the PR block, the file list, the hunks and the test rows; you
        write the summary, the rollout order (what ships first and what depends on what), the configuration and deployment changes
        (settings, flags, migrations, infrastructure), the rollback plan, what to watch after release (metrics, logs, alerts, callers)
        and contracts other repos or callers rely on. Up to 3 summary points.
        {Rules}
        Answer with exactly one JSON object and nothing else:
        {ReleaseShape}
        """;

    /// <summary>GitHub #219: the summary card's prompt: one slide, a headline and a short why, small enough to link from the PR comment.</summary>
    private static readonly string SummaryInstructions = $"""
        You write the model half of a {RequestMarker} of kind summary card: ONE slide a person reads from a link in the pull request
        comment. Write a headline of at most 12 words, a why of one or two sentences, at most 3 short points and the risk.
        {Rules}
        Answer with exactly one JSON object and nothing else:
        {SummaryShape}
        """;

    private static string InstructionsOf(string kind) => kind switch
    {
        ReviewDeckKinds.Release => ReleaseInstructions,
        ReviewDeckKinds.Summary => SummaryInstructions,
        ReviewDeckKinds.Finding => ReviewDeckFinding.Instructions,
        _ => Instructions,
    };

    /// <summary>GitHub #220: today's instructions for <paramref name="kind"/>, the text a layer's slide file replaces.</summary>
    internal static string BuiltInText(string kind) => InstructionsOf(kind);

    /// <summary>GitHub #219: a per-PR kind's prompt version (the reviewer deck's is <see cref="PromptVersion"/>).</summary>
    public static string PromptVersionFor(string kind, int? diffChars = null) =>
        ReviewDeckPrompts.VersionOf(kind, InstructionsOf(kind), diffChars, builtIn: true);

    /// <summary>GitHub #219: the fields a per-PR kind's slides are made from, for an incremental update's <c>deck.kind</c> input.</summary>
    internal static string KindHint(string kind) => kind switch
    {
        ReviewDeckKinds.Release => $"This is a release (operations) deck. Its slides: change (summary), rollout (rollout and contracts), config "
            + $"(config), rollback (rollback), watch (watch), post-release (code-written). Fields have this shape:\n{ReleaseShape}",
        ReviewDeckKinds.Summary => $"This is a one-slide summary card. Its slide: card (summary). Fields have this shape:\n{SummaryShape}",
        _ => "This is a reviewer deck.",
    };

    /// <summary>
    /// GitHub #218: marks a single-slide regeneration request (it does not contain <see cref="RequestMarker"/>, so a whole-deck call and a
    /// slide call can be told apart).
    /// </summary>
    public const string SlideRequestMarker = "Rewrite one deck slide";

    private static readonly string SlideInstructions = $"""
        {SlideRequestMarker}: a reviewer asked to regenerate one slide of an explainer deck for a pull request. The deck so far is in
        deck.story; deck.slide names the slide. Write only the fields that slide is made from, listed in deck.slide, better than the
        current version; leave every other field out.
        {Rules}
        Answer with exactly one JSON object and nothing else, with only the slide's fields of this shape:
        {AnswerShape}
        """;

    /// <summary>
    /// GitHub #218: the deck prompt's version, part of a deck's cache key (with repo, PR, head SHA and kind): the story schema version and
    /// a hash of the deck instructions and diff selection, so a prompt change marks every stored deck stale.
    /// </summary>
    public static readonly string PromptVersion = PromptVersionFor(ReviewDeckKinds.Reviewer);

    /// <summary>GitHub #218: the model-written part a slide is made from, by its kicker; null for a slide code writes alone.</summary>
    public static string? SectionOf(DeckSlide slide) => slide.Kicker switch
    {
        "The change" => "summary",
        "Call path" => "flows",
        "Questions" => "questions",
        "Rollout" => "rollout",
        "Summary card" => "summary",
        ReviewDeckFinding.ClaimKicker => "summary",
        "Configuration" => "config",
        "Rollback" => "rollback",
        "Watch after release" => "watch",
        ReviewDeckOutline.StoryKicker => "story",
        _ => null,
    };

    /// <summary>Model order can differ from slide order. Use position only when the slide has no stored flow ordinal.</summary>
    internal static int FlowIndex(DeckStory story, int index) =>
        story.Slides[index].Columns.SelectMany(c => c).OfType<DeckFlowBlock>().FirstOrDefault()?.Id switch
        {
            "flow1" => 0,
            "flow2" => 1,
            _ => story.Slides.Take(index).Sum(s => s.Columns.Sum(c => c.Count(b => b is DeckFlowBlock))),
        };

    /// <summary>GitHub #219: the kicker of the slide a section is made into, in a deck of <paramref name="kind"/>.</summary>
    private static string KickerOf(string section, string kind) => section switch
    {
        "summary" when kind == ReviewDeckKinds.Summary => "Summary card",
        "summary" when kind == ReviewDeckKinds.Finding => ReviewDeckFinding.ClaimKicker,
        _ => ReviewDeckOutline.Kicker(section == "summary" ? ReviewDeckOutline.Change : section),
    };

    private static string Seeded(IReadOnlyList<ReviewDeckSeed> seeds) => string.Join("\n", seeds.Select(s => $"{s.Id} [{s.Level}, {s.Source}] {s.Body}"
        + (s.Refs.Count > 0 ? $" at {string.Join(", ", s.Refs.Select(r => $"{r.Path}:{r.Line}"))}" : "")));

    /// <summary>
    /// GitHub #218 (reopened): marks the outline call of an outline-first deck (it contains neither <see cref="RequestMarker"/> nor
    /// <see cref="SlideRequestMarker"/>, so the three kinds of deck call can be told apart).
    /// </summary>
    public const string OutlineRequestMarker = "Plan the slides of a pull request explainer deck";

    /// <summary>GitHub #218 (reopened): marks the call that writes one pending slide of an outline-first deck the first time it is opened.</summary>
    public const string WriteSlideRequestMarker = "Write one deck slide";

    internal const string OutlineShape = """
        {"headline":"","flows":[{"title":""}],"questions":true}
        """;

    private static readonly string OutlineInstructions = $"""
        {OutlineRequestMarker}: plan a short slide deck a reviewer reads before the diff. Do NOT write the slides; each one is written
        later, when someone opens it. Give the deck's headline (at most 12 words), the titles of up to two flow diagrams of the request
        or call path the change touches (none when there is no meaningful path), and whether the change needs questions for the author
        beyond the seeded ones. Answer with exactly one JSON object and nothing else:
        {OutlineShape}
        """;

    private static readonly string WriteSlideInstructions = $"""
        {WriteSlideRequestMarker}: a reviewer opened one slide of an explainer deck for a pull request that has not been written yet. The
        deck so far is in deck.story (slides not written yet hold placeholders); deck.slide names the slide. Write only the fields that
        slide is made from, listed in deck.slide; leave every other field out.
        {Rules}
        Answer with exactly one JSON object and nothing else, with only the slide's fields of this shape:
        {AnswerShape}
        """;

    /// <summary>GitHub #218 (reopened): the placeholder text of a slide an outline-first deck has not written yet.</summary>
    public const string PendingText = "Not written yet: this slide is written the first time someone opens it.";

    // Share the story allowance with the same capped body, selected checks and test rows used by the whole deck.
    // Host check runs are results, distinct from checks selected for review. Keep the ranked diff on its own budget.
    private static List<CompletionInput> SlideContext(ReviewDeckDraft draft, DeckStory? story = null)
    {
        var context = draft.Request.Inputs.Where(i => i.Name is "deck.body" or "deck.checks" or "deck.tests").ToList();
        var runs = draft.Inputs.Signals?.CheckRuns;
        context.Add(new("deck.check-runs", runs is null ? ReviewPromptInputs.Unavailable : runs.Count == 0 ? "none"
            : string.Join("\n", runs.Select(r => $"{r.Name}: {r.Conclusion ?? r.Status}"))));
        if (story is not null)
        {
            var current = RefreshEvidence(story, draft, refreshQuestions: true).WithoutCoverage();
            context.Insert(0, new("deck.story", JsonSerializer.Serialize(current, ReviewWalk.Json)));
        }

        // Give each source an equal share, redistributing unused space from short inputs to longer ones.
        var remaining = MaxSlideContextChars;
        var count = context.Count;
        foreach (var index in Enumerable.Range(0, count).OrderBy(i => context[i].Body.Length))
        {
            var input = context[index];
            var body = ReviewPromptContext.CapLines(input.Body, remaining / count);
            context[index] = input with { Body = body };
            remaining -= body.Length;
            count--;
        }
        return context;
    }

    // Use the same count and code risk in the prompt and after replacing Questions, including
    // already written summaries. An inferred risk belongs only to the evidence it was written for.
    internal static DeckStory RefreshEvidence(DeckStory story, ReviewDeckDraft draft, bool refreshQuestions = false, List<string>? problems = null)
    {
        var inputs = draft.Inputs;
        var (level, reason) = CodeRisk(inputs);
        var evidence = ReviewDeckEvidence.Compatibility(story, inputs.FindingEvidence);
        var compatible = evidence == DeckEvidenceCompatibility.Compatible;
        DeckBlock RefreshRisk(DeckBlock block) => block switch
        {
            DeckSummaryBlock summary when !compatible || summary.Risk.Reason.Label == "verified" || Rank(level) >= Rank(summary.Risk.Level) =>
                summary with { Risk = new(level, new(reason, "verified")) },
            // The selected file stays pinned, but its original score included the old findings.
            DeckCardBlock { Title: "Why this file first" } card when !compatible =>
                card with { Body = new("Selected when the deck was created.", "documented") },
            _ => block,
        };

        DeckSlide FitChanged(DeckSlide slide) =>
            draft.Prompt?.Outline?.FirstOrDefault(s => ReviewDeckOutline.Kicker(s.Slide) == slide.Kicker)?.Words is { } words
                ? ReviewDeckOutline.Fit(slide, words, problems) : slide;

        DeckSlide Refresh(DeckSlide slide)
        {
            if (refreshQuestions && slide.Kicker == "Questions")
            {
                var promptSeeds = draft.Seeds;
                var previous = slide.Columns.SelectMany(c => c).OfType<DeckQuestionBlock>().Where(q => q.Source != "model").ToList();
                if (previous.Count != promptSeeds.Count || previous.Zip(promptSeeds).Any(pair => !pair.Second.Matches(pair.First, evidence)))
                    return FitChanged(QuestionsSlide(promptSeeds.Select(s =>
                        SeedQuestion(s, previous.FirstOrDefault(q => s.Matches(q, evidence))?.Ask)).ToList()));
            }
            var changed = false;
            var columns = slide.Columns.Select(c => c.Select(block =>
            {
                var refreshed = RefreshRisk(block);
                changed |= refreshed != block;
                return refreshed;
            }).ToList()).ToList();
            return changed ? FitChanged(slide with { Columns = columns }) : slide;
        }

        return story with
        {
            Pr = story.Pr with { Chips = PrBlock(inputs, story.Pr.FocusFile, draft.FindingsChip).Chips },
            Slides = story.Slides.Select(Refresh).ToList(),
        };
    }

    /// <summary>Plan the headline, flow titles and questions using the PR evidence and the short ranked diff.</summary>
    public static CompletionRequest OutlineRequest(ReviewDeckDraft draft)
    {
        var full = draft.Request;
        var inputs = full.Inputs.Where(i => i.Name is "deck.pr" or "deck.files" or "deck.categorise" or "deck.seeded-questions").ToList();
        inputs.AddRange(SlideContext(draft));
        inputs.Add(draft.SlideDiff.Input);
        // GitHub #313: a layer's slide file applies to the outline call too (its outline section, or the rest of the file).
        var instructions = ReviewDeckPrompts.ForCall(OutlineInstructions, draft.Prompt, ReviewDeckPrompts.OutlineSection);
        return new CompletionRequest(instructions, inputs, "text");
    }

    /// <summary>GitHub #218 (reopened): null when <paramref name="text"/> is an outline the engine can use; otherwise why not.</summary>
    public static string? RejectOutline(string text) => TryParseOutline(text, out _, out var reason) ? null : reason;

    internal static bool TryParseOutline(string text, out DeckOutline outline, out string reason)
    {
        outline = null!;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            reason = "The answer holds no JSON object.";
            return false;
        }

        try
        {
            outline = JsonSerializer.Deserialize<DeckOutline>(text[start..(end + 1)], AnswerJson)!;
        }
        catch (JsonException ex)
        {
            reason = $"The answer is not the outline's JSON: {ex.Message}";
            return false;
        }

        if (outline?.Headline is not { Length: > 0 })
        {
            reason = "headline is required.";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>
    /// GitHub #218 (reopened): the outline-first deck: code's slides written in full (the files, read-first, test plan), and every slide
    /// the model writes holding a placeholder from the outline (its headline, its flow titles), listed in <see cref="DeckStory.Pending"/>.
    /// Built by the same assembly as a whole deck from a placeholder answer, so its slides are the ones a whole deck would have.
    /// </summary>
    public static async Task<ReviewDeckResult> AssembleOutlineAsync(ReviewDeckDraft draft, string outlineText,
        Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct)
    {
        if (!TryParseOutline(outlineText, out var outline, out var reason))
            throw new FormatException(reason);
        var placeholder = new AnswerText(PendingText, "missing");
        var flows = (outline.Flows ?? []).Where(f => !string.IsNullOrWhiteSpace(f.Title)).Take(2)
            .Select(f => new AnswerFlow(f.Title, [new AnswerNode("n1", "Not written yet", "same", null, [], null, null)], [])).ToList();
        var questions = draft.Seeds.Count == 0 && outline.Questions == true && draft.QuestionMode != ReviewDeckQuestions.None
            ? new List<AnswerQuestion> { new("question", PendingText, "", "missing", []) }
            : [];
        var answer = new DeckAnswer(new AnswerSummary(Clip(outline.Headline, 120), PendingText, "missing", [], new AnswerRisk("low", "")), flows,
            [], questions, [placeholder], [], [placeholder], [placeholder], [placeholder]);
        var result = await AssembleAsync(draft, answer, readFile, ct);
        var pending = result.Story.Slides.Select((s, i) => (s, i)).Where(x => SectionOf(x.s) is not null).Select(x => x.i).ToList();
        return result with { Story = result.Story with { Pending = pending, DiffCoverage = draft.SlideDiff.Coverage } };
    }

    /// <summary>GitHub #218 (reopened): the outline's answer.</summary>
    internal sealed record DeckOutline(string? Headline, IReadOnlyList<DeckOutlineFlow>? Flows, bool? Questions);

    internal sealed record DeckOutlineFlow(string? Title);

    /// <summary>
    /// GitHub #218: write or regenerate a slide with the deck so far, the outline's evidence and the short ranked diff.
    /// <paramref name="first"/> writes a pending slide for the first time.
    /// </summary>
    public static CompletionRequest SlideRequest(ReviewDeckDraft draft, DeckStory story, int index, string section, bool first = false)
    {
        var slide = story.Slides[index];
        var fields = section switch
        {
            "summary" => "summary",
            "flows" => "flows (exactly one flow)",
            "questions" => "asks and questions",
            "config" => "config (the configuration and deployment changes)",
            "rollback" => "rollback (the rollback plan)",
            "watch" => "watch (what to watch after release)",
            "story" => "summary, and flows with exactly one flow: its first node the state before the change, its last node the state after",
            _ => "rollout and contracts",
        };
        var files = string.Join("\n", draft.Hunks.Files.Select(f =>
            $"{f.Path} [{f.Kind}, {f.Status}] hunks: {string.Join(",", draft.Hunks.Hunks.Where(h => h.Path == f.Path).Select(h => h.Id))}"));
        var text = first ? WriteSlideInstructions : SlideInstructions;
        // GitHub #313: a layer's slide file applies to writing and regenerating one slide (its slide-<section> section, or the rest).
        var instructions = ReviewDeckPrompts.ForCall(text, draft.Prompt, ReviewDeckPrompts.CallSectionPrefix + section);
        return new CompletionRequest(instructions,
        [
            new("deck.slide", $"slide {index + 1}: {slide.Kicker} - {slide.Title}\nwrite: {fields}"),
            .. SlideContext(draft, story),
            new("deck.files", files.Length == 0 ? ReviewPromptInputs.Unavailable : files),
            draft.Request.Inputs.Single(i => i.Name == "deck.seeded-questions"),
            draft.SlideDiff.Input,
        ], "text");
    }

    /// <summary>GitHub #218: null when <paramref name="text"/> holds the fields <paramref name="section"/> is made from; otherwise why not.</summary>
    public static Func<string, string?> RejectSlideAnswer(string section) => text => TryParseSlide(text, section, out _, out var reason) ? null : reason;

    internal static bool TryParseSlide(string text, string section, out DeckAnswer answer, out string reason)
    {
        answer = null!;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            reason = "The answer holds no JSON object.";
            return false;
        }

        try
        {
            answer = JsonSerializer.Deserialize<DeckAnswer>(text[start..(end + 1)], AnswerJson)!;
        }
        catch (JsonException ex)
        {
            reason = $"The answer is not the deck's JSON: {ex.Message}";
            return false;
        }

        reason = section switch
        {
            "story" when answer?.Summary is not { Headline.Length: > 0, Why: not null, Risk.Level: { } storyLevel } || !ReviewDeckSchema.RiskLevels.Contains(storyLevel)
                || answer.Flows is not { Count: > 0 } storyFlows || (storyFlows[0].Nodes?.Count ?? 0) == 0
                => "story needs summary (headline, why, risk.level) and one flow with nodes.",
            "summary" when answer?.Summary is not { Headline.Length: > 0, Why: not null, Risk.Level: { } level } || !ReviewDeckSchema.RiskLevels.Contains(level)
                => "summary needs headline, why and risk.level low, medium or high.",
            "flows" when answer?.Flows is not { Count: > 0 } flows || (flows[0].Nodes?.Count ?? 0) == 0 => "flows needs one flow with nodes.",
            "questions" when answer?.Asks is null && answer?.Questions is null => "asks or questions are required.",
            "rollout" when answer?.Rollout is null => "rollout is required.",
            "config" when answer?.Config is null => "config is required.",
            "rollback" when answer?.Rollback is null => "rollback is required.",
            "watch" when answer?.Watch is null => "watch is required.",
            _ => "",
        };
        return reason.Length == 0;
    }

    /// <summary>
    /// GitHub #218: assembles one regenerated slide from the model's answer for <paramref name="section"/>, checked against the diff like a
    /// whole deck (the same assembly; the other sections are placeholders and are thrown away). <paramref name="flowIndex"/> is which
    /// flow of the deck a <c>Call path</c> slide is. Null when the answer makes no slide.
    /// </summary>
    public static async Task<(DeckSlide? Slide, IReadOnlyList<string> Problems)> AssembleSlideAsync(ReviewDeckDraft draft, string answerText,
        string section, int flowIndex, Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct)
    {
        if (!TryParseSlide(answerText, section, out var answer, out var reason))
            throw new FormatException(reason);
        var filled = answer with
        {
            Summary = section is "summary" or "story" ? answer.Summary : new AnswerSummary("-", "", null, [], new AnswerRisk("low", "")),
            Flows = section is "flows" or "story" ? answer.Flows!.Take(1).ToList() : [],
            Asks = section == "questions" ? answer.Asks : [],
            Questions = section == "questions" ? answer.Questions ?? [] : [],
            Rollout = section == "rollout" ? answer.Rollout : [],
            Contracts = section == "rollout" ? answer.Contracts : [],
            Config = section == "config" ? answer.Config : [],
            Rollback = section == "rollback" ? answer.Rollback : [],
            Watch = section == "watch" ? answer.Watch : [],
        };
        var result = await AssembleAsync(draft, filled, readFile, ct);
        // GitHub #314: under a layer's outline the one flow may sit on the story slide, so the flow is found on any slide.
        var made = result.Story.Slides.SelectMany(s => s.Columns.SelectMany(c => c)).ToList();
        var flow = made.OfType<DeckFlowBlock>().FirstOrDefault() is { } first ? first with { Id = $"flow{flowIndex + 1}" } : null;
        var slide = section switch
        {
            "flows" => flow is null ? null : FlowSlide(flow),
            "story" => result.Story.Slides.FirstOrDefault(s => s.Kicker == ReviewDeckOutline.StoryKicker) is { } story
                ? story with { Columns = story.Columns.Select(c => (IReadOnlyList<DeckBlock>)c.Select(b => b is DeckFlowBlock && flow is not null ? flow : b).ToList()).ToList() }
                : made.OfType<DeckSummaryBlock>().FirstOrDefault() is { } summary ? StorySlide(summary, flow) : null,
            _ => result.Story.Slides.FirstOrDefault(s => s.Kicker == KickerOf(section, draft.Kind)),
        };
        // A whole deck omits an empty section. A single-slide write must keep its position and version history.
        if (section == "questions" && slide is null)
            slide = QuestionsSlide([]);
        return (slide is null ? null : slide with { DiffCoverage = draft.SlideDiff.Coverage }, result.Problems);
    }

    /// <summary>The code-written half and the model request of a deck of <paramref name="kind"/> (GitHub #219; reviewer by default).</summary>
    public static ReviewDeckDraft Prepare(ReviewDeckInputs inputs, ReviewFileClassifier classifier, string kind = ReviewDeckKinds.Reviewer,
        ReviewDeckPrompt? prompt = null)
    {
        var sections = ReviewDiffAnchors.Sections(inputs.Diff);
        var hunks = ReviewDeckHunksBuilder.FromSections(sections, inputs.Files, classifier, inputs.HeadSha);
        var paths = hunks.Files.Select(f => f.Path).ToList();
        var budget = prompt?.DiffChars ?? ReviewDeckPolicySettings.DefaultDiffChars;
        var shortDiff = ReviewDeckDiff.Select(paths, sections, classifier, budget / 3);
        var diff = kind == ReviewDeckKinds.Summary || sections.Values.Sum(s => (long)s.Length) <= budget / 3
            ? shortDiff : ReviewDeckDiff.Select(paths, sections, classifier, budget);
        var tests = ReviewDeckTestPlan.Build(hunks, inputs.Body);
        var (focus, reason) = Focus(inputs, hunks);
        var questionMode = prompt?.QuestionMode ?? ReviewDeckQuestions.Both;
        var seeds = Seeds(inputs, hunks, questionMode);
        var instructions = prompt is { Changed: true } ? prompt.Instructions : null;
        var images = ReviewDeckImages.Parse(inputs.Body, inputs.Repo, inputs.Url, out var dropped);
        return new ReviewDeckDraft(inputs, hunks, tests, focus, reason, seeds,
            Request(inputs, hunks, tests, focus, seeds, kind, diff.Input, instructions), diff, shortDiff, kind)
        {
            Prompt = prompt,
            Images = images,
            ImagesDropped = dropped,
            QuestionMode = questionMode,
            FindingsChip = prompt?.FindingsChip ?? true,
        };
    }

    /// <summary>
    /// The focus file: the request's anchor (a path, or <c>diff-&lt;sha256&gt;</c> with an optional <c>R12</c>/<c>L12</c> suffix) when it
    /// names a changed file, else the file with the highest risk score: categorise's blast radius on a production file, plus each kept
    /// finding's severity there, plus its changed lines as a tie-break.
    /// </summary>
    internal static (string? Path, string Reason) Focus(ReviewDeckInputs inputs, DeckHunks hunks)
    {
        if (!string.IsNullOrWhiteSpace(inputs.Focus))
        {
            var wanted = inputs.Focus.Trim().TrimStart('#');
            var anchor = wanted.StartsWith("diff-", StringComparison.Ordinal) ? wanted[..Math.Min(wanted.Length, 69)] : null;
            if (hunks.Files.FirstOrDefault(f => f.Path == wanted || anchor is not null && f.Anchor == anchor) is { } asked)
                return (asked.Path, "Named by the link this deck was opened from.");
        }

        var c = inputs.Categorisation;
        var blast = c is null ? 0 : new[] { c.Reach, c.ExternalContract, c.Data, c.RollbackAtRelease, c.ReversalAfterMonths, c.Exposure }.Max();
        var best = hunks.Files
            .Select(f => (File: f, Score: (f.Kind == "production" ? blast : 0)
                + inputs.Findings.Where(x => x.File == f.Path).Sum(x => Weight(x.Severity))
                + Math.Min(0.99, (f.Additions + f.Deletions) / 1000.0)))
            .OrderByDescending(x => x.Score).ThenBy(x => x.File.Kind == "production" ? 0 : 1).FirstOrDefault();
        return best.File is null ? (null, "No changed file.") : (best.File.Path, $"Highest risk score ({best.Score:0.##}): categorise's blast radius, findings and size.");
    }

    private static int Weight(ReviewSeverity severity) => severity switch
    {
        ReviewSeverity.Blocker => 8,
        ReviewSeverity.Major => 4,
        ReviewSeverity.Minor => 2,
        _ => 1,
    };

    private static IReadOnlyList<ReviewDeckSeed> Seeds(ReviewDeckInputs inputs, DeckHunks hunks, string mode = ReviewDeckQuestions.Both)
    {
        var seeds = new List<ReviewDeckSeed>();
        // GitHub #316: deck.questions seeds the findings, the checks, both or none.
        var findings = mode is ReviewDeckQuestions.Both or ReviewDeckQuestions.Findings ? inputs.Findings : [];
        var checks = mode is ReviewDeckQuestions.Both or ReviewDeckQuestions.Checks ? inputs.Selection?.Candidates ?? [] : [];
        foreach (var finding in findings.OrderByDescending(f => f.Severity).ThenByDescending(f => f.Confidence).Take(MaxQuestions))
        {
            var refs = finding.Line >= 1 && hunks.Files.Any(f => f.Path == finding.File)
                ? new[] { new DeckRef(finding.File, finding.Line, ReviewDeckHunksBuilder.InDiff(hunks, finding.File, finding.Line)) }
                : [];
            seeds.Add(new ReviewDeckSeed($"q{seeds.Count + 1}", finding.Severity.ToString().ToLowerInvariant(), finding.Title,
                $"{finding.Title}: is this intended, and how is it covered?", refs, "finding", finding.Check));
        }

        var answered = inputs.Findings.Select(f => f.Check).Concat(inputs.Findings.SelectMany(f => f.AlsoChecks ?? []))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var check in checks.Where(c => c.Selected && c.Severity >= ReviewSeverity.Major && !answered.Contains(c.Id))
                     .OrderByDescending(c => c.Severity).ThenByDescending(c => c.Probability ?? 0))
        {
            if (seeds.Count >= MaxQuestions)
                break;
            seeds.Add(new ReviewDeckSeed($"q{seeds.Count + 1}", "check", check.Title,
                $"How does this change satisfy \"{check.Title}\"? No finding answers it.", [], "check", check.Id));
        }

        return seeds;
    }

    private static CompletionRequest Request(ReviewDeckInputs inputs, DeckHunks hunks, IReadOnlyList<DeckTestRow> tests, string? focus,
        IReadOnlyList<ReviewDeckSeed> seeds, string kind, CompletionInput diff, string? instructions = null)
    {
        var files = new StringBuilder();
        foreach (var file in hunks.Files)
        {
            var ids = string.Join(",", hunks.Hunks.Where(h => h.Path == file.Path).Select(h => $"{h.Id}(+{h.NewStart},{h.NewLines})"));
            files.Append($"{file.Path} [{file.Kind}, {file.Status}, +{file.Additions}/-{file.Deletions}] hunks: {ids}\n");
        }

        var seeded = Seeded(seeds);
        var categorise = inputs.Categorisation is { } c
            ? $"change kind {c.ChangeKind}; reach {c.Reach}, external contract {c.ExternalContract}, data {c.Data}, rollback {c.RollbackAtRelease}, "
              + $"reversal {c.ReversalAfterMonths}, exposure {c.Exposure}; categories {string.Join(", ", c.Categories)}"
            : ReviewPromptInputs.Unavailable;
        var selected = string.Join("\n", (inputs.Selection?.Candidates ?? []).Where(x => x.Selected).Select(x => $"{x.Id} [{x.Severity}] {x.Title}"));
        var testRows = string.Join("\n", tests.Select(t => $"{t.Layer} {t.Status}: {t.Name}"));
        return new CompletionRequest(instructions ?? InstructionsOf(kind),
        [
            new("deck.pr", $"{inputs.Repo}#{inputs.Number} {inputs.Title}\nauthor {inputs.Author}\nbase {inputs.BaseSha} head {inputs.HeadSha}\nfocus {focus}"),
            new("deck.body", string.IsNullOrWhiteSpace(inputs.Body) ? ReviewPromptInputs.Unavailable : ReviewPromptContext.CapLines(inputs.Body, 6_000)),
            new("deck.files", files.Length == 0 ? ReviewPromptInputs.Unavailable : files.ToString()),
            new("deck.categorise", categorise),
            new("deck.checks", selected.Length == 0 ? ReviewPromptInputs.Unavailable : selected),
            new("deck.seeded-questions", seeded.Length == 0 ? "none" : seeded),
            new("deck.tests", testRows),
            diff,
        ], "text");
    }

    /// <summary>Null when <paramref name="text"/> is an answer the schema admits; otherwise why it is not.</summary>
    public static string? RejectAnswer(string text) => TryParse(text, out _, out var reason) ? null : reason;

    /// <summary>GitHub #219: <see cref="RejectAnswer"/> for a deck of <paramref name="kind"/>.</summary>
    public static Func<string, string?> RejectAnswerFor(string kind) => text => TryParse(text, out _, out var reason, kind) ? null : reason;

    internal static bool TryParse(string text, out DeckAnswer answer, out string reason, string kind = ReviewDeckKinds.Reviewer)
    {
        answer = null!;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            reason = "The answer holds no JSON object.";
            return false;
        }

        try
        {
            answer = JsonSerializer.Deserialize<DeckAnswer>(text[start..(end + 1)], AnswerJson)!;
        }
        catch (JsonException ex)
        {
            reason = $"The answer is not the deck's JSON: {ex.Message}";
            return false;
        }

        if (answer?.Summary is not { Headline.Length: > 0, Why: not null, Risk.Level: { } level } || !ReviewDeckSchema.RiskLevels.Contains(level))
        {
            reason = "summary needs headline, why and risk.level low, medium or high.";
            return false;
        }

        if (kind == ReviewDeckKinds.Reviewer && (answer.Flows is null || answer.Questions is null || answer.Rollout is null))
        {
            reason = "flows, questions and rollout are required.";
            return false;
        }

        if (kind == ReviewDeckKinds.Release && answer.Rollout is null)
        {
            reason = "rollout is required.";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>
    /// Assembles the deck from the draft and the model's admitted answer, checking every identifier and file:line against the diff;
    /// <paramref name="readFile"/> reads a file at the head SHA (null when the host cannot) for a line outside the diff.
    /// </summary>
    public static async Task<ReviewDeckResult> AssembleAsync(ReviewDeckDraft draft, string answerText,
        Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct)
    {
        if (!TryParse(answerText, out var answer, out var reason, draft.Kind))
            throw new FormatException(reason);
        return await AssembleAsync(draft, answer, readFile, ct);
    }

    internal static async Task<ReviewDeckResult> AssembleAsync(ReviewDeckDraft draft, DeckAnswer answer,
        Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct)
    {
        var problems = new List<string>();
        var inputs = draft.Inputs;
        var hunks = draft.Hunks;
        var hunkIds = hunks.Hunks.Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
        var diffText = string.Join("\n", hunks.Hunks.SelectMany(h => h.Lines).Select(l => l.Text));
        var fileLines = new Dictionary<string, string[]?>(StringComparer.Ordinal);

        async Task<DeckRef?> CheckRef(string? path, int? line, string where)
        {
            if (string.IsNullOrWhiteSpace(path) || line is null)
                return null;
            if (hunks.Files.All(f => f.Path != path))
            {
                problems.Add($"{where}: {path} is not a changed file; the reference was dropped.");
                return null;
            }

            if (line < 1)
            {
                problems.Add($"{where}: {path}:{line} is not a line; the reference was dropped.");
                return null;
            }

            if (ReviewDeckHunksBuilder.InDiff(hunks, path, line.Value))
                return new DeckRef(path, line.Value, true);
            if (!fileLines.TryGetValue(path, out var lines))
            {
                string? text = null;
                try
                {
                    text = await readFile(path, ct);
                }
                catch (CodeHostException)
                {
                }

                fileLines[path] = lines = text?.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            }

            if (lines is not null && line > lines.Length)
            {
                problems.Add($"{where}: {path}:{line} is past the end of the file at the head; the reference was dropped.");
                return null;
            }

            return new DeckRef(path, line.Value, false);
        }

        // Flows: identifiers, hunk ids and lines checked against the diff.
        var flows = new List<DeckFlowBlock>();
        foreach (var (flow, index) in (answer.Flows ?? []).Take(2).Select((f, i) => (f, i)))
        {
            var nodes = new List<DeckFlowNode>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in (flow.Nodes ?? []).Take(MaxFlowNodes))
            {
                var id = string.IsNullOrWhiteSpace(node.Id) || !ids.Add(node.Id) ? $"n{nodes.Count + 1}x" : node.Id;
                ids.Add(id);
                var where = $"flow {index + 1} node {id}";
                var nodeHunks = (node.Hunks ?? []).Where(h => hunkIds.Contains(h)).Distinct().ToList();
                foreach (var unknown in (node.Hunks ?? []).Where(h => !hunkIds.Contains(h)))
                    problems.Add($"{where}: hunk {unknown} is not in the diff; dropped.");
                string? symbol = null;
                if (!string.IsNullOrWhiteSpace(node.Symbol))
                {
                    if (diffText.Contains(node.Symbol.Trim(), StringComparison.Ordinal))
                        symbol = node.Symbol.Trim();
                    else
                        problems.Add($"{where}: identifier {node.Symbol} is not in the diff; the node is labelled inferred.");
                }

                var reference = await CheckRef(node.Path, node.Line, where);
                var state = ReviewDeckSchema.NodeStates.Contains(node.State ?? "") ? node.State! : "same";
                var provenance = symbol is not null || nodeHunks.Count > 0 ? "verified" : "inferred";
                nodes.Add(new DeckFlowNode(id, FlowLabel(node.Label, id), state, nodeHunks, reference, symbol, provenance));
            }

            var edges = new List<DeckFlowEdge>();
            foreach (var edge in flow.Edges ?? [])
            {
                if (!ids.Contains(edge.From ?? "") || !ids.Contains(edge.To ?? ""))
                {
                    problems.Add($"flow {index + 1}: edge {edge.From} -> {edge.To} names an unknown node; dropped.");
                    continue;
                }

                edges.Add(new DeckFlowEdge(edge.From!, edge.To!, ReviewDeckSchema.NodeStates.Contains(edge.State ?? "") ? edge.State! : "same"));
            }

            if (nodes.Count > 0)
                flows.Add(new DeckFlowBlock($"flow{index + 1}", Clip(flow.Title, 120) is { Length: > 0 } title ? title : "Call path", nodes, edges));
        }

        // Questions: the seeds first, worded by the model when it answered for them, then the model's own.
        var asks = (answer.Asks ?? []).Where(a => a.Id is not null && !string.IsNullOrWhiteSpace(a.Ask))
            .GroupBy(a => a.Id!).ToDictionary(g => g.Key, g => g.First().Ask!, StringComparer.Ordinal);
        var questions = draft.Seeds.Select(s => SeedQuestion(s, asks.GetValueOrDefault(s.Id))).ToList();
        // GitHub #316: deck.questions none leaves the model's own questions out too.
        foreach (var (question, index) in (draft.QuestionMode == ReviewDeckQuestions.None ? [] : answer.Questions ?? []).Select((q, i) => (q, i)))
        {
            if (questions.Count >= MaxQuestions || string.IsNullOrWhiteSpace(question.Body))
                break;
            var refs = new List<DeckRef>();
            foreach (var r in question.Refs ?? [])
                if (await CheckRef(r.Path, r.Line, $"question {index + 1}") is { } ok)
                    refs.Add(ok);
            var level = ReviewDeckSchema.QuestionLevels.Contains(question.Level ?? "") ? question.Level! : "question";
            questions.Add(new DeckQuestionBlock(level, Text(question.Body, question.Label, refs.Count > 0),
                Clip(question.Ask, 400) ?? "", refs, "model", null));
        }

        // Summary: the model's prose, code's totals, and the higher of the model's and code's risk.
        var totals = new DeckTotals(hunks.Files.Count,
            hunks.Files.Where(f => f.Kind == "production").Sum(f => f.Additions), hunks.Files.Where(f => f.Kind == "production").Sum(f => f.Deletions),
            hunks.Files.Where(f => f.Kind == "test").Sum(f => f.Additions), hunks.Files.Where(f => f.Kind == "test").Sum(f => f.Deletions));
        var (codeRisk, codeReason) = CodeRisk(inputs);
        var risk = answer.Summary!.Risk is { Level: { } modelRisk } model && Rank(modelRisk) > Rank(codeRisk)
            ? new DeckRisk(modelRisk, Text(model.Reason ?? "", "inferred", false))
            : new DeckRisk(codeRisk, new DeckText(codeReason, "verified"));
        DeckSummaryBlock Summary(AnswerSummary prose) => new(
            Text(prose.Headline!, "inferred", false),
            Text(prose.Why!, prose.WhyLabel ?? "inferred", false),
            (prose.Points ?? []).Take(6).Select(p => Text(p.Text ?? "", p.Label, IdentifiersInDiff(p.Text, diffText)))
                .Where(p => p.Text.Length > 0).ToList(),
            totals, risk);
        var summary = Summary(answer.Summary);

        var rollout = Steps(answer.Rollout, "No rollout plan in the PR body or the diff.");

        var contracts = new List<string>();
        foreach (var contract in (answer.Contracts ?? []).Where(c => !string.IsNullOrWhiteSpace(c.Text)).Take(4))
        {
            var at = new List<string>();
            foreach (var r in contract.Refs ?? [])
                if (await CheckRef(r.Path, r.Line, "contract") is { } ok)
                    at.Add($"{ok.Path}:{ok.Line}");
            contracts.Add(Clip(contract.Text, 300) + (at.Count > 0 ? $" ({string.Join(", ", at)})" : ""));
        }

        var slides = draft.Kind switch
        {
            ReviewDeckKinds.Summary => [new DeckSlide("Summary card", summary.Headline.Text, "single", [[summary]])],
            // GitHub #317: one finding: the claim, its path, the evidence, what verify checked and the question.
            ReviewDeckKinds.Finding => ReviewDeckFinding.Slides(draft, summary, flows, questions),
            // GitHub #314: a layer's outline sets the slides and their order.
            _ when draft.Prompt?.Outline is { } outline => OutlineSlides(draft, outline, summary,
                answer.StorySummary is { } storyProse ? Summary(storyProse) : summary, flows, questions, rollout, contracts, answer, problems),
            ReviewDeckKinds.Release => ReleaseSlides(draft, summary, rollout, contracts, answer),
            _ => Slides(draft, summary, flows, questions, rollout, contracts),
        };
        if (draft.ImagesDropped > 0 && slides.Any(s => s.Kicker == ImagesKicker))
            problems.Add($"{ImagesKicker}: {draft.ImagesDropped} image(s) of the PR body left out: their files are not in {inputs.Repo}.");
        var story = new DeckStory(ReviewDeckSchema.Version, PrBlock(inputs, draft.FocusFile, draft.FindingsChip), slides)
        {
            FindingEvidence = inputs.FindingEvidence,
            Kind = draft.Kind == ReviewDeckKinds.Reviewer ? null : draft.Kind,
            DiffCoverage = draft.Diff.Coverage,
        };
        return new ReviewDeckResult(story, hunks, problems);
    }

    /// <summary>Model-written steps (at most eight), or one <c>missing</c> line saying there are none.</summary>
    internal static List<DeckText> Steps(IReadOnlyList<AnswerText>? steps, string none)
    {
        var list = (steps ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Text)).Take(8).Select(s => Text(s.Text!, s.Label, false)).ToList();
        if (list.Count == 0)
            list.Add(new DeckText(none, "missing"));
        return list;
    }

    /// <summary>A path that configures or deploys the service rather than being its code.</summary>
    internal static bool IsDeployPath(string path)
    {
        var p = path.Replace('\\', '/').ToLowerInvariant();
        return p.Contains("deploy") || p.Contains("helm") || p.Contains("k8s/") || p.Contains("kubernetes") || p.Contains("terraform")
            || p.EndsWith("dockerfile", StringComparison.Ordinal) || p.Contains("docker-compose") || p.StartsWith(".github/workflows/", StringComparison.Ordinal)
            || p.Contains("appsettings") || p.Contains("/migrations/") || p.StartsWith("migrations/", StringComparison.Ordinal) || p.EndsWith(".env", StringComparison.Ordinal);
    }

    /// <summary>
    /// GitHub #219: the release (operations) deck: the change, the rollout order, the configuration and deployment changes (code lists
    /// the config and deployment files; the model says what they change), the rollback plan, what to watch after release, and the
    /// post-release test rows code found (a <c>missing</c> row when there are none).
    /// </summary>
    private static List<DeckSlide> ReleaseSlides(ReviewDeckDraft draft, DeckSummaryBlock summary, List<DeckText> rollout, List<string> contracts,
        DeckAnswer answer) =>
    [
        ChangeSlide(draft, summary, true),
        RolloutSlide(rollout, contracts, "Rollout order"),
        ConfigSlide(draft, answer),
        RollbackSlide(answer),
        WatchSlide(answer),
        PostReleaseSlide(draft),
    ];

    private static List<DeckSlide> Slides(ReviewDeckDraft draft, DeckSummaryBlock summary, List<DeckFlowBlock> flows,
        List<DeckQuestionBlock> questions, List<DeckText> rollout, List<string> contracts)
    {
        var slides = new List<DeckSlide> { ChangeSlide(draft, summary, true) };
        // GitHub #315: the PR body's screenshots come right after the change.
        if (ImagesSlide(draft) is { } images)
            slides.Add(images);
        slides.AddRange(flows.Select(FlowSlide));
        if (ReadFirstSlide(draft) is { } readFirst)
            slides.Add(readFirst);
        if (questions.Count > 0)
            slides.Add(QuestionsSlide(questions));
        slides.Add(RolloutSlide(rollout, contracts, "How it ships"));
        slides.Add(TestsSlide(draft));
        return slides;
    }

    /// <summary>
    /// GitHub #314: the slides of a layer's outline, in its order, from the same pieces as the built-in sets. A story slide takes the
    /// first flow (the flow slides then show the rest); a slide with a word limit is fitted to it.
    /// </summary>
    private static List<DeckSlide> OutlineSlides(ReviewDeckDraft draft, IReadOnlyList<ReviewDeckOutlineSlide> outline, DeckSummaryBlock summary,
        DeckSummaryBlock storySummary, List<DeckFlowBlock> flows, List<DeckQuestionBlock> questions, List<DeckText> rollout,
        List<string> contracts, DeckAnswer answer, List<string> problems)
    {
        var release = draft.Kind == ReviewDeckKinds.Release;
        var storyTakesFlow = outline.Any(s => s.Slide == ReviewDeckOutline.Story) && flows.Count > 0;
        var slides = new List<DeckSlide>();
        foreach (var entry in outline)
        {
            var made = entry.Slide switch
            {
                ReviewDeckOutline.Change => [ChangeSlide(draft, summary, entry.Files)],
                ReviewDeckOutline.Story => [StorySlide(storySummary, flows.FirstOrDefault())],
                ReviewDeckOutline.Flows => flows.Skip(storyTakesFlow ? 1 : 0).Select(FlowSlide).ToList(),
                ReviewDeckOutline.ReadFirst => ReadFirstSlide(draft) is { } readFirst ? [readFirst] : [],
                ReviewDeckOutline.Questions => questions.Count > 0 ? [QuestionsSlide(questions)] : [],
                ReviewDeckOutline.Rollout => [RolloutSlide(rollout, contracts, release ? "Rollout order" : "How it ships")],
                ReviewDeckOutline.Tests => [TestsSlide(draft)],
                ReviewDeckOutline.Config => [ConfigSlide(draft, answer)],
                ReviewDeckOutline.Rollback => [RollbackSlide(answer)],
                ReviewDeckOutline.Watch => [WatchSlide(answer)],
                ReviewDeckOutline.PostRelease => [PostReleaseSlide(draft)],
                ReviewDeckOutline.Images => ImagesSlide(draft) is { } images ? [images] : [],
                _ => new List<DeckSlide>(),
            };
            slides.AddRange(entry.Words is { } words ? made.Select(s => ReviewDeckOutline.Fit(s, words, problems)) : made);
        }

        if (outline.Any(s => s.Slide == ReviewDeckOutline.Story) && flows.Count == 0)
            problems.Add($"{ReviewDeckOutline.StoryKicker}: the answer has no flow, so the slide shows the summary alone.");
        if (slides.Count == 0)
        {
            const string message = "No content is available for the slides requested by this outline.";
            problems.Add(message);
            slides.Add(new("No content", "Nothing to show", "single", [[new DeckCardBlock("Deck outline", new(message, "missing"))]]));
        }
        return slides;
    }

    private static DeckSlide ChangeSlide(ReviewDeckDraft draft, DeckSummaryBlock summary, bool files) => files
        ? new("The change", summary.Headline.Text, "two", [[summary], [new DeckFilesBlock(draft.Hunks.Files.Select(f => f.Path).ToList())]])
        : new("The change", summary.Headline.Text, "single", [[summary]]);

    /// <summary>GitHub #314: the summary and one flow on one slide (before and after); the summary alone when there is no flow.</summary>
    internal static DeckSlide StorySlide(DeckSummaryBlock summary, DeckFlowBlock? flow) => flow is null
        ? new(ReviewDeckOutline.StoryKicker, summary.Headline.Text, "single", [[summary]])
        : new(ReviewDeckOutline.StoryKicker, summary.Headline.Text, "two", [[summary], [flow]]);

    private static DeckSlide FlowSlide(DeckFlowBlock flow) => new("Call path", flow.Title, "single", [[flow]]);

    /// <summary>GitHub #315: the kicker of the screenshots slide (code-written).</summary>
    public const string ImagesKicker = "Screenshots";

    /// <summary>
    /// GitHub #315: the PR body's screenshots: before and after side by side (the before images in the first column, the after images
    /// in the second, the unpaired ones under the column with fewer) when the body pairs them, else in one column. Null with none.
    /// </summary>
    internal static DeckSlide? ImagesSlide(ReviewDeckDraft draft)
    {
        var images = draft.Images;
        if (images.Count == 0)
            return null;
        var before = images.Where(i => i.Pair == ReviewDeckImages.Before).ToList<DeckBlock>();
        var after = images.Where(i => i.Pair == ReviewDeckImages.After).ToList<DeckBlock>();
        if (before.Count == 0 || after.Count == 0)
            return new(ImagesKicker, images.Count == 1 ? images[0].Caption : "From the pull request", "single", [images.ToList<DeckBlock>()]);
        foreach (var other in images.Where(i => i.Pair is null))
            (before.Count <= after.Count ? before : after).Add(other);
        return new(ImagesKicker, "Before and after", "two-even", [before, after]);
    }

    private static DeckSlide? ReadFirstSlide(ReviewDeckDraft draft)
    {
        if (draft.FocusFile is not { } focus)
            return null;
        List<DeckBlock> focusBlocks = [new DeckCardBlock("Why this file first", new DeckText(draft.FocusReason, "verified"))];
        focusBlocks.AddRange(draft.Hunks.Hunks.Where(h => h.Path == focus).Take(4)
            .Select(h => new DeckHunkBlock(h.Id, null) { From = ReviewDeckReadFirst.StartOf(h, draft.Inputs.Findings) }));
        return new("Read first", focus, "single", [focusBlocks]);
    }

    private static DeckQuestionBlock SeedQuestion(ReviewDeckSeed seed, string? ask) =>
        new(seed.Level, new(seed.Body, seed.Source == "finding" ? "verified" : ReviewDeckSchema.CheckLabel),
            Clip(ask, 400) is { Length: > 0 } text ? text : seed.DefaultAsk, seed.Refs, seed.Source, seed.CheckId);

    private static DeckSlide QuestionsSlide(List<DeckQuestionBlock> questions)
    {
        if (questions.Count == 0)
            return new("Questions", "What to ask the author", "single",
                [[new DeckCardBlock("No open questions", new("There are no questions for this review.", "verified"))]]);
        var half = (questions.Count + 1) / 2;
        return new("Questions", "What to ask the author", questions.Count > 2 ? "two-even" : "single",
            questions.Count > 2 ? [questions.Take(half).ToList<DeckBlock>(), questions.Skip(half).ToList<DeckBlock>()] : [questions.ToList<DeckBlock>()]);
    }

    private static DeckSlide RolloutSlide(List<DeckText> rollout, List<string> contracts, string title)
    {
        List<DeckBlock> plan = [new DeckPlanBlock(rollout)];
        if (contracts.Count > 0)
            plan.Add(new DeckCardBlock("Contracts a person should check", new DeckText(string.Join("\n", contracts), "inferred")));
        return new("Rollout", title, "single", [plan]);
    }

    private static DeckSlide TestsSlide(ReviewDeckDraft draft) =>
        new("Test plan", "What is tested, and what is not", "single", [[new DeckTestsBlock(draft.Tests)]]);

    private static DeckSlide ConfigSlide(ReviewDeckDraft draft, DeckAnswer answer)
    {
        var configFiles = draft.Hunks.Files.Where(f => f.Kind == "config" || IsDeployPath(f.Path)).Select(f => f.Path).ToList();
        List<DeckBlock> config = [new DeckPlanBlock(Steps(answer.Config, configFiles.Count == 0
            ? "No configuration or deployment change in the diff."
            : "The model said nothing about these configuration and deployment files."))];
        if (configFiles.Count > 0)
            config.Insert(0, new DeckFilesBlock(configFiles));
        return new("Configuration", "Configuration and deployment changes", "single", [config]);
    }

    private static DeckSlide RollbackSlide(DeckAnswer answer) =>
        new("Rollback", "How to roll back", "single", [[new DeckPlanBlock(Steps(answer.Rollback, "No rollback plan in the PR body or the diff."))]]);

    private static DeckSlide WatchSlide(DeckAnswer answer) =>
        new("Watch after release", "What to watch after release", "single",
            [[new DeckPlanBlock(Steps(answer.Watch, "Nothing to watch named in the PR body or the diff."))]]);

    private static DeckSlide PostReleaseSlide(ReviewDeckDraft draft)
    {
        var postRelease = draft.Tests.Where(t => t.Layer == "post-release").ToList();
        if (postRelease.Count == 0)
            postRelease.Add(new DeckTestRow("post-release", "missing", "No post-release check named in the PR body or the diff.", null, null));
        return new("Post-release tests", "Post-release test rows", "single", [[new DeckTestsBlock(postRelease)]]);
    }

    internal static DeckPr PrBlock(ReviewDeckInputs inputs, string? focus, bool findingsChip = true)
    {
        var chips = new List<DeckChip>();
        if (inputs.SizeBucket is { Length: > 0 } size)
            chips.Add(new($"size {size}", "info"));
        if (inputs.Categorisation is { ChangeKind.Length: > 0 } c)
        {
            chips.Add(new(c.ChangeKind, "info"));
            // GitHub #318: a category the change kind already names is not a second chip.
            chips.AddRange(c.Categories.Where(category => !string.IsNullOrWhiteSpace(category))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(category => !string.Equals(category, c.ChangeKind, StringComparison.OrdinalIgnoreCase))
                .Take(4).Select(category => new DeckChip(category, "warn")));
        }

        var blocking = inputs.Findings.Count(f => f.Severity >= ReviewSeverity.Major);
        // GitHub #316: deck.findingsChip false leaves the findings chip out.
        if (findingsChip)
            chips.Add(inputs.Findings.Count == 0 ? new("no verified findings", "ok") : new($"{inputs.Findings.Count} verified findings", blocking > 0 ? "risk" : "warn"));
        if (inputs.Signals is { } signals)
        {
            var failing = signals.CheckRuns.Count(r => r.Conclusion is "failure" or "timed_out" or "cancelled" or "action_required");
            var pending = signals.CheckRuns.Count(r => r.Conclusion is null);
            if (signals.CheckRuns.Count > 0)
                chips.Add(failing > 0 ? new($"{failing} checks failing", "risk") : pending > 0 ? new($"{pending} checks pending", "warn")
                    : new($"{signals.CheckRuns.Count} checks passing", "ok"));
            foreach (var review in signals.Reviews.GroupBy(r => r.Login, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()).Take(4))
                chips.Add(new($"{review.Login}: {review.State.ToLowerInvariant().Replace('_', ' ')}",
                    review.State == "APPROVED" ? "ok" : review.State == "CHANGES_REQUESTED" ? "risk" : "info"));
        }

        return new DeckPr(inputs.Host, inputs.Repo, inputs.Number, inputs.Title, inputs.BaseSha, inputs.HeadSha, inputs.Author, inputs.Url, focus, chips);
    }

    internal static (string Level, string Reason) CodeRisk(ReviewDeckInputs inputs)
    {
        var c = inputs.Categorisation;
        var blast = c is null ? 0 : new[] { c.Reach, c.ExternalContract, c.Data, c.RollbackAtRelease, c.ReversalAfterMonths, c.Exposure }.Max();
        var worst = inputs.Findings.Count == 0 ? (ReviewSeverity?)null : inputs.Findings.Max(f => f.Severity);
        var level = blast >= 4 || worst == ReviewSeverity.Blocker ? "high" : blast >= 3 || worst == ReviewSeverity.Major ? "medium" : "low";
        var reason = c is null ? "No categorise answer." : $"Categorise's highest blast-radius score is {blast} of 5.";
        if (worst is { } severity)
            reason += $" The worst verified finding is {severity.ToString().ToLowerInvariant()}.";
        return (level, reason);
    }

    internal static int Rank(string level) => level switch { "high" => 2, "medium" => 1, _ => 0 };

    /// <summary>A model-written prose field: its own label, with <c>verified</c> kept only when its references checked out.</summary>
    /// <summary>
    /// GitHub #318: a summary point can stay verified when it names identifiers in backticks and every one of them is in the diff, as a
    /// flow node's symbol is checked; a point with none is the model's reading.
    /// </summary>
    internal static bool IdentifiersInDiff(string? text, string diffText)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var names = System.Text.RegularExpressions.Regex.Matches(text, @"`([^`\r\n]{2,120})`").Select(m => m.Groups[1].Value.Trim()).ToList();
        return names.Count > 0 && names.All(name => name.Length > 0 && diffText.Contains(name, StringComparison.Ordinal));
    }

    internal static DeckText Text(string text, string? label, bool referenced)
    {
        var known = ReviewDeckSchema.Labels.Contains(label ?? "") ? label! : "inferred";
        return new DeckText(Clip(text, 600) ?? "", known == "verified" && !referenced ? "inferred" : known);
    }

    internal static string FlowLabel(string? label, string id) => string.IsNullOrWhiteSpace(label) ? id : label.Trim();

    internal static string? Clip(string? text, int max) =>
        text is null ? null : text.Trim() is var t && t.Length <= max ? t : t[..(max - 3)] + "...";

    // The model's answer ($defs/answer). GitHub #219: the release deck adds config, rollback and watch.
    internal sealed record DeckAnswer(AnswerSummary? Summary, IReadOnlyList<AnswerFlow>? Flows, IReadOnlyList<AnswerAsk>? Asks,
        IReadOnlyList<AnswerQuestion>? Questions, IReadOnlyList<AnswerText>? Rollout, IReadOnlyList<AnswerContract>? Contracts,
        IReadOnlyList<AnswerText>? Config = null, IReadOnlyList<AnswerText>? Rollback = null, IReadOnlyList<AnswerText>? Watch = null)
    {
        // Only reconstruction can supply a separately fitted Story. The model still writes one summary.
        internal AnswerSummary? StorySummary { get; init; }
    }

    internal sealed record AnswerSummary(string? Headline, string? Why, string? WhyLabel, IReadOnlyList<AnswerText>? Points, AnswerRisk? Risk);

    internal sealed record AnswerRisk(string? Level, string? Reason);

    internal sealed record AnswerText(string? Text, string? Label);

    /// <summary>GitHub #218 follow-up: <see cref="Id"/> names the previous deck's flow slide an incremental answer updates (flow1, flow2).</summary>
    internal sealed record AnswerFlow(string? Title, IReadOnlyList<AnswerNode>? Nodes, IReadOnlyList<AnswerEdge>? Edges, string? Id = null);

    internal sealed record AnswerNode(string? Id, string? Label, string? State, string? Symbol, IReadOnlyList<string>? Hunks, string? Path, int? Line);

    internal sealed record AnswerEdge(string? From, string? To, string? State);

    internal sealed record AnswerAsk(string? Id, string? Ask);

    internal sealed record AnswerRef(string? Path, int? Line);

    internal sealed record AnswerQuestion(string? Level, string? Body, string? Ask, string? Label, IReadOnlyList<AnswerRef>? Refs);

    internal sealed record AnswerContract(string? Text, IReadOnlyList<AnswerRef>? Refs);
}
