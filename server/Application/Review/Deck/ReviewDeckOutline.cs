using System.Text;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>GitHub #314: one slide of a layer's deck outline: its type, an optional word limit and (on <c>change</c>) whether files show.</summary>
public sealed record ReviewDeckOutlineSlide(string Slide, int? Words, bool Files);

/// <summary>
/// GitHub #314: a layer's slide set and order for a per-PR deck (<c>deck.outlines</c>), built from the slides the engine already makes:
/// the change, a story slide (the summary and the first flow together, before and after), the call paths, read first, questions,
/// rollout and the test plan, and on a release deck configuration, rollback, watch and post-release tests. A slide left out is not
/// made; the model's answer keeps its shape, and the instructions say which slides there are and their word limits.
/// </summary>
public static class ReviewDeckOutline
{
    public const string Change = "change";
    public const string Story = "story";
    public const string Flows = "flows";
    public const string ReadFirst = "read-first";
    public const string Questions = "questions";
    public const string Rollout = "rollout";
    public const string Tests = "tests";
    public const string Config = "config";
    public const string Rollback = "rollback";
    public const string Watch = "watch";
    public const string PostRelease = "post-release";
    public const string Images = "images";

    /// <summary>The kicker of the story slide: the summary and one flow on one slide, its first node the state before, its last the state after.</summary>
    public const string StoryKicker = "Before and after";

    public const int MinWords = 20;
    public const int MaxWords = 1000;

    /// <summary>The slides an outline of <paramref name="kind"/> may name; empty for a kind with no outline (summary card, multi-PR decks).</summary>
    public static IReadOnlyList<string> SlidesOf(string kind) => kind switch
    {
        ReviewDeckKinds.Reviewer => [Change, Story, Flows, ReadFirst, Questions, Rollout, Tests, Images],
        ReviewDeckKinds.Release => [Change, Rollout, Config, Rollback, Watch, PostRelease, ReadFirst, Tests, Images],
        _ => [],
    };

    /// <summary>
    /// The outline of <paramref name="kind"/> in <paramref name="deck"/>; null keeps the built-in slides (no entry, an empty list, or a
    /// kind with no outline). A slide the kind cannot have, or a repeat, is left out (the settings validator names both).
    /// </summary>
    public static IReadOnlyList<ReviewDeckOutlineSlide>? Of(ReviewDeckPolicySettings? deck, string kind)
    {
        if (deck?.Outlines is not { } outlines || !outlines.TryGetValue(kind, out var list) || list is not { Count: > 0 })
            return null;
        var allowed = SlidesOf(kind);
        var slides = list.Where(s => s is not null && allowed.Contains(s.Slide)).DistinctBy(s => s.Slide)
            .Select(s => new ReviewDeckOutlineSlide(s.Slide, s.Words is { } words ? Math.Clamp(words, MinWords, MaxWords) : null, s.Files != false))
            .ToList();
        return slides.Count == 0 ? null : slides;
    }

    /// <summary>The outline slide a model section is written for (<c>summary</c> is the change slide's), or null.</summary>
    internal static ReviewDeckOutlineSlide? ForSection(IReadOnlyList<ReviewDeckOutlineSlide> outline, string section) =>
        outline.FirstOrDefault(s => s.Slide == (section == "summary" ? Change : section));

    private static bool Has(IReadOnlyList<ReviewDeckOutlineSlide> outline, string slide) => outline.Any(s => s.Slide == slide);

    /// <summary>
    /// The outline as a note on the whole-deck and outline calls: the slides in order with their word limits, and which fields the
    /// model can leave empty because no slide shows them.
    /// </summary>
    public static string Note(IReadOnlyList<ReviewDeckOutlineSlide> outline, string kind)
    {
        var text = new StringBuilder("This deck's slides are set by its layer (deck.outlines), in this order:\n");
        for (var i = 0; i < outline.Count; i++)
        {
            var slide = outline[i];
            text.Append(i + 1).Append(". ").Append(Describe(slide, outline, kind));
            if (slide.Words is { } words)
                text.Append($" At most {words} words.");
            text.Append('\n');
        }

        if (kind == ReviewDeckKinds.Reviewer)
        {
            if (!Has(outline, Story) && !Has(outline, Flows))
                text.Append("There is no flow slide: answer flows as [].\n");
            else if (!Has(outline, Flows))
                text.Append("Write exactly one flow, for the Before and after slide.\n");
            if (!Has(outline, Questions))
                text.Append("There is no Questions slide: answer asks and questions as [].\n");
        }

        if (!Has(outline, Rollout))
            text.Append("There is no Rollout slide: answer rollout and contracts as [].\n");
        if (kind == ReviewDeckKinds.Release)
            foreach (var (slide, field) in new[] { (Config, "config"), (Rollback, "rollback"), (Watch, "watch") })
                if (!Has(outline, slide))
                    text.Append($"There is no {field} slide: answer {field} as [].\n");
        return text.ToString().TrimEnd();
    }

