using System.Globalization;
using System.Text;
using Antiphon.Server.Application.Review.Abf;

namespace Antiphon.Server.Application.Review;

/// <summary>One finding that needs a proxy host, as the model is asked about it (GitHub #93).</summary>
public sealed record ReviewProxyAsk(string Key, string Severity, string Title, string File, int? Line, string Body);

/// <summary>A candidate host line offered to the model: its option id, file, line and text.</summary>
public sealed record ReviewProxyCandidate(string Id, string Path, int Line, string Text);

/// <summary>
/// GitHub #93 (<c>ProxyAnchorPicker: model</c>): the rules pick an innocent line, but a reader sees the connection best on a related
/// one: the call site of the out-of-diff code, the config key that feeds it, the test that covers it. One cheap-tier completion per
/// publish asks, for every proxied finding, a <c>choice</c> question whose options are its candidate lines: its own file first, then
/// (with <c>any-file</c>) the same folder, then any changed file, without lines already hosting a thread, capped. An answer is used
/// only when its line is one of that finding's candidates, still free, and its probability (the option's probability, held to the
/// stated confidence) is at least <see cref="PickAt"/>; anything else falls back to the rules for that finding.
/// </summary>
public static class ReviewProxyModelPicker
{
    /// <summary>The marker that names the request in prompts, scripted tests and traces.</summary>
    public const string Marker = "Proxy thread line pick";

    public const string RequestId = "proxy-line-pick";

    /// <summary>An answer below this probability falls back to the rules.</summary>
    public const double PickAt = 0.5;

    /// <summary>Candidate lines per finding.</summary>
    public const int MaxCandidates = 40;

    /// <summary>Characters of a finding's body the model sees.</summary>
    public const int MaxExcerpt = 400;

    /// <summary>The question name for the <paramref name="index"/>-th (0-based) proxied finding: <c>host_f1</c>.</summary>
    public static string Question(int index) => $"host_f{index + 1}";

    /// <summary>
    /// The candidate lines for one finding, in the rules' file order, without <paramref name="taken"/> lines, at most
    /// <see cref="MaxCandidates"/>. Ids come from <paramref name="ids"/>, shared across the publish so a line keeps one id.
    /// </summary>
    public static IReadOnlyList<ReviewProxyCandidate> Candidates(IReadOnlyDictionary<string, IReadOnlyList<(int Line, string Text)>> right,
        string findingFile, string mode, IReadOnlySet<(string Path, int Line)> taken, Dictionary<(string Path, int Line), string> ids)
    {
        mode = (mode ?? ReviewProxyAnchor.SameFile).Trim().ToLowerInvariant();
        if (mode == ReviewProxyAnchor.Off)
            return [];
        var files = new List<(string Path, IReadOnlyList<(int Line, string Text)> Lines)>();
        if (right.TryGetValue(findingFile, out var own))
            files.Add((findingFile, own));
        if (mode == ReviewProxyAnchor.AnyFile)
            files.AddRange(ReviewProxyAnchor.OtherFiles(right, findingFile));

        var result = new List<ReviewProxyCandidate>();
        foreach (var (path, lines) in files)
        {
            foreach (var (line, text) in lines)
            {
                if (taken.Contains((path, line)))
                    continue;
                if (!ids.TryGetValue((path, line), out var id))
                    ids[(path, line)] = id = $"l{ids.Count + 1}";
                result.Add(new ReviewProxyCandidate(id, path, line, text));
                if (result.Count == MaxCandidates)
                    return result;
            }
        }

        return result;
    }

    /// <summary>The questions the answer is read against: one <c>choice</c> per finding, its candidates as the options.</summary>
    public static IReadOnlyList<AbfQuestion> Questions(IReadOnlyList<(ReviewProxyAsk Ask, IReadOnlyList<ReviewProxyCandidate> Candidates)> asks) =>
        asks.Select((a, i) => new AbfQuestion(Question(i), "choice", $"The line for {a.Ask.Key}",
            a.Candidates.Select(c => new AbfOption(c.Id, $"{c.Path}:{c.Line}")).ToList())).ToList();

