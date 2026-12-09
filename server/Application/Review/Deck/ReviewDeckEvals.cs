using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #220: one named deck-prompt variant (the named-variant idea of GitHub #165): a stack of layer bundles, later winning, plus
/// optional instance files. The eval resolves them; it does not launch a review.
/// </summary>
public sealed record ReviewDeckEvalVariant(string Name, IReadOnlyList<ReviewBundle> Bundles, IReadOnlyDictionary<string, string>? InstanceFiles = null)
{
    public ReviewDeckPrompt PromptFor(string kind = ReviewDeckKinds.Reviewer) => ReviewDeckPrompts.Resolve(kind, Bundles, InstanceFiles);
}

/// <summary>GitHub #220: one generated deck for a pinned case, with what it cost and the diff and PR body the metrics check it against.</summary>
public sealed record ReviewDeckEvalSample(DeckStory Story, decimal CostUsd, string? Diff, string? Body);

/// <summary>GitHub #220: the automatic metrics of one deck.</summary>
public sealed record ReviewDeckEvalMetrics(double WordsPerSlide, double VerbatimIdentifierShare, int UnresolvedReferences, int FactualErrors);

/// <summary>
/// GitHub #220: what a blind judge is shown. The decks are labelled only <see cref="LeftLabel"/> and <see cref="RightLabel"/> (<c>Deck 1</c>
/// and <c>Deck 2</c>); the variant names are not on it.
/// </summary>
public sealed record ReviewDeckJudgeView(string CaseName, string LeftLabel, string RightLabel, string LeftJson, string RightJson);

/// <summary>GitHub #220: a judge's pick (<c>Deck 1</c> or <c>Deck 2</c>) and why, with the call's cost when a model judged.</summary>
public sealed record ReviewDeckJudgeVote(string Choice, string Reason, decimal CostUsd = 0);

/// <summary>
/// GitHub #220: one variant's report over the pinned cases: the mean words per slide and verbatim-identifier share, the unresolved
/// references, the factual errors, the generation cost, and the pairwise win rate.
/// </summary>
public sealed record ReviewDeckEvalVariantReport(string Variant, double WordsPerSlide, double VerbatimIdentifierShare, int UnresolvedReferences,
    int FactualErrors, decimal CostUsd, int Wins, int Pairs, double WinRate);

/// <summary>GitHub #220: generates one deck for a case and a variant. Tests pass a fake; a run never calls a model from here.</summary>
public delegate Task<ReviewDeckEvalSample> ReviewDeckEvalGenerator(ReviewEvalCase evalCase, ReviewDeckEvalVariant variant, CancellationToken cancellationToken);

/// <summary>GitHub #220: a blind judge (a model or a person). It sees <see cref="ReviewDeckJudgeView"/> and nothing that names the variants.</summary>
public delegate Task<ReviewDeckJudgeVote> ReviewDeckJudge(ReviewDeckJudgeView view, CancellationToken cancellationToken);

