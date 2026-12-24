using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>Where a line of "What it does" was read from: a changed line at the deck's head, or the pull request's own words.</summary>
public sealed record ReviewRunAboutSourceDto(string Label, string Url);

public sealed record ReviewRunAboutLineDto(string Text, ReviewRunAboutSourceDto Source);

/// <summary><c>GET /api/review-runs/{id}/about</c>: empty until the run has a deck. <c>Current</c>: the deck is of the head the run reviews now.</summary>
public sealed record ReviewRunAboutDto(string? HeadSha, bool Current, IReadOnlyList<ReviewRunAboutLineDto> Lines);

/// <summary>
/// GitHub #374: "What it does" on the run page, taken from the summary of a deck the run already has, so it costs no model call. Only a point a
/// reader can check is kept: one that names an identifier found in the change links to that line, one taken from the pull request's text links to
/// the pull request.
/// </summary>
public static partial class ReviewDeckAbout
{
    public const int MaxLines = 3;

    [GeneratedRegex(@"`([^`\r\n]{2,120})`")]
    private static partial Regex Names();

    public static IReadOnlyList<ReviewRunAboutLineDto> Lines(DeckStory story, DeckHunks hunks, ReviewSubject subject)
    {
        var points = story.Slides.SelectMany(s => s.Columns).SelectMany(c => c).OfType<DeckSummaryBlock>().FirstOrDefault()?.Points ?? [];
        var kinds = hunks.Files.GroupBy(f => f.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Kind, StringComparer.Ordinal);
        // The code itself before its tests and docs, and what was added before what was there.
        var lines = hunks.Hunks.SelectMany(h => h.Lines.Where(l => l.New is not null).Select(l => (h.Path, Line: l)))
            .OrderBy(l => kinds.GetValueOrDefault(l.Path) == "production" ? 0 : 1).ThenBy(l => l.Line.Kind == "add" ? 0 : 1).ToList();
        return points.Select(p => SourceOf(p) is { } source ? new ReviewRunAboutLineDto(p.Text, source) : null)
            .OfType<ReviewRunAboutLineDto>().Take(MaxLines).ToList();

        ReviewRunAboutSourceDto? SourceOf(DeckText point)
        {
            foreach (var name in Names().Matches(point.Text).Select(m => m.Groups[1].Value.Trim()))
            {
                var (path, line) = lines.FirstOrDefault(l => l.Line.Text.Contains(name, StringComparison.Ordinal));
                if (path is not null && ReviewEffectiveConfig.FileLink(subject.Host, subject.Repo, story.Pr.HeadSha, path) is { } file)
                    return new($"{path[(path.LastIndexOf('/') + 1)..]}:{line.New}", $"{file}#L{line.New}");
            }

            return point.Label == "documented" && subject.Url is { Length: > 0 } url ? new("the pull request", url) : null;
        }
    }
}

public sealed partial class ReviewDeckService
{
    /// <summary>What the change does, from the newest deck of this run (one of its current head first); no model call.</summary>
    public async Task<ReviewRunAboutDto> AboutAsync(Guid runId, CancellationToken ct)
    {
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        var head = HeadOf(run);
        bool Current(string sha) => string.Equals(sha, head, StringComparison.OrdinalIgnoreCase);
        var newest = (await decks.ListAsync(runId, run.Subject.Repo, run.Subject.PrNumber, ct))
            .Where(d => d.RunId == runId && ReviewDeckKinds.IsPerPr(d.Kind))
            .OrderByDescending(d => Current(d.HeadSha)).ThenByDescending(d => d.CreatedAt).FirstOrDefault();
        if (newest is null || await decks.FindAsync(newest.Id, ct) is not { } deck)
            return new(null, false, []);
        try
        {
            return JsonSerializer.Deserialize<DeckStory>(deck.StoryJson, ReviewWalk.Json) is { } story
                && JsonSerializer.Deserialize<DeckHunks>(deck.HunksJson, ReviewWalk.Json) is { } hunks
                ? new(deck.HeadSha, Current(deck.HeadSha), ReviewDeckAbout.Lines(story, hunks, run.Subject))
                : new(null, false, []);
        }
        catch (JsonException)
        {
            return new(null, false, []);
        }
    }
}
