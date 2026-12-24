using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #371: what became of a person's earlier approval when the pull request was pushed to and reviewed again.</summary>
/// <param name="Action"><see cref="ReviewEarlierApproval.Kept"/> or <see cref="ReviewEarlierApproval.Withdrawn"/>.</param>
/// <param name="ApprovedHead">The head the person looked at. A kept approval keeps naming that one, so small pushes add up.</param>
/// <param name="Lines">Changed lines since that head; null when they could not be counted.</param>
/// <param name="Limit"><c>Review:Policy:SmallPushLines</c> when this was decided.</param>
/// <param name="Why">The reason, without the approver's name.</param>
public sealed record ReviewEarlierApprovalNote(string Login, string ApprovedHead, string Action, int? Lines, int Limit, string Why);

/// <summary>
/// GitHub #371: a small push keeps a person's approval. The push is still reviewed by the bot; what the rule saves is asking the person again.
/// It is off unless <c>Review:Policy:SmallPushLines</c> is set, and anything that cannot be measured asks again.
/// </summary>
public static partial class ReviewEarlierApproval
{
    public const string Kept = "kept";
    public const string Withdrawn = "withdrawn";
    public const string StickyReason = "an earlier round needed a human approval";
    public const int MaxSmallPushLines = 500;
    private const int MaxCommits = 10;
    private const int MaxCompared = 2_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // A finding's key (F3) is not a score: another finding is another reason (GitHub #381).
    [GeneratedRegex(@"(?<!\bF\d*)\d+(\.\d+)?")]
    private static partial Regex Number();

    /// <summary>The limit in force, or null when the rule is off.</summary>
    public static int? Limit(int? configured) => configured is > 0 ? configured : null;

    public static IEnumerable<string> Problems(string prefix, int? lines)
    {
        if (lines is < 0 or > MaxSmallPushLines)
            yield return $"{prefix}:SmallPushLines must be between 0 (off) and {MaxSmallPushLines}.";
    }

    public static string Serialize(ReviewEarlierApprovalNote note) => JsonSerializer.Serialize(note, Json);

