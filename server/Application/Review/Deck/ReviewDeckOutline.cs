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

    internal static string Kicker(string slide) => slide switch
    {
        Change => "The change",
        Story => StoryKicker,
        Flows => "Call path",
        ReadFirst => "Read first",
        Questions => "Questions",
        Rollout => "Rollout",
        Tests => "Test plan",
        Config => "Configuration",
        Rollback => "Rollback",
        Watch => "Watch after release",
        PostRelease => "Post-release tests",
        Images => ReviewDeckBuilder.ImagesKicker,
        _ => slide,
    };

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
            text.Append(i + 1).Append(". ").Append(Kicker(slide.Slide)).Append(": ").Append(Describe(slide, outline, kind));
            if (slide.Words is { } words)
                text.Append($" At most {words} words.");
            text.Append('\n');
        }

        if (outline.Any(s => s.Words is not null))
            text.Append(ProseRule).Append('\n');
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

    private const string ProseRule = "Count whitespace-separated words across the headline, why, points and risk reason, "
        + "question bodies and asks, plan steps and card titles and bodies. Exclude graph labels, screenshots, files, hunks and test rows.";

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
            ? $"This slide holds at most {words} words of prose (the deck's layer sets it). {ProseRule}"
            : null;
    }

    private static string Describe(ReviewDeckOutlineSlide slide, IReadOnlyList<ReviewDeckOutlineSlide> outline, string kind) => slide.Slide switch
    {
        Change => slide.Files ? "the summary and the changed files." : "the summary.",
        Story => "the summary and the first flow on one slide; that flow's first node is the state before the change and its "
            + "last node the state after.",
        Flows => Has(outline, Story) ? "one slide for each further flow." : "one slide for each flow.",
        ReadFirst => "the file to start with and its hunks (written by code).",
        Questions => "the seeded questions and any extra ones for the author.",
        Rollout => kind == ReviewDeckKinds.Release ? "the rollout order and contracts." : "how it ships, and contracts.",
        Tests => "the test rows (written by code).",
        Config => "the configuration and deployment changes.",
        Rollback => "the rollback plan.",
        Watch => "what to watch after release.",
        PostRelease => "the post-release test rows (written by code).",
        Images => "the pull request's own screenshots (shown by code).",
        var other => other,
    };

    /// <summary>
    /// Drop whole items first, then shorten the remaining prose without losing any nonempty field.
    /// </summary>
    internal static DeckSlide Fit(DeckSlide slide, int words, List<string>? problems)
    {
        var before = slide.Columns.Sum(c => c.Sum(Words));
        if (before <= words)
            return slide;
        var columns = slide.Columns.Select(c => c.ToList()).ToList();
        var after = before;
        var cut = 0;
        while (after > words && DropOne(columns))
        {
            cut++;
            after = Total(columns);
        }

        if (after > words)
        {
            // After whole-item removal, at most one prose block remains on an outlined slide.
            foreach (var column in columns)
                for (var i = 0; i < column.Count; i++)
                    column[i] = Shorten(column[i], after - words);
            after = Total(columns);
        }

        var action = cut == 0 ? "prose shortened" : $"{cut} item(s) left out";
        problems?.Add($"{slide.Kicker}: {action} to keep the slide within {words} words ({before} -> {after}).");
        var summary = columns.SelectMany(c => c).OfType<DeckSummaryBlock>().FirstOrDefault();
        return slide with { Title = summary?.Headline.Text ?? slide.Title, Columns = columns };
    }

    private static DeckBlock Shorten(DeckBlock block, int excess)
    {
        // Trim supporting text first. Keep at least one word of each nonempty field.
        string Trim(string text)
        {
            if (excess == 0)
                return text;
            var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var keep = Math.Max(1, parts.Length - excess);
            if (keep >= parts.Length)
                return text;
            excess -= parts.Length - keep;
            return Abbreviate(parts, keep);
        }

        DeckText FitText(DeckText field) => field with { Text = Trim(field.Text) };
        return block switch
        {
            DeckSummaryBlock s => s with
            {
                Why = FitText(s.Why),
                Headline = FitText(s.Headline),
                Risk = s.Risk with { Reason = FitText(s.Risk.Reason) },
            },
            DeckQuestionBlock q => q with { Ask = Trim(q.Ask), Body = FitText(q.Body) },
            DeckPlanBlock plan => plan with { Steps = plan.Steps.Select(FitText).ToList() },
            DeckCardBlock card => card with { Body = FitText(card.Body), Title = Trim(card.Title) },
            _ => block,
        };
    }

    private static string Abbreviate(string[] parts, int keep) => string.Join(" ", parts, 0, keep) + "…";

    internal static bool IsShortened(string original, string displayed)
    {
        if (!displayed.EndsWith('…'))
            return false;
        var parts = original.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var keep = Count(displayed);
        return keep < parts.Length && Abbreviate(parts, keep) == displayed;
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