/// <summary>
/// GitHub #220: deck-prompt evals. A case is a pinned pull request, the same YAML shape as a review eval case (GitHub #212), and it must
/// name <c>baseSha</c> and <c>headSha</c>. Metrics are counted from the deck, the diff and the PR body. A pairwise judge sees the two decks
/// in an order a hash of the seed and the case name chooses, without the variant names. When a model and a person both judge and they
/// disagree, the pair is a tie.
/// </summary>
public static partial class ReviewDeckEvals
{
    public const string DeckOne = "Deck 1";
    public const string DeckTwo = "Deck 2";

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "of", "to", "and", "or", "in", "on", "for", "with", "is", "are", "was", "were", "be", "by", "at", "from",
        "that", "this", "it", "as", "its", "only", "when", "not", "into", "than", "then", "your", "own", "there", "have", "has",
    };

    [GeneratedRegex(@"`([^`\r\n]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex Backticks();

    [GeneratedRegex(@"\b(?:[A-Za-z_][A-Za-z0-9]*_[A-Za-z0-9_]*|[A-Za-z][a-z0-9]*[A-Z][A-Za-z0-9]*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CodeLike();

    [GeneratedRegex(@"(?<path>(?:[A-Za-z0-9_.-]+/)*[A-Za-z0-9_.-]+\.[A-Za-z0-9]+):(?<line>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex PathLine();

    /// <summary>The suite's cases, each a pinned pull request (<c>baseSha</c> and <c>headSha</c> both set).</summary>
    public static IReadOnlyList<ReviewEvalCase> Load(string root, string suite)
    {
        var cases = ReviewEvals.Load(root, suite);
        foreach (var evalCase in cases)
        {
            if (string.IsNullOrWhiteSpace(evalCase.BaseSha) || string.IsNullOrWhiteSpace(evalCase.HeadSha))
                throw new ArgumentException($"Deck eval case '{suite}/{evalCase.Name}' needs a pinned baseSha and headSha.");
        }

        return cases;
    }

    /// <summary>Whether <paramref name="caseName"/> shows its first variant on the right. Stable for a seed; not <see cref="Random"/>.</summary>
    public static bool Swap(string caseName, int seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed.ToString(CultureInfo.InvariantCulture) + "\n" + caseName));
        return (hash[0] & 1) == 1;
    }

    /// <summary>Words per slide (the mean), the share of code identifiers found verbatim in the diff, unresolved file:line references and factual errors.</summary>
    public static ReviewDeckEvalMetrics Measure(DeckStory story, string? diff, string? body)
    {
        var slides = story.Slides ?? [];
        var words = slides.Count == 0 ? 0 : slides.Average(s => (double)SlideWords(s));
        var identifiers = Identifiers(story).Distinct(StringComparer.Ordinal).ToList();
        var share = identifiers.Count == 0 ? 1d : identifiers.Count(id => (diff ?? "").Contains(id, StringComparison.Ordinal)) / (double)identifiers.Count;
        var lines = NewLines(diff);
        var unresolved = new HashSet<(string Path, int Line)>();
        foreach (var reference in References(story))
        {
            if (!Resolves(lines, reference.Path, reference.Line))
                unresolved.Add((reference.Path, reference.Line));
        }

        var errors = 0;
        foreach (var claim in Claims(story))
        {
            if (claim.Label == "verified" && Unsupported(claim.Text, diff))
                errors++;
            else if (claim.Label == "documented" && Unsupported(claim.Text, body))
                errors++;
        }

        return new ReviewDeckEvalMetrics(words, share, unresolved.Count, errors);
    }

    /// <summary>
    /// Runs <paramref name="variants"/> over <paramref name="cases"/>. <paramref name="generate"/> produces each deck (no model is called
    /// here). <paramref name="modelJudge"/> and <paramref name="humanJudge"/>, either or both, pick blindly between the first two variants;
    /// a disagreement is a tie. The seed fixes the order.
    /// </summary>
    public static async Task<IReadOnlyList<ReviewDeckEvalVariantReport>> RunAsync(IReadOnlyList<ReviewEvalCase> cases,
        IReadOnlyList<ReviewDeckEvalVariant> variants, ReviewDeckEvalGenerator generate, ReviewDeckJudge? modelJudge, ReviewDeckJudge? humanJudge,
        int seed, CancellationToken ct)
    {
        var samples = new Dictionary<string, List<ReviewDeckEvalSample>>(StringComparer.Ordinal);
        foreach (var variant in variants)
            samples[variant.Name] = [];
        var wins = variants.ToDictionary(v => v.Name, _ => 0, StringComparer.Ordinal);
        var pairs = variants.ToDictionary(v => v.Name, _ => 0, StringComparer.Ordinal);

        foreach (var evalCase in cases)
        {
            foreach (var variant in variants)
                samples[variant.Name].Add(await generate(evalCase, variant, ct));

            if (variants.Count >= 2 && (modelJudge is not null || humanJudge is not null))
            {
                var leftVariant = variants[0];
                var rightVariant = variants[1];
                var swapped = Swap(evalCase.Name, seed);
                if (swapped)
                    (leftVariant, rightVariant) = (rightVariant, leftVariant);
                var left = samples[leftVariant.Name][^1];
                var right = samples[rightVariant.Name][^1];
                var view = new ReviewDeckJudgeView(evalCase.Name, DeckOne, DeckTwo, Json(left.Story), Json(right.Story));
                var picks = new List<string>();
                if (modelJudge is not null && Map(await modelJudge(view, ct), leftVariant.Name, rightVariant.Name) is { } model)
                    picks.Add(model);
                if (humanJudge is not null && Map(await humanJudge(view, ct), leftVariant.Name, rightVariant.Name) is { } human)
                    picks.Add(human);
                pairs[variants[0].Name]++;
                pairs[variants[1].Name]++;
                if (picks.Distinct(StringComparer.Ordinal).Count() == 1)
                    wins[picks[0]]++;
            }
        }

        return variants.Select(variant =>
        {
            var rows = samples[variant.Name];
            var metrics = rows.Select(s => Measure(s.Story, s.Diff, s.Body)).ToList();
            var n = Math.Max(1, metrics.Count);
            var pairCount = pairs[variant.Name];
            return new ReviewDeckEvalVariantReport(variant.Name,
                metrics.Count == 0 ? 0 : metrics.Sum(m => m.WordsPerSlide) / n,
                metrics.Count == 0 ? 0 : metrics.Sum(m => m.VerbatimIdentifierShare) / n,
                metrics.Sum(m => m.UnresolvedReferences), metrics.Sum(m => m.FactualErrors), rows.Sum(s => s.CostUsd),
                wins[variant.Name], pairCount, pairCount == 0 ? 0 : wins[variant.Name] / (double)pairCount);
        }).ToList();
    }

    private static string? Map(ReviewDeckJudgeVote vote, string left, string right) => vote.Choice switch
    {
        DeckOne => left,
        DeckTwo => right,
        _ => null,
    };

    private static string Json(DeckStory story) => JsonSerializer.Serialize(story, ReviewWalk.Json);

    private static int SlideWords(DeckSlide slide)
    {
        var count = Words(slide.Kicker) + Words(slide.Title);
        foreach (var block in slide.Columns.SelectMany(c => c))
            count += BlockWords(block);
        return count;
    }

    private static int BlockWords(DeckBlock block) => block switch
    {
        DeckSummaryBlock summary => Words(summary.Headline) + Words(summary.Why) + summary.Points.Sum(Words) + Words(summary.Risk.Reason),
        DeckFlowBlock flow => Words(flow.Title) + flow.Nodes.Sum(n => Words(n.Label)),
        DeckQuestionBlock question => Words(question.Body) + Words(question.Ask),
        DeckPlanBlock plan => plan.Steps.Sum(Words),
        DeckCardBlock card => Words(card.Title) + Words(card.Body),
        _ => 0,
    };

    private static int Words(DeckText? text) => Words(text?.Text);

    private static int Words(string? text) =>
        string.IsNullOrWhiteSpace(text) ? 0 : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static IEnumerable<string> Identifiers(DeckStory story)
    {
        foreach (var prose in Prose(story))
        {
            foreach (Match match in Backticks().Matches(prose))
            {
                var token = match.Groups[1].Value.Trim();
                if (token.Length > 0)
                    yield return token;
            }

            foreach (Match match in CodeLike().Matches(prose))
                yield return match.Value;
        }

        foreach (var node in story.Slides.SelectMany(s => s.Columns.SelectMany(c => c)).OfType<DeckFlowBlock>().SelectMany(f => f.Nodes))
        {
            if (!string.IsNullOrWhiteSpace(node.Symbol))
                yield return node.Symbol;
        }
    }

    private static IEnumerable<(string Path, int Line)> References(DeckStory story)
    {
        foreach (var reference in story.Slides.SelectMany(s => s.Columns.SelectMany(c => c)).SelectMany(ReferencesOf))
            yield return reference;
        foreach (var prose in Prose(story))
        {
            foreach (Match match in PathLine().Matches(prose))
            {
                if (int.TryParse(match.Groups["line"].Value, out var line))
                    yield return (match.Groups["path"].Value, line);
            }
        }
    }

    private static IEnumerable<(string Path, int Line)> ReferencesOf(DeckBlock block)
    {
        switch (block)
        {
            case DeckQuestionBlock question:
                foreach (var reference in question.Refs)
                    yield return (reference.Path, reference.Line);
                break;
            case DeckFlowBlock flow:
                foreach (var node in flow.Nodes)
                {
                    if (node.Ref is { } reference)
                        yield return (reference.Path, reference.Line);
                }

                break;
        }
    }

    private static IEnumerable<string> Prose(DeckStory story)
    {
        foreach (var slide in story.Slides)
        {
            yield return slide.Kicker;
            yield return slide.Title;
            foreach (var block in slide.Columns.SelectMany(c => c))
            {
                switch (block)
                {
                    case DeckSummaryBlock summary:
                        yield return summary.Headline.Text;
                        yield return summary.Why.Text;
                        foreach (var point in summary.Points)
                            yield return point.Text;
                        yield return summary.Risk.Reason.Text;
                        break;
                    case DeckFlowBlock flow:
                        yield return flow.Title;
                        foreach (var node in flow.Nodes)
                            yield return node.Label;
                        break;
                    case DeckQuestionBlock question:
                        yield return question.Body.Text;
                        yield return question.Ask;
                        break;
                    case DeckPlanBlock plan:
                        foreach (var step in plan.Steps)
                            yield return step.Text;
                        break;
                    case DeckCardBlock card:
                        yield return card.Title;
                        yield return card.Body.Text;
                        break;
                }
            }
        }
    }

    private static IEnumerable<DeckText> Claims(DeckStory story)
    {
        foreach (var block in story.Slides.SelectMany(s => s.Columns.SelectMany(c => c)))
        {
            switch (block)
            {
                case DeckSummaryBlock summary:
                    yield return summary.Headline;
                    yield return summary.Why;
                    foreach (var point in summary.Points)
                        yield return point;
                    yield return summary.Risk.Reason;
                    break;
                case DeckQuestionBlock question:
                    yield return question.Body;
                    break;
                case DeckPlanBlock plan:
                    foreach (var step in plan.Steps)
                        yield return step;
                    break;
                case DeckCardBlock card:
                    yield return card.Body;
                    break;
                case DeckHunkBlock hunk when hunk.Note is not null:
                    yield return hunk.Note;
                    break;
            }
        }
    }

    private static bool Unsupported(string text, string? evidence)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => new string(word.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant())
            .Where(word => word.Length >= 5 && !StopWords.Contains(word))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (words.Count == 0)
            return false;
        var haystack = (evidence ?? "").ToLowerInvariant();
        return words.All(word => !haystack.Contains(word, StringComparison.Ordinal));
    }

    private static bool Resolves(Dictionary<string, HashSet<int>> lines, string path, int line) =>
        line >= 1 && lines.TryGetValue(path, out var known) && known.Contains(line);

    /// <summary>New-side line numbers of a unified diff, by the path on the <c>+++</c> line.</summary>
    internal static Dictionary<string, HashSet<int>> NewLines(string? diff)
    {
        var map = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(diff))
            return map;
        string? path = null;
        var next = 0;
        var inHunk = false;
        foreach (var raw in diff.ReplaceLineEndings("\n").Split('\n'))
        {
            if (raw.StartsWith("+++ b/", StringComparison.Ordinal))
            {
                path = raw[6..];
                if (!map.ContainsKey(path))
                    map[path] = [];
                inHunk = false;
                continue;
            }

            if (raw.StartsWith("+++ ", StringComparison.Ordinal) || raw.StartsWith("diff ", StringComparison.Ordinal))
            {
                if (raw.StartsWith("+++ ", StringComparison.Ordinal))
                    path = null;
                inHunk = false;
                continue;
            }

            if (raw.StartsWith("@@", StringComparison.Ordinal))
            {
                inHunk = false;
                var plus = raw.IndexOf('+');
                if (plus < 0 || path is null)
                    continue;
                var rest = raw[(plus + 1)..];
                var end = rest.IndexOf(' ');
                if (end >= 0)
                    rest = rest[..end];
                var comma = rest.IndexOf(',');
                if (int.TryParse(comma >= 0 ? rest[..comma] : rest, out var start))
                {
                    next = start;
                    inHunk = true;
                }

                continue;
            }

            if (!inHunk || path is null || raw.StartsWith('\\'))
                continue;
            if (raw.StartsWith('+') || raw.StartsWith(' '))
            {
                map[path].Add(next);
                next++;
            }
        }

        return map;
    }
}
