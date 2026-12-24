using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>One of the author's commits a verdict relies on.</summary>
public sealed record FixEvidenceCommit(string Sha, string Subject, bool Merge);

/// <summary>
/// A hunk shown as evidence. <see cref="Tag"/> says why: <c>anchor</c> (it has the flagged line), <c>original</c> (near where
/// the finding was raised), <c>file</c> (elsewhere in the finding's file), <c>related</c> (its test file or a file its body names)
/// or, GitHub #326, <c>moved</c> (another file whose added lines carry the flagged line or the code it was in, when that is gone).
/// </summary>
public sealed record FixEvidenceHunk(string Commit, string Path, string Tag, string Text);

/// <summary>
/// Where the finding's anchor is at the head: <c>same-line</c>, <c>moved</c> (found on another line), <c>reformatted</c> (only its
/// spacing changed), <c>gone</c> (edited or removed), <c>file-deleted</c>, or <c>unknown</c> (the host reads no files).
/// </summary>
public sealed record FixAnchorLocation(string State, int? Line);

/// <summary>What a verdict was judged from.</summary>
public sealed record FixEvidence(IReadOnlyList<FixEvidenceCommit> Commits, IReadOnlyList<FixEvidenceHunk> Hunks, FixAnchorLocation Anchor,
    IReadOnlyList<string> RelatedFiles, IReadOnlyList<string> Replies, bool Truncated)
{
    /// <summary>
    /// GitHub #326: the hunks <c>FixVerify:EvidenceChars</c> left out, best first (<c>src/A.cs (file, 1840 chars)</c>), so "below the bar
    /// because the evidence was cut" shows on the node; null when every hunk fitted.
    /// </summary>
    public IReadOnlyList<string>? Dropped { get; init; }

    /// <summary>GitHub #326: the evidence budget these hunks were packed into, in characters; 0 in outputs stored before it.</summary>
    public int Budget { get; init; }

    /// <summary>GitHub #326: numbered lines of the head file around the flagged line's current position; null when it was not found.</summary>
    public string? HeadExcerpt { get; init; }

    /// <summary>
    /// GitHub #326: where the author's change adds the flagged line again (<c>path:line</c>) when it is gone from the finding's file, as
    /// when a class is split into new files; null otherwise.
    /// </summary>
    public string? MovedTo { get; init; }

    /// <summary>GitHub #326: the PR description at the head, for a finding about it; null otherwise.</summary>
    public string? Description { get; init; }
}

/// <summary>
/// One finding's fix verdict (GitHub #115): <c>fixed</c>, <c>partly</c>, <c>not-fixed</c>, <c>outdated</c>, <c>unverified</c>
/// (below the threshold after escalation, or no answer), <c>untouched</c> (the author changed none of its files; no model call) or
/// <c>exempted</c> (GitHub #386: the commit claimed as the fix only changes the rule's configuration, <see cref="Citation"/>; no model call).
/// <see cref="Commit"/> and <see cref="Citation"/> (<c>path:line</c>) back a fixed, partly or not-fixed verdict.
/// </summary>
public sealed record FixVerdict(string Key, string Verdict, double? Confidence, string? Provider, string? Model, bool Escalated, string? Commit,
    string? Citation, string? Note, FixEvidence? Evidence)
{
    /// <summary>A verdict the check acted on: the finding's status or thread changed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Decisive => Verdict is FixVerifyVerdicts.Fixed or FixVerifyVerdicts.Partly or FixVerifyVerdicts.Outdated;

    /// <summary>GitHub #66: for an unverified answer, the verdict it leaned to (fixed, partly, not-fixed or outdated); null otherwise.</summary>
    public string? Leaning { get; init; }

    /// <summary>A reply claim left the original agreement in place. The summary must not label it open.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RetainedStatus { get; init; }

    /// <summary>GitHub #384: what a person's reply says is left of a finding this verdict calls partly fixed; null when nobody said.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Remaining { get; init; }

    /// <summary>
    /// GitHub #66: what the check said on the PR, without the probability or attribution (for example <c>still present at `abc1234` at
    /// `src/A.cs:42`</c>): replied on the finding's thread, and listed in the round summary for a finding with no thread. Null when it
    /// said nothing on the PR (untouched, no answer, or an unverified answer below <c>FixVerify:ReplyMinConfidence</c> or with
    /// <c>FixVerify:ReplyOnUnverified</c> off).
    /// </summary>
    public string? Detail { get; init; }
}

/// <summary>The fix-verify node's output, and what reconcile and the finish check record: how the change was found and each verdict.</summary>
public sealed record FixExtensionAudit(string Extension, string ArgumentsHash, long LatencyMs, string Status, bool CacheHit, string? Isolation);

public sealed record FixVerifyReport(string Method, string? Note, string Since, string Head, IReadOnlyList<FixVerdict> Verdicts)
{
    public IReadOnlyList<FixExtensionAudit>? ExtensionCalls { get; init; }

    // For the locked save only. A confirmation can legitimately start from these otherwise closed statuses.
    internal IReadOnlyDictionary<Guid, ReviewFindingStatus>? SettledClaims { get; init; }

    public string Describe()
    {
        if (Verdicts.Count == 0)
            return "No findings to verify";
        var counts = Verdicts.GroupBy(v => v.Verdict).OrderBy(g => Array.IndexOf(FixVerifyVerdicts.Order, g.Key))
            .Select(g => $"{g.Count()} {g.Key}");
        var text = $"Fix check of {Verdicts.Count} findings against the author's change since {ReviewIntake.Short(Since)} ({Method}): "
            + string.Join(", ", counts);
        var shown = Verdicts.Where(v => v.Verdict != FixVerifyVerdicts.Untouched).Select(v => $"{v.Key} {v.Verdict}"
            + (v.RetainedStatus is { } status ? $" (still {status})" : "")
            + (v.Leaning is { } leaning ? $" leaning {leaning}" : "")
            + (v.Commit is { } c ? $" in {ReviewIntake.Short(c)}" : "") + (v.Citation is { } at ? $" at {at}" : "")
            + (v.Confidence is { } p ? $" (p={p:0.00}{(v.Escalated ? ", escalated" : "")})" : "")).ToList();
        if (shown.Count > 0)
            text += "\n" + string.Join("; ", shown);
        return Note is null ? text : $"{text}\n{Note}";
    }
}

/// <summary>A fix check's report with the decision calls it made, for the node's usage.</summary>
public sealed record FixVerifyResult(FixVerifyReport Report, IReadOnlyList<DecisionCall> Calls, decimal CostUsd, string? Failure);

/// <summary>Which head each finding was raised at, the base the change is read against, and the head now.</summary>
public sealed record FixVerifyScope(string BaseSha, string? SinceBase, string Head, string LastReviewedHead, Func<ReviewFinding, (int Iteration, string Head)?> RaisedAt)
{
    internal Func<string, bool>? IsAuthor { get; init; }
    internal bool OnDemand { get; init; }

    /// <summary>
    /// GitHub #146: every path in the PR's whole diff at <see cref="Head"/> (a rename's old path too); null or empty when the
    /// host did not list them, which turns the "no longer in the diff" shortcut off.
    /// </summary>
    public IReadOnlySet<string>? DiffPaths { get; init; }

    /// <summary>GitHub #146: the PR's changed files as <see cref="DiffPaths"/>; null for none.</summary>
    public static IReadOnlySet<string>? PathsOf(IReadOnlyList<CodeHostChangedFile> files) =>
        files.Count == 0 ? null
            : files.SelectMany(f => f.PreviousPath is { } previous ? new[] { f.Path, previous } : [f.Path]).ToHashSet(StringComparer.Ordinal);
}

public static class FixVerifyVerdicts
{
    public const string Fixed = "fixed";
    public const string Partly = "partly";
    public const string NotFixed = "not-fixed";
    public const string Outdated = "outdated";
    public const string Unverified = "unverified";
    public const string Untouched = "untouched";

    /// <summary>GitHub #386: given by rule, never asked of a model.</summary>
    public const string Exempted = "exempted";

    public static readonly string[] Order = [Fixed, Partly, NotFixed, Exempted, Outdated, Unverified, Untouched];

    public static readonly IReadOnlyList<DecisionOption> Options =
    [
        new(Fixed, "the defect the finding describes is gone at the head"),
        new(Partly, "the author's change addresses part of it; some of it is still there"),
        new(NotFixed, "the defect is still there at the head"),
        new(Outdated, "the code the finding is about no longer exists or no longer applies"),
    ];
}

internal sealed class IncompleteFixHistoryException() : ServiceUnavailableException(
    "The pull request conversation reached the page limit and may be incomplete. No findings were checked.", "review_code_host_too_large");

/// <summary>
/// GitHub #115: verifies fixes of still-open findings (Open, WillFix, Disputed) on every re-review, and in reconcile and the
/// finish check. For each finding the author's own change since it was raised (<see cref="ReviewAuthorChange"/>) gives the
/// evidence: hunks touching its anchor, near its original place, elsewhere in its file and in related files (its test file and
/// files its body names), the commits (SHA and message), where its anchor is now, and the thread replies. One batched call
/// through the cheap decision chain asks "fixed, partly, not fixed or outdated?" and which line shows it. An answer at or above
/// <c>Review:Policy:FixVerify:Threshold</c> is acted on: fixed sets <c>Fixed</c> with a bot <c>Fixed</c> event (finding sync
/// replies on and resolves the thread); partly and not fixed leave it open with a reply; outdated sets <c>Outdated</c>. A lower
/// answer is asked again through the escalation chain; one still below it leaves the finding open, unverified. GitHub #66: an
/// unverified answer at or above <c>FixVerify:ReplyMinConfidence</c> is replied on the thread by the way it leaned (with
/// <c>FixVerify:ReplyOnUnverified</c>, on by default), a lower one is a note on the finding only; every reply names the new
/// location, linked at the head, when the flagged line moved or changed (the thread shows as outdated), and
/// <see cref="FixVerdict.Detail"/> carries the line the round summary lists for a finding with no thread.
/// Findings imported from other reviewers are left to the thread verdicts (#66).
/// GitHub #146: a person's unconfirmed <c>Fixed</c> (<see cref="ReviewRoundsPolicy.IsClaimedFixed"/>) is checked as well, unless
/// <c>Review:Policy:FixVerify:TrustAuthorFixed</c> is on. Before any model call it takes a deterministic shortcut
/// (<see cref="ClaimShortcut"/>): its file out of the PR's diff, or its flagged line gone at the head, confirms it.
/// </summary>
public sealed partial class ReviewFixVerifier(DecisionChain? chain, ReviewFixVerifySettings settings, Func<DateTime> now)
{
    internal Func<ReviewFinding, FixEvidence, CancellationToken, Task<ReviewExtensionOutput>>? CallExtension { get; init; }

