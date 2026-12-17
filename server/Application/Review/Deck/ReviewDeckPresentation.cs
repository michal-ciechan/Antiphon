using System.Text.Json;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>One read-only projection for the viewer, slide picker and offline download.</summary>
internal sealed record ReviewDeckPresentation(DeckEvidenceCompatibility Evidence, JsonElement Story)
{
    internal const string Warning = "Review evidence unverified. Open a new deck for current findings.";

    internal static ReviewDeckPresentation Read(ReviewDeck deck, string? currentKey)
    {
        var story = DeckStory.Read(deck.StoryJson);
        var evidence = ReviewDeckEvidence.Compatibility(story, currentKey);
        if (evidence == DeckEvidenceCompatibility.Compatible)
            return new(evidence, JsonSerializer.Deserialize<JsonElement>(deck.StoryJson));

        // Never persist this view. Keep the text, layout and file references available in history.
        if (story is not { Pr: not null, Slides: not null })
            return new(evidence, JsonSerializer.SerializeToElement(new { warning = Warning }));
        var history = story with
        {
            FindingEvidence = null,
            Pr = HistoricalPr(story.Pr),
            Prs = story.Prs?.Select(HistoricalPr).ToList(),
            Slides = story.Slides.Select(HistoricalSlide).ToList(),
        };
        return new(evidence, JsonSerializer.SerializeToElement(history, ReviewWalk.Json));
    }

    // A version has no evidence of its own. Match the displayed blocks, since the story can
    // store shared diff coverage once while the version keeps its own coverage.
    internal ReviewDeckSlideVersion Version(ReviewDeckSlideVersion version)
    {
        if (Evidence == DeckEvidenceCompatibility.Compatible && Story.TryGetProperty("slides", out var slides)
            && version.Slide >= 0 && version.Slide < slides.GetArrayLength()
            && slides[version.Slide].TryGetProperty("columns", out var current)
            && version.Content.TryGetProperty("columns", out var saved) && JsonElement.DeepEquals(current, saved))
            return version;
        var slide = version.Content.Deserialize<DeckSlide>(ReviewWalk.Json);
        return slide is null ? version : version with { Content = JsonSerializer.SerializeToElement(HistoricalSlide(slide), ReviewWalk.Json) };
    }

    private static DeckPr HistoricalPr(DeckPr pr) => pr with
    {
        Chips = [new(Warning, "warn"), .. (pr.Chips ?? []).Where(c => !c.Label.EndsWith("verified findings", StringComparison.Ordinal)
            && !c.Label.EndsWith(" risk", StringComparison.Ordinal))],
    };

    private static DeckSlide HistoricalSlide(DeckSlide slide) => slide with
    {
        Columns = slide.Columns.Select(column => column.Select(block => HistoricalBlock(slide.Kicker, block)).ToList()).ToList(),
    };

    private static DeckBlock HistoricalBlock(string kicker, DeckBlock block) => block switch
    {
        // The client derives the "verified finding" badge from Source, independently of Body.Label.
        DeckQuestionBlock { Source: "finding" } q => new DeckCardBlock("Unverified finding",
            new(string.Join(" ", q.Body.Text, q.Ask, string.Join(", ", q.Refs.Select(r => $"{r.Path}:{r.Line}"))).Trim(), "missing")),
        // A summary requires a concrete risk level. A card can show its prose without making that claim.
        DeckSummaryBlock s => new DeckCardBlock(s.Headline.Text,
            new(string.Join(" ", s.Points.Select(p => p.Text).Prepend(s.Why.Text)), "inferred")),
        DeckPrsBlock prs => prs with { Rows = prs.Rows.Select(row => row with { Risk = "unknown" }).ToList() },
        DeckCardBlock { Body.Label: "verified" } card when kicker == ReviewDeckFinding.ClaimKicker =>
            card with { Body = card.Body with { Label = "documented" } },
        DeckCardBlock { Title: "Why this file first" or "No open questions" } card =>
            card with { Body = card.Body with { Label = "missing" } },
        _ => block,
    };
}
