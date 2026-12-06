using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// A Prompt node's optional <c>context</c> (GH-63): run facts the model is given beside its named inputs, from a
/// closed server-side list. <c>diff</c> is the iteration's pinned base-to-head diff from the walk's cache, capped at
/// <see cref="ReviewCategorisation.MaxDiffChars"/>; <c>findings</c> is the severity, path and title of each kept
/// finding that clears this round's bar, in the order Publish places them, capped at 8,000 characters.
/// </summary>
internal static class ReviewPromptContext
{
    public const string Diff = "diff";
    public const string Findings = "findings";
    public const int MaxFindingChars = 8_000;

    /// <summary>The only context keys a Prompt may declare.</summary>
    public static readonly IReadOnlyList<string> Keys = [Diff, Findings];

    /// <summary>One <c>context.&lt;key&gt;</c> block per declared key, in declared order.</summary>
    public static async Task<IReadOnlyList<CompletionInput>> BuildAsync(
        ReviewWalk walk, ReviewNodeExecution consumer, IReadOnlyList<string> keys, CancellationToken ct)
    {
        if (keys.Any(key => !Keys.Contains(key, StringComparer.Ordinal)) || keys.Distinct(StringComparer.Ordinal).Count() != keys.Count)
            throw new ArgumentException("Prompt context names an unsupported or repeated key.", nameof(keys));

        var blocks = new List<CompletionInput>(keys.Count);
        foreach (var key in keys)
        {
            var body = key == Diff ? await DiffAsync(walk, ct) : FindingsBody(walk, consumer);
            blocks.Add(new CompletionInput($"context.{key}", body));
        }
        return blocks;
    }

    private static async Task<string> DiffAsync(ReviewWalk walk, CancellationToken ct)
    {
        string? diff;
        try
        {
            diff = await walk.DiffAsync(walk.WholeRange, ct);
        }
        catch (CodeHostException)
        {
            diff = null;
        }
        return diff is null ? ReviewPromptInputs.Unavailable : CapLines(diff, ReviewCategorisation.MaxDiffChars);
    }

    /// <summary>Kept candidates placed by the round's bar and nit budget as Publish places them; below-bar ones are left out.</summary>
    private static string FindingsBody(ReviewWalk walk, ReviewNodeExecution consumer)
    {
        var resolver = new ReviewInputResolver(walk, consumer);
        var collate = ReviewInputResolver.Read<CollateOutput>(resolver.LatestOf(ReviewWorkflowSteps.CollateFindings));
        if (collate?.Candidates is not { } candidates || candidates.Any(c => c is null))
            return ReviewPromptInputs.Unavailable;

        var verify = ReviewInputResolver.Read<VerifyOutput>(resolver.LatestOf("VerifyFindings"));
        var kept = (verify?.Kept ?? candidates.Select(c => c.Cid).ToList()).ToHashSet(StringComparer.Ordinal);
        var policy = walk.Policy;
        var bar = ReviewRoundsPolicy.BarFor(policy, walk.Run.Round);
        var nits = 0;
        var records = new List<object>();
        foreach (var candidate in candidates.Where(c => kept.Contains(c.Cid)))
        {
            var bypass = ReviewRoundsPolicy.IsBypass(candidate.Flags ?? [], policy);
            var (score, _) = ReviewRoundsPolicy.PlacementScore(bar, candidate.Confidence, verify?.Assessments?.GetValueOrDefault(candidate.Cid)?.Facts);
            if (ReviewRoundsPolicy.Place(candidate.Severity, score, bypass, candidate.InDiff, bar, ref nits) != ReviewPlacement.BelowBar)
                records.Add(new { candidate.Severity, Path = candidate.File, candidate.Title });
        }
        return ReviewPromptInputs.RenderBody(records, MaxFindingChars);
    }

    /// <summary>Cuts at a line boundary inside <paramref name="limit"/>, never inside a surrogate pair, and marks the cut.</summary>
    internal static string CapLines(string text, int limit)
    {
        if (text.Length <= limit)
            return text;

        var cut = limit - ReviewPromptInputs.Truncated.Length - 1;
        var line = text.LastIndexOf('\n', cut - 1);
        cut = line > 0 ? line : cut;
        if (char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return $"{text[..cut]}\n{ReviewPromptInputs.Truncated}";
    }
}
