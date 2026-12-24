using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

/// <summary>One hunk of a commit's diff: where it sits on each side and its text (the <c>@@</c> header included).</summary>
public sealed record AuthorHunk(string Path, int OldStart, int OldCount, int NewStart, int NewCount, string Text)
{
    /// <summary>The added lines with their line number at the commit.</summary>
    public IEnumerable<(int Line, string Text)> AddedLines()
    {
        var line = NewStart;
        foreach (var row in Text.Split('\n').Skip(1))
        {
            if (row.StartsWith('+'))
                yield return (line++, row[1..]);
            else if (row.StartsWith(' ') || row.Length == 0)
                line++;
        }
    }

    /// <summary>The hunk's code lines on both sides, without the <c>+</c>, <c>-</c> or space marker.</summary>
    public IEnumerable<string> CodeLines() => Text.Split('\n').Skip(1).Where(r => r.Length > 0 && r[0] is '+' or '-' or ' ').Select(r => r[1..]);
}

/// <summary>One of the author's commits and its own change, per file (a merge keeps only what the base side did not bring).</summary>
public sealed record AuthorCommitChange(string Sha, string Subject, bool Merge, IReadOnlyDictionary<string, string> Sections)
{
    public IEnumerable<AuthorHunk> Hunks(string path) =>
        Sections.TryGetValue(path, out var section) ? ReviewAuthorChange.Hunks(path, section) : [];

    /// <summary>True when the commit deletes <paramref name="path"/>.</summary>
    public bool Deletes(string path) =>
        Sections.TryGetValue(path, out var section) && section.Contains("\n+++ /dev/null", StringComparison.Ordinal);
}

/// <summary>
/// GitHub #115: the author's own change since a reviewed head. <see cref="Method"/> says how it was found: <c>interdiff</c> (the
/// PR's own commits after the reviewed head, merged-in base commits left out), <c>patch-id</c> (after a rebase, the commits whose
/// patch id no earlier commit had), <c>range</c> (one diff from the reviewed head, limited to the findings' files) or <c>none</c>.
/// </summary>
public sealed record AuthorChange(string Method, string Since, string Head, IReadOnlyList<AuthorCommitChange> Commits, string? Note,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Parents)
{
    public static AuthorChange None(string since, string head, string note) =>
        new("none", since, head, [], note, new Dictionary<string, IReadOnlyList<string>>());

    /// <summary>
    /// The commits after <paramref name="sha"/>: when it is one of the listed commits (or the head the listing started from), only
    /// the commits that do not have it as an ancestor; otherwise (an unlisted or rewritten head) every commit.
    /// </summary>
    public IReadOnlyList<AuthorCommitChange> After(string? sha)
    {
        if (sha is null || string.Equals(sha, Since, StringComparison.OrdinalIgnoreCase) || !Parents.ContainsKey(sha))
            return Commits;
        var before = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>([sha]);
        while (stack.TryPop(out var at))
        {
            if (!before.Add(at) || !Parents.TryGetValue(at, out var parents))
                continue;
            foreach (var parent in parents)
                stack.Push(parent);
        }

        return Commits.Where(c => !before.Contains(c.Sha)).ToList();
    }
}

