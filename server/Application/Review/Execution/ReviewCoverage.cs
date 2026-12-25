using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>GitHub #389: the part of the change no reviewer saw: the reason a person is needed, and the hunks it names.</summary>
public sealed record ReviewCoverageGap(string Reason, IReadOnlyList<ReviewCoverageHunk> Hunks);

/// <summary>
/// GitHub #389: lines added since the last reviewed head that no reviewer saw (<paramref name="Start"/> to <paramref name="End"/>, head
/// line numbers); <paramref name="Url"/> links them in the pull request's files view when the host has one.
/// </summary>
public sealed record ReviewCoverageHunk(string Path, int Start, int End, string? Url);

/// <summary>
/// GitHub #291: whether the PR's current change was reviewed before the bot may approve it. An iteration's own change was reviewed
/// when a reviewer that is not a shadow one reviewed it (its groups held a non-shadow group and its findings were collated), or when
/// simple-change rules explained it (GitHub #86). A delta that is relative to an earlier reviewed head (incremental, or an interdiff
/// after the base moved) reviewed only what changed since; the rest leans on that earlier iteration, which must be covered the same
/// way. A delta of 0 files (the same diff, after a base merge say) reviews nothing itself. A workflow with no grouping step reviews
/// with no model by design and is not checked.
/// GitHub #389: with <c>Review:Policy:Coverage:CarryOver</c> (on by default) a relative delta that only removes lines
/// (<see cref="RemovesOnly"/>) also reviews nothing itself: every line it leaves was in the earlier reviewed diff. When the current
/// round's own relative change is the gap, the reason names the lines added since the last reviewed head and the hunks are linked.
/// </summary>
public static class ReviewCoverage
{
    /// <summary>The most files the reason names; the hunks list holds at most <see cref="MaxHunks"/>.</summary>
    private const int MaxNamedFiles = 5;

    private const int MaxHunks = 20;

    /// <summary>Whether the workflow reviews with model reviewers at all.</summary>
    public static bool Applies(ReviewWalk walk) => walk.NodesOf(ReviewWorkflowSteps.GroupChecks).Count > 0;

    /// <summary>
    /// GitHub #389: whether a change only removes lines: it has files, and each is deleted or modified with lines removed and none
    /// added. A rename, a copy, an added file, a binary or mode-only change (no line counts) and a submodule move all count as new
    /// content.
    /// </summary>
    public static bool RemovesOnly(IReadOnlyList<CodeHostChangedFile> files) =>
        files.Count > 0 && files.All(f => f.Additions == 0 && f.GitLinkFromSha is null && f.GitLinkToSha is null
            && (f.Status == CodeHostFileStatus.Deleted || (f.Status == CodeHostFileStatus.Modified && f.Deletions > 0)));

    /// <summary>Why part of the change at the walk's head was never reviewed, or null when all of it was.</summary>
    public static async Task<string?> UnreviewedAsync(ReviewWalk walk, CancellationToken ct) => (await GapAsync(walk, ct))?.Reason;

    /// <summary>The part of the change at the walk's head that was never reviewed, or null when all of it was.</summary>
    public static async Task<ReviewCoverageGap?> GapAsync(ReviewWalk walk, CancellationToken ct)
    {
        if (!Applies(walk))
            return null;
        var scope = await walk.ScopeAsync(ct);
        var carryOver = walk.PolicyOrNull?.ForRepo(walk.Run.Subject.Repo).Policy.Coverage.CarryOver ?? true;
        var iteration = walk.Iteration.Iteration;
        var (files, relative, removesOnly) = (scope.Files.Count, scope.IsRelative, RemovesOnly(scope.Files));
        // Each hop moves to an earlier iteration, so the walk back ends.
        while (true)
        {
            var reviewsItself = files != 0 && !(carryOver && relative && removesOnly);
            if (reviewsItself && !Reviewed(walk, iteration))
                return iteration == walk.Iteration.Iteration && relative ? await AddedGapAsync(walk, scope, ct) : new(Reason(walk, iteration), []);
            if (!relative)
                return null;
            if (walk.PreviousReviewedIteration(iteration) is not { } previous)
                return new(Reason(walk, iteration), []);
            iteration = previous.Iteration;
            (files, relative, removesOnly) = RecordedScope(walk, iteration);
        }
    }

    private static string Reason(ReviewWalk walk, int iteration) =>
        $"no reviewer that is not a shadow one reviewed the change at {ReviewIntake.Short(walk.HeadSha)}"
        + (iteration == walk.Iteration.Iteration ? "" : $" (iteration {iteration}, which this round's delta leans on, was not reviewed either)");