    /// <summary>
    /// GitHub #326: reads the PR description at the head, for findings about it (<see cref="IsAboutDescription"/>); read once, only when
    /// such a finding is checked. Null leaves the description out.
    /// </summary>
    public Func<CancellationToken, Task<string?>>? ReadDescription { get; init; }

    /// <summary>GitHub #66: <c>https://github.com/owner/repo</c> for links to a new location at the head; null links nothing.</summary>
    public string? BlobRoot { get; init; }
    internal string? Steer { get; init; }

    internal static Dictionary<string, JsonElement> ExtensionArguments(ReviewFinding finding, FixEvidence evidence) => new()
    {
        ["key"] = JsonSerializer.SerializeToElement(finding.Key),
        ["path"] = JsonSerializer.SerializeToElement(finding.FilePath),
        ["line"] = JsonSerializer.SerializeToElement(finding.LineStart),
        ["title"] = JsonSerializer.SerializeToElement(finding.Title),
        ["anchor"] = JsonSerializer.SerializeToElement(evidence.Anchor, ReviewWalk.Json),
    };

    /// <summary>GitHub #146: the <see cref="FixVerdict.Provider"/> of a verdict a rule gave with no model call (<see cref="ClaimShortcut"/>).</summary>
    public const string RuleProvider = "rule";

    /// <summary>
    /// GitHub #146: the deterministic shortcut for a person's unconfirmed <c>Fixed</c>, no model: the finding's file is no longer
    /// in the PR's diff (<see cref="FixVerifyScope.DiffPaths"/>, a rename's old path counts as in it), the file is gone at the head,
    /// or its flagged line is (not found even ignoring spacing). Returns why, or null when none holds. Not applied to still-open
    /// findings: for them a gone line is a claim the model judges (CARD-2221), since it may only have been reworded.
    /// </summary>
    internal static string? ClaimShortcut(ReviewFinding finding, FixAnchorLocation anchor, FixVerifyScope scope)
    {
        if (finding.FilePath.Length == 0)
            return null;
        var head = ReviewIntake.Short(scope.Head);
        if (scope.DiffPaths is { Count: > 0 } paths && !paths.Contains(finding.FilePath))
            return $"{finding.FilePath} is no longer in the PR's diff at `{head}`";
        return anchor.State switch
        {
            "file-deleted" => $"{finding.FilePath} is gone at `{head}`",
            "gone" => $"the flagged line is no longer in {finding.FilePath} at `{head}`",
            _ => null,
        };
    }

    /// <summary>GitHub #266: the fewest significant lines a finding's original hunk needs for <see cref="RemovedCode"/> to apply.</summary>
    public const int MinRemovedLines = 2;

    /// <summary>GitHub #266: an added line this close to a deleted one (identifier overlap, 0 to 1) reads as the code rewritten, not removed.</summary>
    public const double RewriteSimilarity = 0.5;

    /// <summary>
    /// GitHub #266: the deterministic outdated for a still-open finding whose flagged line is gone at the head. It applies when the
    /// author's change since the finding was raised deletes the code the finding is about: every significant line (four or more
    /// characters ignoring spacing, with a letter or digit) of its original hunk at the reviewed head, at least
    /// <see cref="MinRemovedLines"/> of them, is a removed line that is not added back; no added line is a near copy of one of them
    /// (<see cref="RewriteSimilarity"/>, so a reworded or renamed rewrite still goes to the model, CARD-2221); and the hunks that
    /// delete it remove more significant lines than they add. Returns the note and the last commit that deleted part of it, or null.
    /// </summary>
    internal static (string Note, string? Commit)? RemovedCode(ReviewFinding finding, IReadOnlyList<AuthorCommitChange> commits)
    {
        if (string.IsNullOrWhiteSpace(finding.Hunk) || finding.FilePath.Length == 0)
            return null;
        var flagged = finding.Hunk.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Skip(1)
            .Where(r => r.Length > 0 && r[0] is '+' or ' ').Select(r => r[1..]).Where(Significant).ToList();
        if (flagged.Count < MinRemovedLines)
            return null;
        var wanted = flagged.Select(ReviewAuthorChange.Squash).ToHashSet(StringComparer.Ordinal);
        var removed = new Dictionary<string, int>(StringComparer.Ordinal);
        var added = new List<string>();
        var (deleting, deletingAdds) = (0, 0);
        string? commit = null;
        foreach (var change in commits)
        {
            foreach (var hunk in change.Hunks(finding.FilePath))
            {
                var rows = hunk.Text.Split('\n').Skip(1).Where(r => r.Length > 0 && r[0] is '+' or '-').ToList();
                var touches = false;
                foreach (var row in rows)
                {
                    var squashed = ReviewAuthorChange.Squash(row[1..]);
                    if (row[0] == '+')
                    {
                        added.Add(row[1..]);
                        continue;
                    }

                    removed[squashed] = removed.GetValueOrDefault(squashed) + 1;
                    if (wanted.Contains(squashed))
                        touches = true;
                }

                if (!touches)
                    continue;
                commit = change.Sha;
                deleting += rows.Count(r => r[0] == '-' && Significant(r[1..]));
                deletingAdds += rows.Count(r => r[0] == '+' && Significant(r[1..]));
            }
        }

        var addedSquashed = added.Select(ReviewAuthorChange.Squash).ToList();
        foreach (var group in flagged.GroupBy(ReviewAuthorChange.Squash, StringComparer.Ordinal))
        {
            if (removed.GetValueOrDefault(group.Key) - addedSquashed.Count(a => a == group.Key) < group.Count())
                return null;
        }

        if (deleting <= deletingAdds)
            return null;
        var addedWords = added.Select(Words).Where(w => w.Count >= 2).ToList();
        if (flagged.Select(Words).Where(w => w.Count >= 2).Any(w => addedWords.Any(a => Overlap(w, a) >= RewriteSimilarity)))
            return null;
        return ($"the author's change deletes the code it is about (all {flagged.Count} lines of its original hunk), with nothing like it added back", commit);

        static bool Significant(string line)
        {
            var squashed = ReviewAuthorChange.Squash(line);
            return squashed.Length >= 4 && squashed.Any(char.IsLetterOrDigit);
        }

        static HashSet<string> Words(string line) => Ident().Matches(line).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);