/// <summary>
/// GitHub #115: works out the author's own change since a reviewed head through the code host (no shell of its own): the
/// commits on head and not on the reviewed head, along head's first-parent chain, so commits a merge of the base brought in are
/// left out. A merge on that chain is diffed against its PR-side (first) parent and keeps only the files the base side did not
/// change. When the reviewed head is not an ancestor (a rebase or force push), the PR's commits are matched to the earlier ones
/// by patch id. When the host lists no commits, or there are too many, one diff from the reviewed head is used, limited to the
/// files the caller names.
/// </summary>
public static partial class ReviewAuthorChange
{
    [GeneratedRegex(@"^@@ -(?<os>\d+)(?:,(?<oc>\d+))? \+(?<ns>\d+)(?:,(?<nc>\d+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeader();

    public static async Task<AuthorChange> ComputeAsync(ICodeHost host, CodeHostTarget target, string baseSha, string? sinceBase, string since,
        string head, int maxCommits, IReadOnlyCollection<string> fallbackFiles, CancellationToken ct)
    {
        if (string.Equals(since, head, StringComparison.OrdinalIgnoreCase))
            return AuthorChange.None(since, head, $"The head has not moved since {ReviewIntake.Short(since)}.");

        IReadOnlyList<CodeHostCommit>? listed;
        try
        {
            listed = await host.ListCommitsAsync(target, since, head, ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.InvalidRequest or CodeHostFailureKind.Unsupported)
        {
            listed = null;
        }

        if (listed is null)
            return await RangeAsync(host, target, baseSha, since, head, fallbackFiles, "the code host lists no commits", ct);

        var parents = listed.ToDictionary(c => c.Sha, c => c.Parents, StringComparer.OrdinalIgnoreCase);
        var chain = FirstParentChain(listed, head, since, out var reachedSince);
        try
        {
            if (reachedSince)
            {
                if (chain.Count > maxCommits)
                    return await RangeAsync(host, target, baseSha, since, head, fallbackFiles, $"{chain.Count} commits since the reviewed head", ct);
                var changes = await ReadAsync(host, target, baseSha, chain, ct);
                var merges = chain.Count(c => c.IsMerge);
                var skipped = listed.Count - chain.Count;
                var note = merges == 0 && skipped == 0
                    ? null
                    : $"{chain.Count} author commits ({merges} merges, each keeping only files the base side did not change); "
                        + $"{skipped} commits the merges brought in were left out";
                return new AuthorChange("interdiff", since, head, changes, note, parents);
            }

            return await RebasedAsync(host, target, baseSha, sinceBase, since, head, maxCommits, fallbackFiles, ct);
        }
        catch (CodeHostException ex) when (ex.Kind is not CodeHostFailureKind.RateLimited)
        {
            return await RangeAsync(host, target, baseSha, since, head, fallbackFiles, $"a commit could not be read ({ex.Message})", ct);
        }
    }

    /// <summary>After a rebase: the PR's own commits (first-parent chain from head down to the base) whose patch id no earlier commit had.</summary>
    private static async Task<AuthorChange> RebasedAsync(ICodeHost host, CodeHostTarget target, string baseSha, string? sinceBase, string since, string head,
        int maxCommits, IReadOnlyCollection<string> fallbackFiles, CancellationToken ct)
    {
        var current = await host.ListCommitsAsync(target, baseSha, head, ct);
        IReadOnlyList<CodeHostCommit>? earlier = null;
        try
        {
            earlier = await host.ListCommitsAsync(target, sinceBase ?? baseSha, since, ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.InvalidRequest)
        {
        }

        if (current is null || earlier is null)
            return await RangeAsync(host, target, baseSha, since, head, fallbackFiles, "the reviewed head is not reachable", ct);
        var mine = FirstParentChain(current, head, baseSha, out _);
        var before = FirstParentChain(earlier, since, sinceBase ?? baseSha, out _);
        if (mine.Count + before.Count > maxCommits * 2)
            return await RangeAsync(host, target, baseSha, since, head, fallbackFiles, $"{mine.Count} commits after a rebase", ct);

        var known = (await ReadAsync(host, target, baseSha, before.Where(c => !c.IsMerge).ToList(), ct))
            .Select(c => PatchId(c.Sections)).ToHashSet(StringComparer.Ordinal);
        var changes = await ReadAsync(host, target, baseSha, mine, ct);
        var fresh = changes.Where(c => c.Merge || !known.Contains(PatchId(c.Sections))).ToList();
        return new AuthorChange("patch-id", since, head, fresh,
            $"The reviewed head {ReviewIntake.Short(since)} is not an ancestor (a rebase); {changes.Count - fresh.Count} of {changes.Count} commits matched earlier ones by patch id",
            current.ToDictionary(c => c.Sha, c => c.Parents, StringComparer.OrdinalIgnoreCase));
    }

    private static async Task<AuthorChange> RangeAsync(ICodeHost host, CodeHostTarget target, string baseSha, string since, string head,
        IReadOnlyCollection<string> files, string why, CancellationToken ct)
    {
        string diff;
        try
        {
            diff = await host.GetDiffAsync(target, new CodeHostRange(baseSha, head, since), ct);
        }
        catch (CodeHostException ex) when (ex.Kind is not CodeHostFailureKind.RateLimited)
        {
            return AuthorChange.None(since, head, $"No change could be read since {ReviewIntake.Short(since)}: {ex.Message}");
        }

        var wanted = files.ToHashSet(StringComparer.Ordinal);
        var sections = ReviewDiffAnchors.Sections(diff).Where(s => wanted.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
        return new AuthorChange("range", since, head,
            [new AuthorCommitChange(head, $"{ReviewIntake.Short(since)}..{ReviewIntake.Short(head)}", false, sections)],
            $"One diff since {ReviewIntake.Short(since)}, limited to the findings' files ({why})", new Dictionary<string, IReadOnlyList<string>>());
    }

    /// <summary>Each commit's own diff; a merge's against its first parent, less the files its other parents' side changed.</summary>
    internal static async Task<List<AuthorCommitChange>> ReadAsync(ICodeHost host, CodeHostTarget target, string baseSha, IReadOnlyList<CodeHostCommit> commits,
        CancellationToken ct)
    {
        var changes = new List<AuthorCommitChange>();
        foreach (var commit in commits)
        {
            if (commit.Parents.Count == 0)
                continue;
            var prParent = commit.Parents[0];
            var sections = ReviewDiffAnchors.Sections(await host.GetDiffAsync(target, new CodeHostRange(baseSha, commit.Sha, prParent), ct));
            if (commit.IsMerge)
            {
                var baseSide = new HashSet<string>(StringComparer.Ordinal);
                foreach (var other in commit.Parents.Skip(1))
                {
                    foreach (var file in await host.ListChangedFilesAsync(target, new CodeHostRange(baseSha, other, prParent), ct))
                        baseSide.Add(file.Path);
                }

                sections = sections.Where(s => !baseSide.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
            }

            changes.Add(new AuthorCommitChange(commit.Sha, commit.Subject, commit.IsMerge, sections));
        }

        return changes;
    }

    /// <summary>
    /// The commits on <paramref name="head"/>'s first-parent chain, oldest first, down to <paramref name="stop"/> (left out).
    /// <paramref name="reached"/> says whether the chain ended at it, which makes it an ancestor of the head.
    /// </summary>
    public static List<CodeHostCommit> FirstParentChain(IReadOnlyList<CodeHostCommit> commits, string head, string stop, out bool reached)
    {
        var bySha = commits.GroupBy(c => c.Sha, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var chain = new List<CodeHostCommit>();
        reached = false;
        var at = head;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (bySha.TryGetValue(at, out var commit) && seen.Add(at))
        {
            chain.Add(commit);
            if (commit.Parents.Count == 0)
                break;
            at = commit.Parents[0];
            if (string.Equals(at, stop, StringComparison.OrdinalIgnoreCase))
            {
                reached = true;
                break;
            }
        }

        chain.Reverse();
        return chain;
    }

    /// <summary>
    /// A patch id in the spirit of <c>git patch-id --stable</c>: a hash of each file's path and its added and removed lines with
    /// whitespace taken out, so the same change at another place (after a rebase) has the same id.
    /// </summary>
    public static string PatchId(IReadOnlyDictionary<string, string> sections)
    {
        var text = new StringBuilder();
        foreach (var (path, section) in sections.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            text.Append("file ").Append(path).Append('\n');
            foreach (var line in section.Split('\n'))
            {
                if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal))
                    continue;
                if (line.Length > 0 && line[0] is '+' or '-')
                    text.Append(line[0]).Append(Squash(line[1..])).Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    /// <summary>The hunks of one file's diff section.</summary>
    public static IEnumerable<AuthorHunk> Hunks(string path, string section)
    {
        AuthorHunk? current = null;
        var text = new StringBuilder();
        foreach (var line in section.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (HunkHeader().Match(line) is { Success: true } header)
            {
                if (current is not null)
                    yield return current with { Text = text.ToString().TrimEnd('\n') };
                text.Clear().Append(line).Append('\n');
                current = new AuthorHunk(path, Number(header, "os", 0), Number(header, "oc", 1), Number(header, "ns", 0), Number(header, "nc", 1), "");
                continue;
            }

            if (current is not null && (line.Length == 0 || line[0] is '+' or '-' or ' ' or '\\'))
                text.Append(line).Append('\n');
        }

        if (current is not null)
            yield return current with { Text = text.ToString().TrimEnd('\n') };

        static int Number(Match match, string group, int fallback) =>
            match.Groups[group].Success && int.TryParse(match.Groups[group].Value, out var n) ? n : fallback;
    }

    public static string Squash(string line) => string.Concat(line.Where(c => !char.IsWhiteSpace(c)));
}