    public static ReviewEarlierApprovalNote? Read(string? json)
    {
        try
        {
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ReviewEarlierApprovalNote>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>How a kept approval reads after the approver's name.</summary>
    public static string Via(ReviewEarlierApprovalNote note) => $" (kept from {ReviewIntake.Short(note.ApprovedHead)})";

    /// <summary>The gate's reason when the approval no longer counts.</summary>
    public static string WithdrawnReason(ReviewEarlierApprovalNote note) =>
        $"the approval by {note.Login} at {ReviewIntake.Short(note.ApprovedHead)} no longer covers this change: {note.Why}";

    /// <summary>
    /// What the last person's approval of this run is worth at the gate opening now; null when the rule is off or no person approved. It is kept
    /// only when the head moved by pushes alone, the change since is small, and nothing asks for a person that did not ask the last time.
    /// </summary>
    internal static async Task<ReviewEarlierApprovalNote?> EvaluateAsync(ReviewWalk walk, IReadOnlyList<string> reasons, CancellationToken ct)
    {
        var run = walk.Run;
        if (run.Subject.PrNumber is null || Limit(walk.Policy.ForRepo(run.Subject.Repo).Policy.SmallPushLines) is not { } limit
            || await walk.Store.LastDecidedGateAsync(walk.Key, ct) is not { Decision: ReviewGateDecision.Approve, UndoneAt: null, DecidedBy: { Length: > 0 } login } gate
            || gate.Iteration >= walk.Iteration.Iteration || ReviewHostApproval.DecidedGate(ReviewHostApproval.Read(gate.HostApprovalJson)))
            return null;

        var earlier = Read(gate.EarlierApprovalJson) is { Action: Kept } kept ? kept.ApprovedHead : null;
        var approvedHead = earlier ?? run.Iterations.FirstOrDefault(i => i.Iteration == gate.Iteration)?.HeadSha ?? "";
        var approvedBase = run.Iterations.Where(i => i.BaseSha is not null && Same(i.HeadSha, approvedHead)).MaxBy(i => i.Iteration)?.BaseSha;
        ReviewEarlierApprovalNote Note(string action, int? lines, string why) => new(login, approvedHead, action, lines, limit, why);

        if (approvedHead.Length == 0 || approvedBase is null)
            return Note(Withdrawn, null, "the approved commit is not known");
        if (run.Iterations.Any(i => i.Iteration > gate.Iteration && i.Trigger is not ("push" or "base-moved")))
            return Note(Withdrawn, null, "the review was asked for again");
        if (NewReason(gate.Reasons, reasons) is { } added)
            return Note(Withdrawn, null, $"there is a new reason to ask a person ({added})");
        if (await ReviewGatePermission.RefusalAsync(run.Subject.Host, run.Subject.Repo, login,
                walk.Services.GetRequiredService<IOptions<ReviewSettings>>().Value, walk.Services.GetService<IReviewRepoAccess>(), ct) is not null)
            return Note(Withdrawn, null, $"{login} may no longer approve here");

        int? lines;
        string? unknown;
        try
        {
            (lines, unknown) = await MeasureAsync(walk.Host, walk.Binding.Target, approvedBase, approvedHead, walk.WholeRange.BaseSha, walk.HeadSha, ct);
        }
        catch (CodeHostException ex)
        {
            (lines, unknown) = (null, $"the change since could not be read ({ex.Message})");
        }

        return lines is not { } count ? Note(Withdrawn, null, unknown ?? "the change since could not be measured")
            : count > limit ? Note(Withdrawn, count, $"{Counted(count)} changed since, and up to {limit} keep an approval")
            : Note(Kept, count, $"{Counted(count)} changed since, and up to {limit} keep an approval");
    }

    private static string Counted(int lines) => lines == 1 ? "1 line" : $"{lines} lines";

    /// <summary>
    /// The first reason that was not there when the person approved. Scores and counts in a reason move from round to round, so numbers are left
    /// out of the comparison. A part of the review that failed always counts: nobody has looked at that part of the push.
    /// </summary>
    internal static string? NewReason(IEnumerable<string> approved, IEnumerable<string> now)
    {
        var known = approved.Select(Key).ToHashSet(StringComparer.Ordinal);
        return now.FirstOrDefault(r => !r.StartsWith(StickyReason, StringComparison.Ordinal)
            && (!known.Contains(Key(r)) || r.Contains(" failed", StringComparison.Ordinal) || r.StartsWith("categorise did not answer", StringComparison.Ordinal)));

        static string Key(string reason) => Number().Replace(reason, "#");
    }

    /// <summary>
    /// The changed lines between two heads of one pull request, commits of the base left out: the larger of what the author's commits since
    /// changed and what differs between the pull request's own diffs. The second sees what a merge commit or a rebase would hide from the
    /// first. Null, with the reason, when a part cannot be counted in lines.
    /// </summary>
    internal static async Task<(int? Lines, string? Unknown)> MeasureAsync(ICodeHost host, CodeHostTarget target, string approvedBase, string approvedHead,
        string baseSha, string head, CancellationToken ct)
    {
        if (Same(approvedHead, head))
            return (0, null);
        var since = await ReviewAuthorChange.ComputeAsync(host, target, baseSha, approvedBase, approvedHead, head, MaxCommits, [], ct);
        if (since.Method is not ("interdiff" or "patch-id"))
            return (null, "the commits since could not be read one by one");
        var written = 0;
        foreach (var (path, section) in since.Commits.SelectMany(c => c.Sections))
        {
            var changed = Changed(path, section);
            if (changed.Count == 0 || Marks(section).Any(m => !IsWholeFile(m)))
                return (null, Uncountable(path));
            written += changed.Count;
        }

        // Without the pin the code host answers for the pull request's head now, whichever head is named.
        var pinned = target with { PinnedRange = true };
        var before = ReviewDiffAnchors.Sections(await host.GetDiffAsync(pinned, new CodeHostRange(approvedBase, approvedHead), ct));
        var after = ReviewDiffAnchors.Sections(await host.GetDiffAsync(pinned, new CodeHostRange(baseSha, head), ct));
        var differs = 0;
        foreach (var path in before.Keys.Union(after.Keys, StringComparer.Ordinal))
        {
            var (old, now) = (before.GetValueOrDefault(path), after.GetValueOrDefault(path));
            var (oldLines, newLines) = (Changed(path, old), Changed(path, now));
            var comparable = old is not null && now is not null
                ? Marks(old).SequenceEqual(Marks(now))
                : oldLines.Count + newLines.Count > 0 && Marks(old ?? now).All(IsWholeFile);
            if (!comparable)
                return (null, Uncountable(path));
            if (Distance(oldLines, newLines) is not { } distance)
                return (null, $"{path} changed too much to compare");
            differs += distance;
        }

        return (Math.Max(written, differs), null);

        static string Uncountable(string path) => $"{path} changed in a way that cannot be counted in lines";
    }

    /// <summary>The added and removed lines of one file's diff, in order.</summary>
    private static List<string> Changed(string path, string? section) => section is null ? []
        : ReviewAuthorChange.Hunks(path, section).SelectMany(h => h.Text.Split('\n').Skip(1)).Where(l => l.Length > 0 && l[0] is '+' or '-').ToList();

    /// <summary>What a file's diff says besides lines: a mode, a rename, a binary file (with its content's hash), a link or a submodule.</summary>
    private static List<string> Marks(string? section)
    {
        var header = (section ?? "").Split('\n').TakeWhile(l => !l.StartsWith("@@", StringComparison.Ordinal)).ToList();
        var whole = header.Any(l => l.StartsWith("Binary files ", StringComparison.Ordinal) || l.StartsWith("GIT binary patch", StringComparison.Ordinal))
            || header.Any(l => l.EndsWith(" 160000", StringComparison.Ordinal) || l.EndsWith(" 120000", StringComparison.Ordinal));
        return header.Where(l => l.StartsWith("new file mode ", StringComparison.Ordinal) || l.StartsWith("deleted file mode ", StringComparison.Ordinal)
            || l.StartsWith("old mode ", StringComparison.Ordinal) || l.StartsWith("new mode ", StringComparison.Ordinal)
            || l.StartsWith("rename ", StringComparison.Ordinal) || l.StartsWith("copy ", StringComparison.Ordinal)
            || whole && l.StartsWith("index ", StringComparison.Ordinal)).ToList();
    }

    /// <summary>A plain file added or deleted: its lines say everything.</summary>
    private static bool IsWholeFile(string mark) =>
        mark is "new file mode 100644" or "new file mode 100755" or "deleted file mode 100644" or "deleted file mode 100755";

    /// <summary>The lines taken out plus the lines put in to get from one list to the other; null when too much differs to work it out.</summary>
    internal static int? Distance(IReadOnlyList<string> from, IReadOnlyList<string> to)
    {
        var start = 0;
        while (start < from.Count && start < to.Count && from[start] == to[start])
            start++;
        var (a, b) = (from.Count, to.Count);
        while (a > start && b > start && from[a - 1] == to[b - 1])
            (a, b) = (a - 1, b - 1);
        var (n, m) = (a - start, b - start);
        if (n == 0 || m == 0)
            return n + m;
        if (n > MaxCompared || m > MaxCompared)
            return null;
        var previous = new int[m + 1];
        for (var i = 1; i <= n; i++)
        {
            var row = new int[m + 1];
            for (var j = 1; j <= m; j++)
                row[j] = from[start + i - 1] == to[start + j - 1] ? previous[j - 1] + 1 : Math.Max(previous[j], row[j - 1]);
            previous = row;
        }

        return n + m - 2 * previous[m];
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