    /// <summary>The instructions of the one completion.</summary>
    public static string Instructions(IReadOnlyList<(ReviewProxyAsk Ask, IReadOnlyList<ReviewProxyCandidate> Candidates)> asks) => $"""
        {Marker}. Each finding below is about a line outside this pull request's diff. GitHub only takes review comments on diff lines,
        so its thread will sit on one of its candidate lines, under a note naming the real location. For each finding pick the candidate
        line where a reader would best see the connection: for example the call site of the out-of-diff code, the config key that feeds
        it, or the test that covers it. Avoid a line a reader would take for the subject of a different change.
        Answer with one ABF decision-response/1.0 document for request {RequestId}, with one choice answer per question:
        {string.Join(", ", asks.Select((a, i) => $"{Question(i)} ({a.Ask.Key})"))}.
        Each answer gives value: the id of the chosen line (for example l7), confidence: from 0 to 1, a reason: field of a few words
        saying why a reader sees the connection on that line, and one row per line you weighed, "<id> <probability>", summing to 1.
        Use only that finding's candidate ids. To decline a finding, give its answer refused: true.

        Reply with exactly one ABF document of this shape, not inside a code fence. Structural lines start at column 0.

        @abf 1 decision-response/1.0
        === response {RequestId}
        === answer {Question(0)}
        value: <line id>
        confidence: <0 to 1>
        reason: <why this line>
        <line id> <probability>
        <other line id> <probability>
        === end
        """;

    /// <summary>The input: every finding with an excerpt, then its candidate lines by id.</summary>
    public static string Input(IReadOnlyList<(ReviewProxyAsk Ask, IReadOnlyList<ReviewProxyCandidate> Candidates)> asks)
    {
        var text = new StringBuilder();
        for (var i = 0; i < asks.Count; i++)
        {
            var (ask, candidates) = asks[i];
            var excerpt = ask.Body.Length > MaxExcerpt ? ask.Body[..MaxExcerpt].TrimEnd() + "..." : ask.Body;
            text.Append(Question(i)).Append(": ").Append(ask.Key).Append(" [").Append(ask.Severity).Append("] ").Append(ask.Title).Append('\n')
                .Append("About ").Append(ask.File).Append(ask.Line is { } line ? ":" + line.ToString(CultureInfo.InvariantCulture) : "")
                .Append(" (outside the diff)\n").Append(excerpt.Trim()).Append("\nCandidate lines:\n");
            foreach (var c in candidates)
                text.Append(c.Id).Append(' ').Append(c.Path).Append(':').Append(c.Line.ToString(CultureInfo.InvariantCulture)).Append(" | ")
                    .Append(c.Text.Length > 160 ? c.Text[..160] : c.Text).Append('\n');
            text.Append('\n');
        }

        return text.ToString().TrimEnd() + "\n";
    }

    /// <summary>
    /// The usable picks, by finding index: the chosen candidate, its probability and the model's reason. An unusable document, a
    /// refused or unknown answer, or one below <see cref="PickAt"/> is no pick for that finding.
    /// </summary>
    public static IReadOnlyDictionary<int, (ReviewProxyCandidate Line, double Probability, string? Reason)> Read(string? text,
        IReadOnlyList<(ReviewProxyAsk Ask, IReadOnlyList<ReviewProxyCandidate> Candidates)> asks)
    {
        var picks = new Dictionary<int, (ReviewProxyCandidate, double, string?)>();
        if (asks.Count == 0 || string.IsNullOrWhiteSpace(text))
            return picks;
        var parsed = AbfParser.ParseDecisionResponse(text, new DecisionRequestDocument
        {
            RequestId = RequestId, State = "", Questions = Questions(asks),
        }, allowAnswerContinuation: true);
        if (parsed.Value is null)
            return picks;
        for (var i = 0; i < asks.Count; i++)
        {
            if (parsed.Value.Answer(Question(i)) is not { Refused: false, Value: { } value } answer)
                continue;
            if (asks[i].Candidates.FirstOrDefault(c => c.Id == value) is not { } chosen)
                continue;
            var probability = answer.Probabilities?.GetValueOrDefault(value) ?? answer.Confidence ?? 0;
            if (answer.Confidence is { } confidence)
                probability = Math.Min(probability, confidence);
            if (probability >= PickAt)
                picks[i] = (chosen, Math.Round(probability, 3), answer.Reason);
        }

        return picks;
    }
}