    /// <summary>
    /// The note on one outline, write or regenerate call (<paramref name="call"/>: <c>outline</c> or <c>slide-&lt;section&gt;</c>): the
    /// whole outline for the outline call, the slide's word limit for a slide call. Null when there is nothing to add.
    /// </summary>
    internal static string? CallNote(IReadOnlyList<ReviewDeckOutlineSlide> outline, string kind, string call)
    {
        if (call == ReviewDeckPrompts.OutlineSection)
            return Note(outline, kind);
        var section = call.StartsWith(ReviewDeckPrompts.CallSectionPrefix, StringComparison.Ordinal) ? call[ReviewDeckPrompts.CallSectionPrefix.Length..] : call;
        return ForSection(outline, section)?.Words is { } words
            ? $"This slide holds at most {words} words of prose (the deck's layer sets it); keep to the few points that matter most."
            : null;
    }

    private static string Describe(ReviewDeckOutlineSlide slide, IReadOnlyList<ReviewDeckOutlineSlide> outline, string kind) => slide.Slide switch
    {
        Change => slide.Files ? "The change: the summary and the changed files." : "The change: the summary.",
        Story => $"{StoryKicker}: the summary and the first flow on one slide; that flow's first node is the state before the change and its "
            + "last node the state after.",
        Flows => Has(outline, Story) ? "Call path: one slide for each further flow." : "Call path: one slide for each flow.",
        ReadFirst => "Read first: the file to start with and its hunks (written by code).",
        Questions => "Questions: the seeded questions and any extra ones for the author.",
        Rollout => kind == ReviewDeckKinds.Release ? "Rollout: the rollout order and contracts." : "Rollout: how it ships, and contracts.",
        Tests => "Test plan: the test rows (written by code).",
        Config => "Configuration: the configuration and deployment changes.",
        Rollback => "Rollback: the rollback plan.",
        Watch => "Watch after release: what to watch after release.",
        PostRelease => "Post-release tests: the post-release test rows (written by code).",
        Images => "Screenshots: the pull request's own screenshots (shown by code).",
        var other => other,
    };

    /// <summary>
    /// Keeps <paramref name="slide"/> within <paramref name="words"/> words of prose: leaves out a trailing contracts card, then trailing
    /// questions, plan steps and summary points (one of each stays), and records what was left out in <paramref name="problems"/>.
    /// </summary>
    internal static DeckSlide Fit(DeckSlide slide, int words, List<string> problems)
    {
        var columns = slide.Columns.Select(c => c.ToList()).ToList();
        var before = Total(columns);
        var cut = 0;
        while (Total(columns) > words && DropOne(columns))
            cut++;
        if (cut == 0)
            return slide;
        var after = Total(columns);
        problems.Add($"{slide.Kicker}: {cut} item(s) left out to keep the slide within {words} words ({before} -> {after})"
            + (after > words ? "; still over" : "") + ".");
        return slide with { Columns = columns.Select(c => (IReadOnlyList<DeckBlock>)c).ToList() };
    }

    internal static int Count(string? text) => string.IsNullOrWhiteSpace(text) ? 0 : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>The words of prose in a block: summary, plan steps, questions and cards. Flows, hunks, files and test rows count none.</summary>
    internal static int Words(DeckBlock block) => block switch
    {
        DeckSummaryBlock s => Count(s.Headline.Text) + Count(s.Why.Text) + s.Points.Sum(p => Count(p.Text)) + Count(s.Risk.Reason.Text),
        DeckPlanBlock p => p.Steps.Sum(t => Count(t.Text)),
        DeckQuestionBlock q => Count(q.Body.Text) + Count(q.Ask),
        DeckCardBlock c => Count(c.Title) + Count(c.Body.Text),
        _ => 0,
    };

    private static int Total(List<List<DeckBlock>> columns) => columns.Sum(c => c.Sum(Words));

    private static bool DropOne(List<List<DeckBlock>> columns)
    {
        foreach (var column in columns)
        {
            var card = column.FindLastIndex(b => b is DeckCardBlock);
            if (card >= 0 && column.Any(b => b is not DeckCardBlock))
            {
                column.RemoveAt(card);
                return true;
            }
        }

        if (columns.Sum(c => c.Count(b => b is DeckQuestionBlock)) > 1)
        {
            var column = columns.Last(c => c.Any(b => b is DeckQuestionBlock));
            column.RemoveAt(column.FindLastIndex(b => b is DeckQuestionBlock));
            return true;
        }

        foreach (var column in columns)
            for (var i = column.Count - 1; i >= 0; i--)
            {
                if (column[i] is DeckPlanBlock { Steps.Count: > 1 } plan)
                {
                    column[i] = plan with { Steps = plan.Steps.Take(plan.Steps.Count - 1).ToList() };
                    return true;
                }

                if (column[i] is DeckSummaryBlock { Points.Count: > 0 } summary)
                {
                    column[i] = summary with { Points = summary.Points.Take(summary.Points.Count - 1).ToList() };
                    return true;
                }
            }

        return false;
    }
}
