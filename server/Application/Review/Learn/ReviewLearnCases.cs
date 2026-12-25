using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>
/// GitHub #192: what a learn case is built from: one classified learn signal (#190) on one finding of a reviewed PR, with the
/// iteration's base and head the finding was raised at.
/// </summary>
public sealed record ReviewLearnCaseInput(ReviewHost Host, string Repo, int? PrNumber, string? BaseSha, string? HeadSha, Guid RunId, string FindingKey,
    string File, int? Line, ReviewSeverity Severity, string Title, string? Suggestion, string Body, ReviewReplyIntent Outcome, bool Standing,
    string? Instruction);

/// <summary>
/// GitHub #192: eval cases from learn signals, one case per PR (<c>Review:Learn:Eval:CaseSuite</c>), created or updated as its signals are
/// read. The classification decides the expectations, not only the finding's status (<see cref="ReviewEvals.FromRun"/>):
/// <list type="bullet">
/// <item>wrong direction: a must-find on the problem (its file, a line window, its severity) naming the expected direction (the
/// person's instruction), plus a must-not-suggest on the rejected suggestion;</item>
/// <item>false positive or by design (with or without a standing instruction): a must-not-post on the finding;</item>
/// <item>a standing instruction: a must-find on this PR's finding (the historical case it was given on) with the instruction as its
/// direction;</item>
/// <item>fixed, will fix or accepted: a must-find; a question or other: nothing.</item>
/// </list>
/// Each expectation carries its <c>source</c> (the run and finding), so a later signal on the same finding (a person's correction)
/// replaces it. Pure: reads and writes no files.
/// </summary>
public static class ReviewLearnCases
{
    /// <summary>The longest rejected suggestion a must-not-suggest keeps (its first line).</summary>
    public const int MaxRejectedChars = 160;

    /// <summary>
    /// The case name of a PR: <c>&lt;repo name, 14&gt;-&lt;number&gt;-&lt;hash6 of host and repo&gt;</c> (a local review: the head's first 8),
    /// short enough for an A/B suite name beside it.
    /// </summary>
    public static string CaseName(ReviewHost host, string repo, int? prNumber, string? headSha)
    {
        var name = repo.Contains('/') ? repo[(repo.LastIndexOf('/') + 1)..] : repo;
        var slug = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        slug = slug.Length == 0 ? "repo" : slug[..Math.Min(14, slug.Length)].Trim('-');
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{host}|{repo.Trim().ToLowerInvariant()}")))[..6];
        var head = string.IsNullOrWhiteSpace(headSha) ? "local" : headSha.Trim();
        var id = prNumber is { } n ? n.ToString(CultureInfo.InvariantCulture) : head[..Math.Min(8, head.Length)];
        return $"{slug}-{id}-{hash}";
    }

    /// <summary>The expectations' source for one finding of one run (<c>run 1a2b3c4d F1</c>).</summary>
    public static string Source(Guid runId, string findingKey) => $"run {runId.ToString("N")[..8]} {findingKey}";