        static double Overlap(HashSet<string> a, HashSet<string> b) => (double)a.Count(b.Contains) / a.Union(b).Count();
    }

    public const int MaxCitations = 12;
    private const int MaxHunkChars = 1500;
    private const int MaxBodyChars = 1400;
    private const int MaxSuggestionChars = 1000;
    private const int MaxReplies = 5;
    private const int MaxSymbols = 24;
    private const int MaxSymbolTests = 8;
    private const int MaxMovedHunks = 6;
    private const int HeadExcerptLines = 6;
    private const int MaxHeadExcerptChars = 1200;
    private const int MaxDescriptionChars = 2000;

    public static string VerdictName(string key) => $"fix_{key.ToLowerInvariant()}";

    public static string CiteName(string key) => $"fix_cite_{key.ToLowerInvariant()}";

    [GeneratedRegex(@"[\w./\\-]+\.[A-Za-z0-9]{1,8}\b", RegexOptions.CultureInvariant)]
    private static partial Regex PathLike();

    [GeneratedRegex(@"`([A-Za-z_][A-Za-z0-9_]*)`", RegexOptions.CultureInvariant)]
    private static partial Regex Backticked();

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*", RegexOptions.CultureInvariant)]
    private static partial Regex Ident();

    [GeneratedRegex(@"\b(?:missing|no|lacks?|lacking|without|needs?|add)\s+(?:[\w-]+\s+){0,2}tests?\b|\buntested\b|\btest coverage\b|\bnot (?:covered|tested)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TestGapText();

    [GeneratedRegex(@"\b(?:PR|pull request|merge request)\s+(?:description|body)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionText();

    [GeneratedRegex(@"([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>()]*>)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex CallLike();

    private static readonly HashSet<string> NotMembers = new(StringComparer.Ordinal)
    {
        "if", "for", "foreach", "while", "switch", "catch", "using", "lock", "return", "new", "nameof", "typeof", "sizeof", "await", "fixed",
        "when", "function", "def", "func", "fn",
    };

    /// <summary>GitHub #326: a finding about missing tests (its check id or title), whose test hunks are shown before production hunks.</summary>
    internal static bool IsTestGap(ReviewFinding finding) =>
        finding.CheckId?.Contains("test", StringComparison.OrdinalIgnoreCase) == true || TestGapText().IsMatch(finding.Title);

    /// <summary>GitHub #326: a finding about the PR description (no file, or the title or body names the description).</summary>
    internal static bool IsAboutDescription(ReviewFinding finding) =>
        finding.FilePath.Length == 0 || DescriptionText().IsMatch(finding.Title) || DescriptionText().IsMatch(finding.Body);

    /// <summary>GitHub #326: the member the finding's original hunk was in, from its <c>@@</c> header's context; null when it names none.</summary>
    internal static string? EnclosingMember(ReviewFinding finding)
    {
        if (string.IsNullOrWhiteSpace(finding.Hunk))
            return null;
        var header = finding.Hunk.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')[0];
        var close = header.IndexOf("@@", 2, StringComparison.Ordinal);
        if (!header.StartsWith("@@", StringComparison.Ordinal) || close < 0)
            return null;
        return CallLike().Matches(header[(close + 2)..]).Select(m => m.Groups[1].Value)
            .FirstOrDefault(name => name.Length >= 3 && !NotMembers.Contains(name));
    }

    public async Task<FixVerifyResult> VerifyAsync(ICodeHost host, CodeHostTarget target, FixVerifyScope scope, IReadOnlyList<ReviewFinding> findings,
        Func<string, Task<string?>> readAtHead, Action<ReviewFinding, ReviewFindingEvent> addEvent, string? chainOverride, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.FixCheck();
        // GitHub #146: a person's unconfirmed Fixed is checked too (unless the instance trusts the author), so the fix check can
        // confirm it with the bot Fixed event that resolves its thread, or reject it and reopen the finding.
        var claimed = settings.TrustAuthorFixed ? new HashSet<ReviewFinding>() : findings.Where(ReviewRoundsPolicy.IsClaimedFixed).ToHashSet();
        // A reply is evidence for verification, never a self-confirming Fixed or a reason to reopen an agreed disposition.
        var settled = findings.Select(f => (Finding: f, Claim: ReviewReplyIntents.SettledFixClaim(f, scope.IsAuthor)))
            .Where(x => x.Claim is not null).ToDictionary(x => x.Finding, x => x.Claim!);
        if (scope.OnDemand && scope.IsAuthor is { } isAuthor)
            await ReadPendingClaimsAsync(host, target, findings, settled, isAuthor, ct);
        var open = findings.Where(f => (ReviewRoundsPolicy.OpenStatuses.Contains(f.Status) || claimed.Contains(f) || settled.ContainsKey(f))
                && !f.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => f.CreatedAt).ToList();
        if (open.Count == 0)
            return new(new FixVerifyReport("none", null, scope.LastReviewedHead, scope.Head, []), [], 0m, null);

        var raised = open.ToDictionary(f => f, f => scope.RaisedAt(f));
        var since = raised.Values.Where(r => r is not null).Select(r => r!.Value).OrderBy(r => r.Iteration).Select(r => r.Head).FirstOrDefault()
            ?? scope.LastReviewedHead;
        var change = await ReviewAuthorChange.ComputeAsync(host, target, scope.BaseSha, scope.SinceBase, since, scope.Head, Math.Max(1, settings.MaxCommits),
            open.Select(f => f.FilePath).Where(p => p.Length > 0).Distinct().ToList(), ct);

        var files = new Dictionary<string, string?>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, string>? headDiff = null;
        var verdicts = new Dictionary<string, FixVerdict>(StringComparer.Ordinal);
        // GitHub #326: the PR description, read once, for findings about it.
        string? description = null;
        if (ReadDescription is not null && open.Any(IsAboutDescription))
        {
            try
            {
                description = await ReadDescription(ct);
            }
            catch (CodeHostException)
            {
                description = null;
            }
        }

        // GitHub #326: what each finding's evidence is built from, so the escalation can rebuild it with a bigger budget.
        var built = new Dictionary<ReviewFinding, (IReadOnlyList<AuthorCommitChange> Commits, FixAnchorLocation Anchor, string? Claim)>();
        var asked = new List<(ReviewFinding Finding, FixEvidence Evidence, IReadOnlyList<string> Citations)>();
        var extensionCalls = new List<FixExtensionAudit>();
        var rest = new List<(ReviewFinding Finding, FixEvidence Evidence, bool Bare)>();
        foreach (var finding in open)
        {
            var commits = change.After(raised[finding]?.Head);
            var isClaim = claimed.Contains(finding);
            var inspectHead = scope.OnDemand || settled.ContainsKey(finding);
            var anchor = change.Commits.Count == 0 && !isClaim && !inspectHead
                ? new FixAnchorLocation("unknown", null) : await LocateAsync(finding, readAtHead, files);
            var evidence = Evidence(finding, commits, anchor, settings.EvidenceChars, files.GetValueOrDefault(finding.FilePath), description);
            // With no new commit, show actual code at the live head instead of asking on the strength of a reply alone.
            var excerptLimit = Math.Clamp(settings.EvidenceChars, 500, MaxHunkChars);
            if (inspectHead && evidence.Hunks.Count == 0 && evidence.HeadExcerpt is null && files.GetValueOrDefault(finding.FilePath) is { } file)
            {
                var first = Math.Max(1, (anchor.Line ?? finding.LineStart ?? 1) - HeadExcerptLines);
                var lines = file.ReplaceLineEndings("\n").Split('\n').Skip(first - 1).Take(2 * HeadExcerptLines + 1).Select((line, i) => $"{first + i}: {line}");
                evidence = evidence with { HeadExcerpt = Clip(string.Join('\n', lines), excerptLimit) };
            }
            else if (inspectHead && evidence.Hunks.Count == 0 && anchor.State == "unknown")
            {
                // A host without file reads can still show the change in the PR, once for the batch.
                headDiff ??= ReviewDiffAnchors.Sections(await host.GetDiffAsync(target, new CodeHostRange(scope.BaseSha, scope.Head), ct));
                if (headDiff.TryGetValue(finding.FilePath, out var section))
                    evidence = evidence with { HeadExcerpt = Clip(section, excerptLimit) };
            }
            var settledClaim = settled.TryGetValue(finding, out var reply) ? Clip(reply, 300) : null;
            if (settledClaim is not null)
                evidence = WithClaim(evidence, settledClaim);
            built[finding] = (commits, anchor, settledClaim);
            // GitHub #386: before any reading of fixed: the claimed fix only changes the rule's configuration, and the file is as it was.
            if (anchor.State != "file-deleted" && ReviewRuleExemptions.Claimed(finding, commits) is { } exemption)
            {
                verdicts[finding.Key] = new(finding.Key, FixVerifyVerdicts.Exempted, null, RuleProvider, null, false, exemption.Sha, exemption.Config,
                    exemption.Describe(), evidence);
                continue;
            }

            if (isClaim && ClaimShortcut(finding, anchor, scope) is { } reason)
            {
                // GitHub #146: deterministic, no model: the person said fixed and the flagged code is out of the PR or gone.
                verdicts[finding.Key] = new(finding.Key, FixVerifyVerdicts.Fixed, null, RuleProvider, null, false, null, null, reason, evidence);
                continue;
            }

            // A file can be restored later, including by a merge omitted from the author's changes.
            // Without a file read, only a deletion whose new side is the actual head proves absence.
            var deletion = commits.LastOrDefault(c => c.Deletes(finding.FilePath));
            if (anchor.State == "file-deleted" || anchor.State == "unknown" && !files.ContainsKey(finding.FilePath)
                && deletion is not null && string.Equals(deletion.Sha, scope.Head, StringComparison.OrdinalIgnoreCase))
            {
                verdicts[finding.Key] = new(finding.Key, FixVerifyVerdicts.Outdated, 1, null, null, false, deletion?.Sha,
                    null, $"{finding.FilePath} is gone at {ReviewIntake.Short(scope.Head)}", evidence);
                continue;
            }

            // GitHub #266: the flagged line is gone because the author deleted the code the finding is about: outdated, no model call.
            // GitHub #326: not when the change adds the flagged line again in another file (the code moved, as in a split class).
            if (!isClaim && change.Commits.Count > 0 && anchor.State == "gone" && evidence.MovedTo is null && RemovedCode(finding, commits) is { } removed)
            {
                verdicts[finding.Key] = new(finding.Key, FixVerifyVerdicts.Outdated, 1, RuleProvider, null, false, removed.Commit, null, removed.Note, evidence);
                continue;
            }

            if (inspectHead && evidence.Hunks.Count == 0 && anchor.State == "unknown" && string.IsNullOrWhiteSpace(evidence.HeadExcerpt))
            {
                verdicts[finding.Key] = new(finding.Key, FixVerifyVerdicts.Unverified, null, null, null, false, null, null,
                    "No code was available at the head to verify the fix.", evidence);
                continue;
            }

            rest.Add((finding, evidence, !inspectHead
                && (change.Commits.Count == 0 || (evidence.Hunks.Count == 0 && anchor.State is not "gone"))));
        }

        // One listing, and only for findings that would otherwise be untouched and have no thread claim.
        IReadOnlyList<CodeHostConversationComment> comments = [];
        var unlistened = rest.Where(item => item.Bare && ThreadClaim(item.Finding) is null).ToList();
        if (unlistened.Count > 0)
        {
            var listedSince = unlistened.Min(item => CommentSince(item.Finding.CreatedAt));
            try
            {
                comments = await host.ListPrConversationCommentsAsync(target, listedSince, ct);
            }
            catch (CodeHostException)
            {
                comments = [];
            }
        }

        foreach (var (finding, evidence, bare) in rest)
        {
            var shown = evidence;
            if (bare)
            {
                var claim = ThreadClaim(finding) ?? CommentClaim(finding, comments, target.PrNumber);
                if (claim is null)
                {
                    verdicts[finding.Key] = new(finding.Key, FixVerifyVerdicts.Untouched, null, null, null, false, null, null,
                        "the author's change touches none of its files", evidence);
                    continue;
                }

                shown = WithClaim(evidence, claim);
                built[finding] = built[finding] with { Claim = claim };
            }

            if (CallExtension is not null && extensionCalls.Count < 64)
            {
                var output = await CallExtension(finding, shown, ct);
                var verdict = output.Status == "ok" && output.Value is { ValueKind: JsonValueKind.String } value
                    ? value.GetString() : null;
                var accepted = verdict is FixVerifyVerdicts.Fixed or FixVerifyVerdicts.NotFixed;
                extensionCalls.Add(new(output.Extension, output.ArgumentsHash, output.LatencyMs,
                    output.Status == "ok" && !accepted ? "no-verdict" : output.Status, output.CacheHit, output.Isolation));
                if (accepted)
                {
                    verdicts[finding.Key] = new(finding.Key, verdict!, null, "extension", output.Extension, false, null,
                        null, $"verdict from extension {output.Extension}", shown);
                    continue;
                }
            }

            asked.Add((finding, shown, Citations(finding, shown)));
        }

        var calls = new List<DecisionCall>();
        decimal cost = 0;
        string? failure = null;
        if (asked.Count > 0)
        {
            var cheap = string.IsNullOrWhiteSpace(chainOverride) ? settings.Chain : chainOverride;
            var first = await AskAsync(cheap, asked, scope.Head, change, calls, ct);
            cost += first.Cost;
            failure = first.Failure;
            var low = asked.Where(a => !first.Answers.TryGetValue(a.Finding.Key, out var answer) || answer.Confidence < settings.Threshold).ToList();
            var lowKeys = low.Select(l => l.Finding.Key).ToHashSet(StringComparer.Ordinal);
            var second = new Dictionary<string, ModelAnswer>(StringComparer.Ordinal);
            string? escalationNote = null;
            // GitHub #326: the escalation sees more of the change, not the same state: a finding whose hunks were cut is rebuilt with
            // FixVerify:EscalationEvidenceChars.
            var wider = new Dictionary<string, (FixEvidence Evidence, IReadOnlyList<string> Citations)>(StringComparer.Ordinal);
            var escalationBudget = Math.Max(settings.EvidenceChars, settings.EscalationEvidenceChars);
            if (escalationBudget > settings.EvidenceChars)
            {
                foreach (var (finding, evidence, _) in low.Where(l => l.Evidence.Dropped is { Count: > 0 }))
                {
                    var (commits, anchor, claim) = built[finding];
                    var more = Evidence(finding, commits, anchor, escalationBudget, files.GetValueOrDefault(finding.FilePath), description);
                    if (claim is not null)
                        more = WithClaim(more, claim);
                    wider[finding.Key] = (more, Citations(finding, more));
                }
            }

            if (low.Count > 0 && !string.IsNullOrWhiteSpace(settings.EscalationChain) && chain is not null)
            {
                var escalated = await AskAsync(settings.EscalationChain!,
                    low.Select(l => wider.TryGetValue(l.Finding.Key, out var w) ? (l.Finding, w.Evidence, w.Citations) : l).ToList(), scope.Head, change,
                    calls, ct);
                cost += escalated.Cost;
                escalationNote = escalated.Failure;
                second = escalated.Answers;
            }

            foreach (var (finding, cheapEvidence, cheapCitations) in asked)
            {
                first.Answers.TryGetValue(finding.Key, out var a);
                second.TryGetValue(finding.Key, out var b);
                var best = b is not null && (a is null || b.Confidence >= settings.Threshold || b.Confidence > a.Confidence) ? b : a;
                // GitHub #326: a verdict records the evidence its answer was given.
                var (evidence, citations) = ReferenceEquals(best, b) && wider.TryGetValue(finding.Key, out var w)
                    ? w : (cheapEvidence, cheapCitations);
                if (best is null)
                {
                    var escalatedToo = lowKeys.Contains(finding.Key) && !string.IsNullOrWhiteSpace(settings.EscalationChain);
                    verdicts[finding.Key] = new(finding.Key, FixVerifyVerdicts.Unverified, null, null, null, escalatedToo,
                        null, null, string.Join("; ", new[] { failure, escalationNote }.OfType<string>().DefaultIfEmpty("no answer")), evidence);
                    continue;
                }

                var (commit, citation) = Cite(finding, evidence, change, best.Citation, citations, best.Verdict);
                if (best.Confidence < settings.Threshold)
                {
                    verdicts[finding.Key] = new(finding.Key, FixVerifyVerdicts.Unverified, best.Confidence, best.Provider, best.Model, ReferenceEquals(best, b),
                        commit, citation,
                        $"leaned {best.Verdict} at p={best.Confidence:0.00}, below {settings.Threshold:0.00}"
                        + (escalationNote is not null ? $"; escalation: {escalationNote}" : low.Count > 0 && string.IsNullOrWhiteSpace(settings.EscalationChain) ? "; no escalation chain" : ""),
                        evidence) { Leaning = best.Verdict };
                    continue;
                }

                verdicts[finding.Key] = new(finding.Key, best.Verdict, best.Confidence, best.Provider, best.Model, ReferenceEquals(best, b), commit, citation, null, evidence);
            }
        }

        var dispositions = open.Where(settled.ContainsKey).ToDictionary(f => f.Id, f => f.Status);
        var ordered = open.Select(f => Apply(f, verdicts[f.Key], scope.Head, claimed.Contains(f), change.Commits.Count > 0, addEvent)).ToList();
        return new(new FixVerifyReport(change.Method, change.Note, change.Since, change.Head, ordered)
        {
            ExtensionCalls = extensionCalls.Count == 0 ? null : extensionCalls,
            SettledClaims = dispositions,
        }, calls, cost, failure);
    }

    private sealed record ModelAnswer(string Verdict, double Confidence, string? Citation, string? Provider, string? Model);

    private sealed record Asked(Dictionary<string, ModelAnswer> Answers, decimal Cost, string? Failure);

    private async Task<Asked> AskAsync(string chainName, IReadOnlyList<(ReviewFinding Finding, FixEvidence Evidence, IReadOnlyList<string> Citations)> asked,
        string head, AuthorChange change, List<DecisionCall> calls, CancellationToken ct)
    {
        var answers = new Dictionary<string, ModelAnswer>(StringComparer.Ordinal);
        if (chain is null)
            return new(answers, 0m, "no decision chain");
        var questions = new List<DecisionQuestion>();
        foreach (var (finding, _, citations) in asked)
        {
            questions.Add(new DecisionQuestion(VerdictName(finding.Key), DecisionQuestionKind.Choice,
                $"Is finding {finding.Key} now fully fixed at {ReviewIntake.Short(head)}? Judge from the author's change and where the flagged code is "
                + "now, not from commit messages or replies alone.", FixVerifyVerdicts.Options));
            if (citations.Count > 0)
            {
                questions.Add(new DecisionQuestion(CiteName(finding.Key), DecisionQuestionKind.Choice,
                    $"Which line best shows that finding {finding.Key} is fixed, or that it is still there? Answer none when no listed line does.",
                    citations.Append("none").Select(c => new DecisionOption(c)).ToList()));
            }
        }

        DecisionChainResult decided;
        try
        {
            var state = State(asked, head, change);
            if (Steer is not null)
                state += $"\nHuman steer: {Steer}\n";
            decided = await chain.DecideAsync(chainName, new DecisionRequest(state, questions), ct);
        }
        catch (DecisionChainException ex)
        {
            calls.AddRange(ex.Calls);
            return new(answers, ex.Calls.Sum(c => c.CostUsd), $"chain '{chainName}': {ex.Message}");
        }

        calls.AddRange(decided.Calls);
        foreach (var (finding, _, citations) in asked)
        {
            if (!decided.Answers.TryGetValue(VerdictName(finding.Key), out var answer) || answer.Refused || answer.Value is not { } value
                || !FixVerifyVerdicts.Options.Any(o => o.Value == value))
                continue;
            var confidence = answer.Probabilities is { } p && p.TryGetValue(value, out var pv) ? pv : answer.Confidence ?? 0;
            string? citation = null;
            if (decided.Answers.TryGetValue(CiteName(finding.Key), out var cite) && !cite.Refused && cite.Value is { } at && citations.Contains(at))
                citation = at;
            answers[finding.Key] = new(value, confidence, citation, answer.ServedBy?.Provider, answer.ServedBy?.ResolvedModel);
        }

        return new(answers, decided.CostUsd, null);
    }

    /// <summary>The shared state: per finding what it says, where it was, where its anchor is now, the replies and the evidence hunks.</summary>
    internal static string State(IReadOnlyList<(ReviewFinding Finding, FixEvidence Evidence, IReadOnlyList<string> Citations)> asked, string head, AuthorChange change)
    {
        var state = new StringBuilder()
            .Append("Open review findings, and the author's own change since each was raised (commits a merge of the base brought in are left out; ")
            .Append(change.Method).Append("), at head ").Append(ReviewIntake.Short(head)).AppendLine(".");
        foreach (var (finding, evidence, citations) in asked)
        {
            state.AppendLine().Append("### ").Append(finding.Key).Append(" [").Append(finding.Severity.ToString().ToLowerInvariant()).Append("] ")
                .Append(finding.FilePath).Append(finding.LineStart is { } l ? $":{l}" : "").Append(": ").AppendLine(finding.Title)
                .Append("Status: ").Append(finding.Status).Append("; raised in round ").Append(finding.RoundRaised).AppendLine(".")
                .AppendLine(HeadAndTail(finding.Body.Trim(), MaxBodyChars));
            // GitHub #266: the suggested fix in full (up to its own cap), so the model can tell whether the code it edits still exists.
            if (!string.IsNullOrWhiteSpace(finding.Suggestion))
                state.AppendLine("Suggested fix when raised:").AppendLine("```").AppendLine(HeadAndTail(finding.Suggestion.TrimEnd().TrimStart('\r', '\n'), MaxSuggestionChars)).AppendLine("```");
            if (finding.Anchor.Trim().Length > 0)
                state.Append("Flagged line when raised: `").Append(finding.Anchor.Trim()).AppendLine("`");
            if (!string.IsNullOrWhiteSpace(finding.Hunk))
                state.AppendLine("Original hunk:").AppendLine("```diff").AppendLine(Clip(finding.Hunk!, MaxHunkChars)).AppendLine("```");
            state.Append("Flagged line now: ").AppendLine(evidence.Anchor.State switch
            {
                "same-line" => $"still at line {evidence.Anchor.Line}",
                "moved" => $"moved to line {evidence.Anchor.Line}",
                "reformatted" => $"still there at line {evidence.Anchor.Line}, only its spacing changed",
                "gone" => evidence.MovedTo is { } to
                    ? $"not found in the file; the author's change adds it at {to} (see the moved hunks)"
                    : "not found in the file (edited or removed)",
                "file-deleted" => "the file is gone",
                _ => "unknown (the file could not be read)",
            });
            // GitHub #326: the code around it at the head, not only its line number.
            if (evidence.HeadExcerpt is { } excerpt)
                state.AppendLine("At the head:").AppendLine("```").AppendLine(excerpt).AppendLine("```");
            if (evidence.Description is { } description)
                state.AppendLine("PR description now:").AppendLine("```").AppendLine(description).AppendLine("```");
            if (evidence.Replies.Count > 0)
            {
                state.AppendLine("Replies:");
                foreach (var reply in evidence.Replies)
                    state.Append("- ").AppendLine(reply);
            }

            if (evidence.RelatedFiles.Count > 0)
                state.Append("Related files: ").AppendLine(string.Join(", ", evidence.RelatedFiles));
            state.AppendLine("Author's change:");
            if (evidence.Hunks.Count == 0)
                state.AppendLine("(none in its files)");
            foreach (var group in evidence.Hunks.GroupBy(h => h.Commit))
            {
                var commit = evidence.Commits.FirstOrDefault(c => c.Sha == group.Key);
                state.Append("Commit ").Append(ReviewIntake.Short(group.Key)).Append(commit is null ? "" : $" \"{commit.Subject}\"")
                    .AppendLine(commit is { Merge: true } ? " (merge; only what the base did not bring)" : "");
                foreach (var hunk in group)
                    state.Append(hunk.Path).Append(" (").Append(hunk.Tag).AppendLine("):").AppendLine("```diff").AppendLine(hunk.Text).AppendLine("```");
            }

            if (evidence.Dropped is { Count: > 0 } dropped)
                state.Append("(more of the change was left out: ").Append(dropped.Count).AppendLine(dropped.Count == 1 ? " hunk)" : " hunks)");
            else if (evidence.Truncated)
                state.AppendLine("(more of the change was left out)");
            if (citations.Count > 0)
                state.Append("Lines you may cite: ").AppendLine(string.Join(", ", citations));
        }

        return state.ToString();
    }

    private static async Task<FixAnchorLocation> LocateAsync(ReviewFinding finding, Func<string, Task<string?>> readAtHead, Dictionary<string, string?> files)
    {
        if (finding.FilePath.Length == 0)
            return new("unknown", null);
        if (!files.TryGetValue(finding.FilePath, out var text))
        {
            try
            {
                text = await readAtHead(finding.FilePath);
            }
            catch (CodeHostException)
            {
                return new("unknown", null);
            }

            files[finding.FilePath] = text;
        }

        if (text is null)
            return new("file-deleted", null);
        var anchor = finding.Anchor.Trim();
        if (anchor.Length == 0)
            return new("unknown", null);
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var at = Array.FindIndex(lines, l => l.Contains(anchor, StringComparison.Ordinal));
        if (at >= 0)
            return new(finding.LineStart == at + 1 ? "same-line" : "moved", at + 1);
        var squashed = ReviewAuthorChange.Squash(anchor);
        at = Array.FindIndex(lines, l => ReviewAuthorChange.Squash(l).Contains(squashed, StringComparison.Ordinal));
        return at >= 0 ? new("reformatted", at + 1) : new("gone", null);
    }

    /// <summary>
    /// The hunks a finding is judged from, packed best rank first into <paramref name="chars"/>: its anchor (0), near its original range
    /// (1), symbol tests (2), elsewhere in its file (3), other related files (4). GitHub #326: a missing-tests finding puts its test
    /// files first (symbol tests 0, other tests 1, then its own file); when the flagged line is gone, other files whose added lines
    /// carry it, the member it was in or an identifier of the title come at rank 1 (<c>moved</c>). Hunks the budget leaves out are
    /// listed in <see cref="FixEvidence.Dropped"/>; <paramref name="headText"/> gives the head excerpt around the anchor.
    /// </summary>
    internal static FixEvidence Evidence(ReviewFinding finding, IReadOnlyList<AuthorCommitChange> commits, FixAnchorLocation anchor, int chars,
        string? headText = null, string? description = null)
    {
        var related = RelatedFiles(finding, commits);
        var squashedAnchor = ReviewAuthorChange.Squash(finding.Anchor.Trim());
        var testGap = IsTestGap(finding);
        var moved = anchor.State == "gone" ? MovedSearch(finding, squashedAnchor) : null;
        string? movedTo = null;
        var movedHunks = 0;
        var from = (finding.LineStart ?? 0) - 15;
        var to = (finding.LineEnd ?? finding.LineStart ?? 0) + 15;
        var candidates = new List<(int Rank, int Order, FixEvidenceHunk Hunk)>();
        var order = 0;
        // GitHub #266: a hunk longer than MaxHunkChars keeps the part around the finding (its anchor, the lines of its original hunk the
        // change removes, its original range), not its first characters; any cut says so in the prompt (FixEvidence.Truncated).
        var flagged = FlaggedLines(finding);
        var clipped = false;
        foreach (var commit in commits)
        {
            foreach (var hunk in commit.Hunks(finding.FilePath))
            {
                var tag = squashedAnchor.Length > 0 && hunk.CodeLines().Any(l => ReviewAuthorChange.Squash(l).Contains(squashedAnchor, StringComparison.Ordinal))
                    ? "anchor"
                    : finding.LineStart is not null && hunk.OldStart <= to && hunk.OldStart + hunk.OldCount >= from ? "original" : "file";
                var (text, cut) = Excerpt(hunk, finding.LineStart, finding.LineEnd, squashedAnchor, flagged, MaxHunkChars);
                clipped |= cut;
                var rank = tag switch { "anchor" => testGap ? 2 : 0, "original" => testGap ? 2 : 1, _ => 3 };
                candidates.Add((rank, order++, new(commit.Sha, finding.FilePath, tag, text)));
            }

            foreach (var path in commit.Sections.Keys.Order(StringComparer.Ordinal))
            {
                if (string.Equals(path, finding.FilePath, StringComparison.Ordinal))
                    continue;
                var isRelated = related.Paths.Contains(path);
                var isTest = testGap && ReviewFileClassifier.Default.Classify(path) == ReviewFileClass.Test;
                foreach (var hunk in commit.Hunks(path))
                {
                    // GitHub #326: the flagged code moved: this hunk adds its line, its member or a title identifier.
                    var movedLine = moved is not null && movedHunks < MaxMovedHunks ? moved(hunk) : null;
                    if (movedLine is not null)
                    {
                        movedHunks++;
                        if (movedLine.Value.Exact && movedTo is null)
                            movedTo = $"{path}:{movedLine.Value.Line}";
                        clipped |= hunk.Text.Length > MaxHunkChars;
                        candidates.Add((1, order++, new(commit.Sha, path, "moved", Clip(hunk.Text, MaxHunkChars))));
                        continue;
                    }

                    if (!isRelated)
                        continue;
                    var rank = related.SymbolTests.Contains(path) ? (testGap ? 0 : 2) : isTest ? 1 : 4;
                    clipped |= hunk.Text.Length > MaxHunkChars;
                    candidates.Add((rank, order++, new(commit.Sha, path, "related", Clip(hunk.Text, MaxHunkChars))));
                }
            }
        }

        var budget = Math.Max(500, chars);
        var kept = new List<(int Order, FixEvidenceHunk Hunk)>();
        var dropped = new List<string>();
        var truncated = clipped;
        foreach (var candidate in candidates.OrderBy(c => c.Rank).ThenBy(c => c.Order))
        {
            if (candidate.Hunk.Text.Length > budget)
            {
                truncated = true;
                dropped.Add($"{candidate.Hunk.Path} ({candidate.Hunk.Tag}, {candidate.Hunk.Text.Length} chars)");
                continue;
            }

            budget -= candidate.Hunk.Text.Length;
            kept.Add((candidate.Order, candidate.Hunk));
        }

        var hunks = kept.OrderBy(k => k.Order).Select(k => k.Hunk).ToList();
        var used = hunks.Select(h => h.Commit).ToHashSet(StringComparer.Ordinal);
        var replies = finding.Events
            .Where(e => e.ActorLogin != ReviewWalk.BotLogin && !string.IsNullOrWhiteSpace(e.Text))
            .OrderBy(e => e.CreatedAt).TakeLast(MaxReplies)
            .Select(e => $"{e.ActorDisplayName ?? e.ActorLogin} ({e.Action}): {Clip(e.Text!.Trim(), 300)}")
            .ToList();
        return new FixEvidence(commits.Where(c => used.Contains(c.Sha)).Select(c => new FixEvidenceCommit(c.Sha, c.Subject, c.Merge)).ToList(),
            hunks, anchor, related.Paths, replies, truncated || related.Truncated)
        {
            Dropped = dropped.Count > 0 ? dropped : null,
            Budget = Math.Max(500, chars),
            HeadExcerpt = HeadExcerpt(headText, anchor.Line),
            MovedTo = movedTo,
            Description = description is not null && IsAboutDescription(finding) ? Clip(description.Trim(), MaxDescriptionChars) : null,
        };
    }

    /// <summary>
    /// GitHub #326: for a finding whose flagged line is gone, a test for one of another file's hunks: the added line with the flagged
    /// line (exact), or else the first added line naming the member the finding was in or an identifier of its title. Null when the
    /// finding gives nothing to look for.
    /// </summary>
    private static Func<AuthorHunk, (int Line, bool Exact)?>? MovedSearch(ReviewFinding finding, string squashedAnchor)
    {
        var names = new List<string>();
        if (EnclosingMember(finding) is { } member)
            names.Add(member);
        names.AddRange(Backticked().Matches(finding.Title).Select(m => m.Groups[1].Value)
            .Concat(Ident().Matches(finding.Title).Select(m => m.Value).Where(id => id.Contains('_') || IsMixedCase(id)))
            .Where(id => id.Length >= 4));
        names = names.Distinct(StringComparer.Ordinal).ToList();
        var anchor = squashedAnchor.Length >= 4 ? squashedAnchor : null;
        if (anchor is null && names.Count == 0)
            return null;
        return hunk =>
        {
            (int Line, bool Exact)? named = null;
            foreach (var (line, text) in hunk.AddedLines())
            {
                if (anchor is not null && ReviewAuthorChange.Squash(text).Contains(anchor, StringComparison.Ordinal))
                    return (line, true);
                if (named is null && names.Any(name => HasToken(text, name)))
                    named = (line, false);
            }

            return named;
        };
    }

    /// <summary>GitHub #326: the head file's lines around <paramref name="line"/>, numbered (<c>  42 | code</c>); null without both.</summary>
    internal static string? HeadExcerpt(string? text, int? line)
    {
        if (text is null || line is not { } at || at < 1)
            return null;
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (at > lines.Length)
            return null;
        var from = Math.Max(1, at - HeadExcerptLines);
        var to = Math.Min(lines.Length, at + HeadExcerptLines);
        var width = to.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        var excerpt = string.Join("\n", Enumerable.Range(from, to - from + 1)
            .Select(n => $"{n.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(width)} {(n == at ? '>' : '|')} {lines[n - 1]}"));
        return Clip(excerpt, MaxHeadExcerptChars);
    }

    /// <summary>GitHub #266: the finding's original hunk at the reviewed head, its new-side code lines without spacing.</summary>
    internal static IReadOnlySet<string> FlaggedLines(ReviewFinding finding) =>
        string.IsNullOrWhiteSpace(finding.Hunk)
            ? new HashSet<string>(StringComparer.Ordinal)
            : finding.Hunk.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Skip(1)
                .Where(r => r.Length > 1 && r[0] is '+' or ' ').Select(r => ReviewAuthorChange.Squash(r[1..])).Where(l => l.Length > 0)
                .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// GitHub #266: <paramref name="hunk"/> cut to <paramref name="max"/> characters around the finding: the rows with its anchor, the
    /// removed rows that are lines of its original hunk (<paramref name="flagged"/>) and the rows of its original range on the old side,
    /// widened both ways while it fits; rows left out are counted in a marker line. Returns the text and whether anything was cut.
    /// A hunk with none of those rows keeps its start.
    /// </summary>
    internal static (string Text, bool Clipped) Excerpt(AuthorHunk hunk, int? lineStart, int? lineEnd, string squashedAnchor, IReadOnlySet<string> flagged, int max)
    {
        if (hunk.Text.Length <= max)
            return (hunk.Text, false);
        var all = hunk.Text.Split('\n');
        var header = all[0];
        var body = all[1..];
        var focus = new List<int>();
        var old = hunk.OldStart;
        for (var i = 0; i < body.Length; i++)
        {
            var row = body[i];
            var marker = row.Length == 0 ? ' ' : row[0];
            var squashed = row.Length > 1 ? ReviewAuthorChange.Squash(row[1..]) : "";
            var oldSide = marker is ' ' or '-';
            if (marker is '+' or '-' or ' ' && squashed.Length > 0
                && (squashedAnchor.Length > 0 && squashed.Contains(squashedAnchor, StringComparison.Ordinal)
                    || marker == '-' && flagged.Contains(squashed)
                    || oldSide && lineStart is { } start && old >= start && old <= (lineEnd ?? start)))
                focus.Add(i);
            if (oldSide)
                old++;
        }

        var (from, to) = focus.Count > 0 ? (focus.Min(), focus.Max()) : (0, 0);
        var budget = max - header.Length - 100;
        var used = Enumerable.Range(from, to - from + 1).Sum(Cost);
        if (used > budget)
        {
            // The focused rows alone are too long: keep their start.
            (to, used) = (from, Cost(from));
            while (to + 1 < body.Length && used + Cost(to + 1) <= budget)
                used += Cost(++to);
        }
        else
        {
            for (var grew = true; grew;)
            {
                grew = false;
                if (from > 0 && used + Cost(from - 1) <= budget)
                    (used, grew) = (used + Cost(--from), true);
                if (to + 1 < body.Length && used + Cost(to + 1) <= budget)
                    (used, grew) = (used + Cost(++to), true);
            }
        }

        var text = new StringBuilder(header);
        if (from > 0)
            text.Append('\n').Append("... (").Append(from).Append(" lines of this hunk left out) ...");
        for (var i = from; i <= to; i++)
            text.Append('\n').Append(body[i]);
        if (to < body.Length - 1)
            text.Append('\n').Append("... (").Append(body.Length - 1 - to).Append(" lines of this hunk left out) ...");
        var result = text.ToString();
        return (result.Length <= max ? result : Clip(result, max), true);

        int Cost(int i) => body[i].Length + 1;
    }

    /// <summary>
    /// Related files the author changed: the finding file's test file, files its body or title names, and up to
    /// <see cref="MaxSymbolTests"/> test files whose added lines name a <see cref="SymbolIdentifiers"/> symbol.
    /// A later symbol-test match sets <see cref="FixEvidence.Truncated"/>.
    /// </summary>
    internal static (IReadOnlyList<string> Paths, IReadOnlySet<string> SymbolTests, bool Truncated) RelatedFiles(
        ReviewFinding finding, IReadOnlyList<AuthorCommitChange> commits)
    {
        var related = new List<string>();
        var symbolTests = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;
        var symbols = SymbolIdentifiers(finding);
        var name = Path.GetFileNameWithoutExtension(finding.FilePath);
        var named = PathLike().Matches($"{finding.Title}\n{finding.Body}").Select(m => m.Value.Replace('\\', '/')).ToList();
        var changedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var commit in commits)
        {
            foreach (var path in commit.Sections.Keys)
                changedPaths.Add(path);
        }

        foreach (var path in changedPaths.Order(StringComparer.Ordinal))
        {
            if (string.Equals(path, finding.FilePath, StringComparison.Ordinal))
                continue;
            var other = Path.GetFileNameWithoutExtension(path);
            var isTest = name.Length > 0 && (string.Equals(other, name + "Tests", StringComparison.OrdinalIgnoreCase)
                || string.Equals(other, name + "Test", StringComparison.OrdinalIgnoreCase)
                || string.Equals(other, name + ".test", StringComparison.OrdinalIgnoreCase)
                || string.Equals(other, name + ".spec", StringComparison.OrdinalIgnoreCase)
                || string.Equals(other, name + "_test", StringComparison.OrdinalIgnoreCase)
                || string.Equals(other, "test_" + name, StringComparison.OrdinalIgnoreCase));
            var fileName = Path.GetFileName(path);
            var isNamed = named.Any(n => n.EndsWith(path, StringComparison.OrdinalIgnoreCase) || path.EndsWith(n, StringComparison.OrdinalIgnoreCase)
                || (fileName.Length >= 5 && string.Equals(Path.GetFileName(n), fileName, StringComparison.OrdinalIgnoreCase)));
            var symbolTest = false;
            if (ReviewFileClassifier.Default.Classify(path) == ReviewFileClass.Test && AddedLineHasSymbol(commits, path, symbols))
            {
                if (symbolTests.Count >= MaxSymbolTests)
                    truncated = true;
                else
                {
                    symbolTests.Add(path);
                    symbolTest = true;
                }
            }

            if (isTest || isNamed || symbolTest)
                related.Add(path);
        }

        return (related, symbolTests, truncated);
    }

    /// <summary>
    /// Identifiers from the title, body and anchor. A backticked identifier counts at length 2. Any other identifier
    /// counts at length 4 when it contains <c>_</c> or both a lower-case and an upper-case letter. At most
    /// <see cref="MaxSymbols"/>, longest kept, earlier occurrence breaking a tie.
    /// </summary>
    internal static IReadOnlyList<string> SymbolIdentifiers(ReviewFinding finding)
    {
        var text = $"{finding.Title}\n{finding.Body}\n{finding.Anchor}";
        var hits = new List<(string Id, int Index)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Backticked().Matches(text))
        {
            var id = match.Groups[1].Value;
            if (id.Length >= 2 && seen.Add(id))
                hits.Add((id, match.Index));
        }

        foreach (Match match in Ident().Matches(text))
        {
            var id = match.Value;
            if (seen.Contains(id) || id.Length < 4 || (!id.Contains('_') && !IsMixedCase(id)))
                continue;
            seen.Add(id);
            hits.Add((id, match.Index));
        }

        return hits.OrderByDescending(hit => hit.Id.Length).ThenBy(hit => hit.Index).Take(MaxSymbols).Select(hit => hit.Id).ToList();
    }

    /// <summary>The lines a verdict may cite: symbol-test added lines, then the finding file's added lines newest commit first, then its anchor.</summary>
    private static IReadOnlyList<string> Citations(ReviewFinding finding, FixEvidence evidence)
    {
        var lines = new List<string>();
        // GitHub #326: where the flagged line moved to comes first.
        if (evidence.MovedTo is { } movedTo)
            lines.Add(movedTo);
        var symbols = SymbolIdentifiers(finding);
        foreach (var hunk in evidence.Hunks)
        {
            if (hunk.Path == finding.FilePath)
                continue;
            foreach (var (line, text) in Parse(hunk).AddedLines())
            {
                if (text.Trim().Length == 0 || !symbols.Any(symbol => HasToken(text, symbol)))
                    continue;
                var label = $"{hunk.Path}:{line}";
                if (!lines.Contains(label))
                    lines.Add(label);
            }
        }

        foreach (var hunk in evidence.Hunks.Where(h => h.Path == finding.FilePath).Reverse())
        {
            foreach (var (line, text) in Parse(hunk).AddedLines())
            {
                var label = $"{hunk.Path}:{line}";
                if (text.Trim().Length > 0 && !lines.Contains(label))
                    lines.Add(label);
            }
        }

        if (evidence.Anchor.Line is { } at && !lines.Contains($"{finding.FilePath}:{at}"))
            lines.Add($"{finding.FilePath}:{at}");
        return lines.Take(MaxCitations).ToList();
    }

    private static bool AddedLineHasSymbol(IReadOnlyList<AuthorCommitChange> commits, string path, IReadOnlyList<string> symbols)
    {
        if (symbols.Count == 0)
            return false;
        foreach (var commit in commits)
        {
            foreach (var hunk in commit.Hunks(path))
            {
                foreach (var (_, text) in hunk.AddedLines())
                {
                    if (symbols.Any(symbol => HasToken(text, symbol)))
                        return true;
                }
            }
        }

        return false;
    }

    // A command may arrive before the next thread sync. Read only unambiguous author claims here:
    // no reply classification calls, dispute settlement, thread imports or other sync side effects.
    private static async Task ReadPendingClaimsAsync(ICodeHost host, CodeHostTarget target, IReadOnlyList<ReviewFinding> findings,
        Dictionary<ReviewFinding, string> settled, Func<string, bool> isAuthor, CancellationToken ct)
    {
        var own = findings.Where(f => !f.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase)).ToList();
        var missing = own.Where(f => f.Status is ReviewFindingStatus.Accepted or ReviewFindingStatus.Deferred && !settled.ContainsKey(f)).ToHashSet();
        if (missing.Count == 0)
            return;
        if (missing.Any(f => f.ExternalCommentId is not null))
        {
            var threads = await host.ListReviewThreadsAsync(target, ct);
            foreach (var (finding, comment) in ReviewThreadSync.PendingReplies(own, threads))
                if (missing.Contains(finding) && isAuthor(comment.AuthorLogin) && !IsBot(comment.AuthorLogin)
                    && ReviewReplyIntents.FixClaimWithSha(comment.Body, finding.Key) is { } claim)
                    settled[finding] = claim;
        }
        if (missing.All(settled.ContainsKey))
            return;
        var since = missing.Where(f => !settled.ContainsKey(f)).Min(f => CommentSince(f.CreatedAt));
        var comments = await host.ListPrConversationCommentsAsync(target, since, ct);
        if (comments.Capped)
            throw new IncompleteFixHistoryException();
        foreach (var comment in comments.Where(c => c.PrNumber == target.PrNumber))
            Take(comment.AuthorLogin, comment.CreatedAt, comment.Body);
        if (!missing.All(settled.ContainsKey))
            foreach (var review in await host.ListSubmittedReviewsAsync(target, ct))
                if (review.PrNumber == target.PrNumber)
                    Take(review.AuthorLogin, review.SubmittedAt, review.Body);

        void Take(string author, DateTime at, string body)
        {
            if (IsBot(author) || !isAuthor(author))
                return;
            foreach (var statement in ReviewConversationReplies.Statements(body))
            {
                if (ReviewConversationReplies.IsCommand(statement) || ReviewReplyIntents.FixClaimWithSha(statement) is not { } claim
                    || ReviewConversationReplies.Bind(statement, own) is not { Ambiguous: false } bound)
                    continue;
                foreach (var finding in bound.Findings.Where(f => missing.Contains(f) && at >= f.CreatedAt))
                    settled[finding] = claim;
            }
        }
    }

    private static string? ThreadClaim(ReviewFinding finding)
    {
        foreach (var ev in finding.Events.OrderBy(e => e.CreatedAt))
        {
            if (IsBot(ev.ActorLogin) || ReviewReplyIntents.FixClaimWithSha(ev.Text, finding.Key) is not { } claim)
                continue;
            return Clip(claim, 300);
        }

        return null;
    }

    private static string? CommentClaim(ReviewFinding finding, IReadOnlyList<CodeHostConversationComment> comments, int? prNumber)
    {
        var symbols = SymbolIdentifiers(finding);
        foreach (var comment in comments)
        {
            if (prNumber is not int pr || comment.PrNumber != pr)
                continue;
            if (IsBot(comment.AuthorLogin) || ReviewReplyIntents.FixClaimWithSha(comment.Body, finding.Key) is not { } claim)
                continue;
            if (HasToken(comment.Body, finding.Key)
                || (finding.FilePath.Length > 0 && comment.Body.Contains(finding.FilePath, StringComparison.Ordinal))
                || symbols.Any(symbol => HasToken(comment.Body, symbol)))
                return Clip(claim, 300);
        }

        return null;
    }

    private static FixEvidence WithClaim(FixEvidence evidence, string claim)
    {
        var replies = new List<string>(MaxReplies) { claim };
        foreach (var reply in evidence.Replies)
        {
            if (replies.Count == MaxReplies)
                break;
            if (reply.Contains(claim, StringComparison.Ordinal))
                continue;
            replies.Add(reply);
        }

        return evidence with { Replies = replies };
    }

    private static bool IsBot(string? login) =>
        string.Equals(login, ReviewWalk.BotLogin, StringComparison.Ordinal)
        || (login?.EndsWith("[bot]", StringComparison.Ordinal) ?? false);

    private static DateTime CommentSince(DateTime created)
    {
        if (created == default)
            return DateTime.UnixEpoch;
        return created.Kind switch
        {
            DateTimeKind.Utc => created,
            DateTimeKind.Local => created.ToUniversalTime(),
            _ => DateTime.SpecifyKind(created, DateTimeKind.Utc),
        };
    }

    private static bool HasToken(string text, string token)
    {
        if (token.Length == 0 || text.Length < token.Length)
            return false;
        var index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            var before = index == 0 || !IsIdentChar(text[index - 1]);
            var end = index + token.Length;
            var after = end >= text.Length || !IsIdentChar(text[end]);
            if (before && after)
                return true;
            index++;
        }

        return false;
    }

    private static bool IsIdentChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static bool IsMixedCase(string id)
    {
        var lower = false;
        var upper = false;
        foreach (var c in id)
        {
            if (char.IsAsciiLetterLower(c))
                lower = true;
            else if (char.IsAsciiLetterUpper(c))
                upper = true;
            if (lower && upper)
                return true;
        }

        return false;
    }

    private static AuthorHunk Parse(FixEvidenceHunk hunk) => ReviewAuthorChange.Hunks(hunk.Path, hunk.Text).FirstOrDefault()
        ?? new AuthorHunk(hunk.Path, 0, 0, 0, 0, hunk.Text);

    /// <summary>The commit and line a verdict cites: the model's line when it named one, else the anchor hunk's first added line.</summary>
    private static (string? Commit, string? Citation) Cite(ReviewFinding finding, FixEvidence evidence, AuthorChange change, string? cited,
        IReadOnlyList<string> citations, string verdict)
    {
        var own = evidence.Hunks.Where(h => h.Path == finding.FilePath).ToList();
        if (cited is not null)
        {
            var at = own.LastOrDefault(h => Parse(h).AddedLines().Any(l => $"{h.Path}:{l.Line}" == cited));
            return (at?.Commit ?? Latest(), cited);
        }

        if (verdict == FixVerifyVerdicts.NotFixed && evidence.Anchor.Line is { } line)
            return (Latest(), $"{finding.FilePath}:{line}");
        var anchorHunk = own.LastOrDefault(h => h.Tag == "anchor") ?? own.LastOrDefault();
        var added = anchorHunk is null ? null : Parse(anchorHunk).AddedLines().Where(l => l.Text.Trim().Length > 0).Select(l => (int?)l.Line).FirstOrDefault();
        return (anchorHunk?.Commit ?? Latest(), added is { } first ? $"{anchorHunk!.Path}:{first}" : citations.FirstOrDefault());

        string? Latest() => evidence.Hunks.LastOrDefault()?.Commit ?? (change.Method == "range" ? null : evidence.Commits.LastOrDefault()?.Sha);
    }

    private const string RequestNotSeen = "The fix requested";

    /// <summary>Sets the finding's status and adds its bot event for the verdict; an event already given at this head is not repeated.</summary>
    /// <remarks>
    /// GitHub #146: for a person's unconfirmed <c>Fixed</c> (<paramref name="claim"/>), fixed and outdated confirm it with a bot
    /// <c>Fixed</c> event (finding sync resolves the thread); partly and not fixed reject it: the finding is reopened with a reply
    /// that names who claimed the fix. An untouched or unverified claim stays <c>Fixed</c>, unconfirmed, for the next check.
    /// GitHub #66: an unverified answer at or above <c>ReplyMinConfidence</c> (with <c>ReplyOnUnverified</c>) is a thread reply worded by
    /// the way it leaned, and leaves the finding's state as it is; a lower one is a note on the finding only. When the flagged line moved
    /// or changed, every reply ends with where the code is now (<see cref="Moved"/>). Returns the verdict with
    /// <see cref="FixVerdict.Detail"/>, the line the round summary lists for a finding with no thread.
    /// </remarks>
    private FixVerdict Apply(ReviewFinding finding, FixVerdict verdict, string head, bool claim, bool pushed, Action<ReviewFinding, ReviewFindingEvent> addEvent)
    {
        var at = verdict.Citation is { } c ? $" at `{c}`" : "";
        var model = verdict.Model is { } m ? $", {m}" : "";
        var by = verdict.Confidence is { } p ? $"Antiphon's fix check, p={p:0.00}{model}" : "Antiphon's fix check";
        var commit = verdict.Commit is { } sha ? $"`{ReviewIntake.Short(sha)}`" : $"`{ReviewIntake.Short(head)}`";
        var who = claim ? ReviewRoundsPolicy.ClaimedBy(finding) : "the author";
        var headShort = $"`{ReviewIntake.Short(head)}`";
        var moved = Moved(finding, verdict, head);
        // The summary's line links the new location in place of the citation; a thread reply adds a sentence saying the line changed.
        var linkedAt = moved is { } newPlace ? $" at {newPlace.Shown}" : at;
        // GitHub #266: a gone line has no "now": the location is only the line the check cited.
        var gone = verdict.Evidence?.Anchor.State == "gone";
        var movedNote = moved is not { } mv ? ""
            : gone ? $" This thread's line is no longer in the file; the line the check cited is {mv.Shown}."
            : $" This thread's line has changed since it was posted; the code is now at {mv.Shown}.";
        string? detail = null;
        var disputed = finding.Status == ReviewFindingStatus.Disputed;
        var settled = finding.Status is ReviewFindingStatus.Accepted or ReviewFindingStatus.Deferred;
        // GitHub #254: a trusted person already agreed with the finding, or deferred it, and it is still open (a blocker, or the quiet
        // AcceptedReply policy): "still present" is a note on the finding, not a reply that repeats what they know.
        var acknowledged = disputed || settled ? null : ReviewReplyEffects.Acknowledgement(finding);
        var answered = acknowledged?.Intent == ReviewReplyIntent.Deferred ? "deferred it" : "agreed with it";
        // GitHub #266 point 5, opt-in: an outdated lean below the bar on a gone line is advice that no longer blocks (never a blocker,
        // a bypass finding or a person's claim); a later answer another way takes the flag back, an untouched or unanswered check keeps it.
        var outdatedLeanAdvice = settings.OutdatedLeanAdvice && gone && !claim && !settled
            && verdict is { Verdict: FixVerifyVerdicts.Unverified, Leaning: FixVerifyVerdicts.Outdated, Confidence: { } leanP } && leanP >= settings.ReplyMinConfidence
            && finding.Severity != ReviewSeverity.Blocker && !finding.BypassesRoundBar;
        if (outdatedLeanAdvice && !ReviewRoundsPolicy.IsOutdatedLean(finding))
            finding.Flags = [.. finding.Flags, ReviewRoundsPolicy.OutdatedLeanFlag];
        else if (!outdatedLeanAdvice && verdict.Confidence is not null && ReviewRoundsPolicy.IsOutdatedLean(finding))
            finding.Flags = [.. finding.Flags.Where(f => f != ReviewRoundsPolicy.OutdatedLeanFlag)];
        // GitHub #384: partly fixed stays on the finding until a check says otherwise; an answer that leans another way leaves it.
        var partly = verdict.Verdict == FixVerifyVerdicts.Partly || verdict.Leaning == FixVerifyVerdicts.Partly && verdict.Confidence >= settings.ReplyMinConfidence;
        if (partly && !settled)
        {
            finding.PartlyFixed = true;
            verdict = verdict with { Remaining = finding.Remaining };
        }
        else if (verdict.Verdict is FixVerifyVerdicts.Fixed or FixVerifyVerdicts.NotFixed or FixVerifyVerdicts.Outdated)
        {
            (finding.PartlyFixed, finding.Remaining) = (false, null);
        }

        var left = finding.Remaining ?? finding.Title;
        var staysOpen = settled ? $"the finding stays {finding.Status}"
            : outdatedLeanAdvice ? "the finding stays open as advice and no longer blocks" : "the finding stays open";
        switch (verdict.Verdict)
        {
            case FixVerifyVerdicts.Fixed when verdict.Provider == RuleProvider:
                finding.Status = ReviewFindingStatus.Fixed;
                finding.UpdatedAt = now();
                detail = verdict.Note;
                Event(ReviewFindingAction.Fixed, $"{who} marked this fixed, and {verdict.Note} (Antiphon's fix check, no model call).", reply: true);
                break;
            case FixVerifyVerdicts.Fixed:
                finding.Status = ReviewFindingStatus.Fixed;
                finding.UpdatedAt = now();
                detail = $"in {commit}{linkedAt}";
                Event(ReviewFindingAction.Fixed, $"In {commit}{at} ({by}).{movedNote}", reply: true);
                break;
            case FixVerifyVerdicts.Exempted:
            {
                // GitHub #386: the exception is a person's decision, so the finding is not closed here, and a Fixed is taken back.
                if (claim)
                {
                    finding.Status = ReviewFindingStatus.Open;
                    finding.UpdatedAt = now();
                }

                var next = settled ? staysOpen : disputed ? "the dispute settles it" : "answer \"by design\" to record the exception";
                detail = $"{verdict.Note}, not fixed";
                Event(ReviewFindingAction.Reply, $"{(claim ? $"Reopened: {who} marked this fixed, but it is" : "Not fixed:")} {verdict.Note}; "
                    + $"`{finding.FilePath}` itself is unchanged. {char.ToUpperInvariant(next[0])}{next[1..]}.", reply: true);
                break;
            }
            case FixVerifyVerdicts.NotFixed or FixVerifyVerdicts.Partly when settled:
                detail = verdict.Verdict == FixVerifyVerdicts.Partly ? "only partly fixed" : "still present";
                Event(ReviewFindingAction.Reply, $"Checked the claimed fix at {headShort}: {detail}. The finding stays {finding.Status}.", reply: true);
                break;
            case FixVerifyVerdicts.Partly when claim:
                finding.Status = ReviewFindingStatus.Open;
                finding.UpdatedAt = now();
                detail = $"only partly fixed in {commit}{linkedAt}; still open: {left}";
                Event(ReviewFindingAction.Reply, $"Reopened: {who} marked this fixed, but it is only partly fixed in {commit}{at}; still open: {left} ({by}).{movedNote}",
                    reply: true);
                break;
            case FixVerifyVerdicts.Partly:
                detail = $"partly fixed in {commit}{linkedAt}; still open: {left}";
                Event(ReviewFindingAction.Reply, $"Partly fixed in {commit}{at}; still open: {left} ({by}).{movedNote}", reply: true);
                break;
            case FixVerifyVerdicts.NotFixed when claim:
                finding.Status = ReviewFindingStatus.Open;
                finding.UpdatedAt = now();
                detail = $"still present at {headShort}{linkedAt}";
                Event(ReviewFindingAction.Reply, $"Reopened: {who} marked this fixed, but it is still present at {headShort}{at} ({by}).{movedNote}", reply: true);
                break;
            case FixVerifyVerdicts.NotFixed when disputed:
                // GitHub #228: the author disputes this finding; a "still present" reply would read as a rebuttal that ignores the reply.
                // The dispute is settled by the adjudicator or a person, so the verdict is a note on the finding only.
                detail = $"still present at {headShort}{linkedAt} (disputed: the dispute settles it)";
                Event(ReviewFindingAction.Reply,
                    $"Still present at {headShort}{at} ({by}); not replied on the thread: the finding is disputed, so the dispute settles it.", reply: false);
                break;
            case FixVerifyVerdicts.NotFixed when acknowledged is not null:
                detail = $"still present at {headShort}{linkedAt} ({acknowledged.ActorLogin} {answered})";
                Event(ReviewFindingAction.Reply,
                    $"Still present at {headShort}{at} ({by}); not replied on the thread: {acknowledged.ActorLogin} {answered}, so a reply "
                    + "would repeat what they already know.", reply: false);
                break;
            case FixVerifyVerdicts.NotFixed:
                detail = $"still present at {headShort}{linkedAt}";
                Event(ReviewFindingAction.Reply, $"Still present at {headShort}{at} after the author's change ({by}).{movedNote}", reply: true);
                break;
            case FixVerifyVerdicts.Outdated when claim || settled:
                // The person said fixed and the code it is about is gone: confirmed, so the thread is resolved.
                finding.Status = ReviewFindingStatus.Fixed;
                finding.UpdatedAt = now();
                detail = $"outdated at {headShort}: {verdict.Note ?? "the code it is about is gone"}";
                Event(ReviewFindingAction.Fixed,
                    $"Outdated at {headShort}: {verdict.Note ?? "the code it is about is gone"}; {who} marked it fixed ({by}).", reply: true);
                break;
            case FixVerifyVerdicts.Outdated:
                finding.Status = ReviewFindingStatus.Outdated;
                finding.UpdatedAt = now();
                detail = $"outdated at {headShort}: {verdict.Note ?? "the code it is about is gone"}";
                Event(ReviewFindingAction.Reply, $"Outdated at {headShort}: {verdict.Note ?? "the code it is about is gone"}.", reply: true);
                break;
            case FixVerifyVerdicts.Unverified when verdict.Confidence is { } leanedAt && verdict.Leaning is { } leaning
                && settings.ReplyOnUnverified && leanedAt >= settings.ReplyMinConfidence
                && !((disputed || acknowledged is not null) && leaning == FixVerifyVerdicts.NotFixed):
            {
                // GitHub #66: judged, but below the bar: a reply worded by the way it leaned, and the finding's state is left alone.
                var (lead, shortLead, what) = leaning switch
                {
                    FixVerifyVerdicts.Fixed => ("Looks addressed, not confirmed", "looks addressed", $"changed in {commit}"),
                    FixVerifyVerdicts.Partly => ("Possibly partly fixed, not confirmed", "possibly partly fixed", $"changed in {commit}"),
                    FixVerifyVerdicts.NotFixed => ("Probably not fixed", "probably not fixed", $"still present at {headShort}"),
                    _ => ("Possibly outdated, not confirmed", "possibly outdated", $"the code it is about may be gone at {headShort}"),
                };
                var rest = leaning == FixVerifyVerdicts.Partly && !settled ? $"; still open: {left}" : "";
                var keep = claim ? $"{who}'s Fixed stays unconfirmed until a later check"
                    : settled ? staysOpen
                    : leaning == FixVerifyVerdicts.Fixed ? "the finding stays open, and a person may resolve this thread" : staysOpen;
                // GitHub #266: "may be gone at <head> at <line>" read as the code being at that line; an outdated lean names the cited line apart.
                var outdatedLean = leaning is not (FixVerifyVerdicts.Fixed or FixVerifyVerdicts.Partly or FixVerifyVerdicts.NotFixed);
                var cited = !outdatedLean ? null
                    : moved is { } citedAt ? $" (the line it cited: {citedAt.Shown})"
                    : verdict.Citation is { } citation ? $" (the line it cited: `{citation}`)" : "";
                detail = $"{shortLead}, {what}{cited ?? linkedAt}{rest}";
                Event(ReviewFindingAction.Reply,
                    $"{lead} (p={leanedAt:0.00}, below the {settings.Threshold:0.00} bar): {what}{cited ?? at}{rest}; {keep} (Antiphon's fix check{model})."
                    + (outdatedLean ? "" : movedNote),
                    reply: true);
                break;
            }
            case FixVerifyVerdicts.Unverified when verdict.Confidence is not null:
                // A model that leaned one way below the reply floor leaves a note on the finding; no answer at all is recorded on the node only.
                Event(ReviewFindingAction.Reply, $"Fix not verified at {headShort}: {verdict.Note}; "
                    + (claim ? $"{who}'s Fixed stays unconfirmed" : staysOpen) + $" ({by}).", reply: false);
                break;
            // GitHub #383: someone asked for this fix and the push that followed does not touch the finding: said once per request.
            case FixVerifyVerdicts.Untouched when pushed && ReviewReplyClaims.PendingRequest(finding) is { } request
                && !finding.Events.Any(e => e.CreatedAt >= request.CreatedAt && e.ActorLogin == ReviewWalk.BotLogin && e.Text?.StartsWith(RequestNotSeen, StringComparison.Ordinal) == true):
                detail = $"the requested fix is not in {headShort}";
                Event(ReviewFindingAction.Reply, $"{RequestNotSeen}{(request.RequestedFrom is { } from ? $" from @{ReviewThreadSync.Bare(from)}" : "")} is not in {headShort}: "
                    + $"the push changes none of this finding's files; {staysOpen}.", reply: true);
                break;
        }

        if (settled && finding.Status != ReviewFindingStatus.Fixed)
            verdict = verdict with { RetainedStatus = finding.Status.ToString() };
        return detail is null ? verdict : verdict with { Detail = detail };

        void Event(ReviewFindingAction action, string text, bool reply) => AddBotEvent(finding, action, text, reply, now(), addEvent);
    }

    /// <summary>
    /// GitHub #66: where the code is now when the flagged line is no longer where its thread shows it (moved, reformatted, or edited
    /// away), so an outdated thread still points at it: the verdict's citation, else the anchor's new line, shown as a link to the
    /// file at the head when <see cref="BlobRoot"/> is set. Null when the line is unchanged, the state is unknown, or there is no line.
    /// </summary>
    private (string Location, string Shown)? Moved(ReviewFinding finding, FixVerdict verdict, string head)
    {
        if (verdict.Evidence?.Anchor is not { State: "moved" or "reformatted" or "gone" } anchor)
            return null;
        if (anchor.State is not "gone" && anchor.Line == finding.LineStart && verdict.Citation is null)
            return null;
        var location = verdict.Citation ?? (anchor.Line is { } line ? $"{finding.FilePath}:{line}" : null);
        if (location is null)
            return null;
        if (BlobRoot is null)
            return (location, $"`{location}`");
        var colon = location.LastIndexOf(':');
        var (path, lineText) = colon > 0 && int.TryParse(location[(colon + 1)..], out _) ? (location[..colon], location[(colon + 1)..]) : (location, null);
        return (location, $"[`{location}`]({BlobRoot}/blob/{head}/{path}{(lineText is null ? "" : $"#L{lineText}")})");
    }

    /// <summary>
    /// A bot event on the finding, once per text (the probability aside): with <paramref name="reply"/> and a thread, finding sync posts
    /// it there (a bot <c>Fixed</c> also resolves the thread); otherwise it is a note on the finding only.
    /// </summary>
    public static void AddBotEvent(ReviewFinding finding, ReviewFindingAction action, string text, bool reply, DateTime at,
        Action<ReviewFinding, ReviewFindingEvent> addEvent)
    {
        if (finding.Events.Any(e => e.ActorLogin == ReviewWalk.BotLogin && ReviewThreadVerdicts.RepeatKey(e.Text) == ReviewThreadVerdicts.RepeatKey(text)))
            return;
        var evt = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(),
            FindingId = finding.Id,
            Action = action,
            ActorLogin = ReviewWalk.BotLogin,
            ActorDisplayName = "Antiphon",
            Text = text,
            SyncState = reply && finding.ExternalCommentId is not null ? ReviewSyncState.Pending : ReviewSyncState.NotApplicable,
            CreatedAt = at,
        };
        finding.Events.Add(evt);
        if (evt.SyncState == ReviewSyncState.Pending)
            finding.SyncState = ReviewSyncState.Pending;
        addEvent(finding, evt);
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + " [truncated]";

    /// <summary>GitHub #266: <paramref name="text"/> within about <paramref name="max"/> characters, keeping its start and its last third (where a recommendation sits).</summary>
    internal static string HeadAndTail(string text, int max)
    {
        if (text.Length <= max)
            return text;
        var tail = max / 3;
        var head = max - tail;
        return $"{text[..head]} [... {text.Length - head - tail} characters left out ...] {text[^tail..]}";
    }
}