    /// <summary>
    /// GitHub #389: the current round's own relative change was not reviewed: the lines it added since the last reviewed head, file by
    /// file, and those hunks. A moved-base interdiff names the files whose diff changed (its diff is those files' whole PR diff).
    /// </summary>
    private static async Task<ReviewCoverageGap> AddedGapAsync(ReviewWalk walk, DeltaScope scope, CancellationToken ct)
    {
        var since = scope.Range.SinceSha ?? scope.Interdiff?.PreviousHead;
        var head = ReviewIntake.Short(walk.HeadSha);
        var sinceText = since is null ? "the last reviewed head" : ReviewIntake.Short(since);
        if (!scope.Range.IsIncremental)
        {
            var changed = scope.Files.Select(f => f.Path).ToList();
            return new($"no reviewer that is not a shadow one reviewed the files whose diff changed since {sinceText} (at {head}): "
                + Named(changed), []);
        }

        var sections = ReviewDiffAnchors.Sections(await walk.DiffAsync(scope, ct));
        var hunks = new List<ReviewCoverageHunk>();
        var named = new List<string>();
        foreach (var file in scope.Files.Where(f => f.Status != CodeHostFileStatus.Deleted && !(f.Additions == 0 && f.Deletions > 0)))
        {
            var ranges = Ranges(ReviewDiffAnchors.ChangedHeadLines(sections.GetValueOrDefault(file.Path)));
            if (ranges.Count == 0)
            {
                named.Add($"{file.Path} ({Describe(file)})");
                continue;
            }

            named.Add($"{file.Path} lines {string.Join(", ", ranges.Select(r => r.Start == r.End ? $"{r.Start}" : $"{r.Start}-{r.End}"))}");
            foreach (var (start, end) in ranges)
                hunks.Add(new ReviewCoverageHunk(file.Path, start, end, HunkUrl(walk, file.Path, start)));
        }

        if (named.Count == 0)
            return new($"no reviewer that is not a shadow one reviewed the change at {head}, which only removed lines since {sinceText} "
                + "(Review:Policy:Coverage:CarryOver is off)", []);
        return new($"lines added since {sinceText} were not reviewed by a reviewer that is not a shadow one (at {head}): {Named(named)}",
            hunks.Take(MaxHunks).ToList());
    }

    private static string Describe(CodeHostChangedFile file) => file.Status switch
    {
        CodeHostFileStatus.Renamed => $"renamed from {file.PreviousPath ?? "another path"}",
        CodeHostFileStatus.Copied => $"copied from {file.PreviousPath ?? "another path"}",
        CodeHostFileStatus.Added => "added",
        _ when file.GitLinkToSha is not null => "submodule moved",
        _ => "changed, with no added text lines",
    };

    private static string Named(IReadOnlyList<string> items) =>
        string.Join("; ", items.Take(MaxNamedFiles))
            + (items.Count > MaxNamedFiles ? $"; and {items.Count - MaxNamedFiles} more {(items.Count - MaxNamedFiles == 1 ? "file" : "files")}" : "");

    /// <summary>Sorted head line numbers as runs of consecutive lines.</summary>
    private static List<(int Start, int End)> Ranges(IReadOnlyList<int> lines)
    {
        var ranges = new List<(int Start, int End)>();
        foreach (var line in lines.Order())
        {
            if (ranges.Count > 0 && line <= ranges[^1].End + 1)
                ranges[^1] = (ranges[^1].Start, Math.Max(line, ranges[^1].End));
            else
                ranges.Add((line, line));
        }

        return ranges;
    }

    /// <summary>GitHub's files-view anchor for a head line (<c>#diff-&lt;sha256 of the path&gt;R&lt;line&gt;</c>); null on other hosts.</summary>
    private static string? HunkUrl(ReviewWalk walk, string path, int line)
    {
        var subject = walk.Run.Subject;
        if (subject.Host != ReviewHost.GitHub || subject.Repo is not { } repo || !repo.Contains('/') || subject.PrNumber is not { } pr)
            return null;
        var anchor = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        return $"https://github.com/{repo}/pull/{pr}/files#diff-{anchor}R{line}";
    }

    /// <summary>A non-shadow reviewer group reviewed the iteration's change, or its simple-change rules explained it.</summary>
    private static bool Reviewed(ReviewWalk walk, int iteration)
    {
        if (ReviewWalk.Output<SimpleChangeOutput>(LatestIn(walk, "SimpleChange", iteration)) is { Simple: true })
            return true;
        return ReviewWalk.Output<GroupOutput>(LatestIn(walk, ReviewWorkflowSteps.GroupChecks, iteration)) is { } groups
            && groups.Groups.Any(g => !g.Shadow)
            && LatestIn(walk, ReviewWorkflowSteps.CollateFindings, iteration) is
                { Status: ReviewNodeStatus.Succeeded or ReviewNodeStatus.FailedContinued };
    }

    /// <summary>
    /// The file count delta recorded for an earlier iteration (-1 when it recorded none: it must then be reviewed itself), whether
    /// that scope was relative to an earlier head, and (GitHub #389) whether it only removed lines (false when it recorded nothing).
    /// </summary>
    private static (int Files, bool Relative, bool RemovesOnly) RecordedScope(ReviewWalk walk, int iteration) =>
        ReviewWalk.Output<DeltaRecord>(LatestIn(walk, "Delta", iteration)) is { } delta
            ? (delta.Files ?? -1, delta.Range?.IsIncremental == true || delta.Interdiff is not null, delta.RemovesOnly == true)
            : (-1, false, false);

    private static ReviewNodeExecution? LatestIn(ReviewWalk walk, string step, int iteration) =>
        walk.NodesOf(step).Select(id => walk.Latest(id, iteration: iteration)).OfType<ReviewNodeExecution>().MaxBy(n => n.Sequence);

    /// <summary>
    /// The parts of delta's output read here (the step writes range, interdiff and, since GitHub #291, files; since GitHub #389,
    /// removesOnly).
    /// </summary>
    private sealed record DeltaRecord(CodeHostRange? Range, System.Text.Json.JsonElement? Interdiff, int? Files, bool? RemovesOnly);
}