    /// <summary>The rejected text a must-not-suggest looks for: the suggestion's first non-empty line, capped; null without a suggestion.</summary>
    public static string? RejectedText(string? suggestion)
    {
        var line = (suggestion ?? "").ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim().TrimStart('-', '*', '>', ' ').Trim())
            .FirstOrDefault(l => l.Length > 0 && !l.StartsWith("```", StringComparison.Ordinal));
        return line is null ? null : line.Length <= MaxRejectedChars ? line : line[..MaxRejectedChars].TrimEnd();
    }

    /// <summary>
    /// <paramref name="existing"/> (or a new case for the input's PR) with the input's finding's expectations replaced by what its
    /// classification gives; <paramref name="problem"/> says why a part was left out (no file to anchor on, no suggestion to reject).
    /// </summary>
    public static ReviewEvalCase Update(ReviewEvalCase? existing, ReviewLearnCaseInput input, out string? problem)
    {
        problem = null;
        var c = existing ?? new ReviewEvalCase();
        (c.Host, c.Repo, c.PrNumber) = (input.Host, input.Repo, input.PrNumber);
        // A local review is pinned at its reviewed base and head. GitHub #212: a PR case is pinned too, at the base and head its first
        // signal's finding was raised at, so it keeps its meaning after the author pushes; later signals (raised at a later head, or
        // read after a fix landed) leave an existing pin alone.
        if (input.PrNumber is null || string.IsNullOrWhiteSpace(c.HeadSha))
            (c.BaseSha, c.HeadSha) = (Blank(input.BaseSha), Blank(input.HeadSha));
        var source = Source(input.RunId, input.FindingKey);
        c.Expect.MustFind.RemoveAll(e => e.Source == source);
        c.Expect.MustNotPost.RemoveAll(e => e.Source == source);
        c.Expect.MustNotSuggest.RemoveAll(e => e.Source == source);
        if (input.File.Length == 0)
        {
            problem = $"{input.FindingKey} has no file, so no expectation can anchor on it.";
            return c;
        }

        List<int> Window(int width) => input.Line is { } line ? [Math.Max(1, line - width), line + width] : [];
        var instruction = string.IsNullOrWhiteSpace(input.Instruction) ? null : input.Instruction.Trim();
        ReviewEvalFindingExpectation MustFind(string? direction) => new()
        {
            File = input.File, Lines = Window(ReviewEvals.ImportLineWindow), MinSeverity = input.Severity.ToString().ToLowerInvariant(), Posted = true,
            Direction = direction, Source = source,
        };

        switch (input.Outcome)
        {
            case ReviewReplyIntent.WrongDirection:
                c.Expect.MustFind.Add(MustFind(instruction));
                if (RejectedText(input.Suggestion) is { } rejected)
                    c.Expect.MustNotSuggest.Add(new ReviewEvalSuggestionExpectation
                        { File = input.File, Lines = Window(ReviewEvals.ImportLineWindow), Text = rejected, Source = source });
                else
                    problem = $"{input.FindingKey} has no suggestion, so the rejected direction is not a must-not-suggest.";
                break;
            case ReviewReplyIntent.FalsePositive or ReviewReplyIntent.ByDesign:
                c.Expect.MustNotPost.Add(new ReviewEvalFindingExpectation { File = input.File, Lines = Window(1), Posted = true, Source = source });
                break;
            case ReviewReplyIntent.StandingInstruction:
            // Each says the finding was right, whether or not its fix is done (GitHub #382).
            case ReviewReplyIntent.FixedOrWillFix or ReviewReplyIntent.Fixed or ReviewReplyIntent.FixClaimed or ReviewReplyIntent.PartlyFixed or ReviewReplyIntent.WillFix
                or ReviewReplyIntent.Requested or ReviewReplyIntent.Accepted or ReviewReplyIntent.Deferred:
                c.Expect.MustFind.Add(MustFind(input.Outcome == ReviewReplyIntent.StandingInstruction || input.Standing ? instruction : null));
                break;
            default:
                problem = $"{input.FindingKey}'s reply ({input.Outcome}) gives no expectation.";
                break;
        }

        return c;
    }

    /// <summary>The comment the case file starts with: where it came from and that it is updated from signals.</summary>
    public static string Header(ReviewLearnCaseInput input) =>
        $"# Learn case (GitHub #192) for {input.Repo}{(input.PrNumber is { } n ? $"#{n}" : "")}, reviewed at base {Short(input.BaseSha)} head {Short(input.HeadSha)}.\n"
        + "# Created and updated from learn signals (classified replies); each expectation's source names the run and finding.\n";

    private static string? Blank(string? sha) => string.IsNullOrWhiteSpace(sha) ? null : sha.Trim();

    private static string Short(string? sha) => string.IsNullOrWhiteSpace(sha) ? "?" : sha.Length > 12 ? sha[..12] : sha;
}
