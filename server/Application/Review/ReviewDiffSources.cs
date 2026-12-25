namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #295: where a run read a range's diff (<see cref="Execution.ReviewWalk.DiffSourceOf"/>).</summary>
public static class ReviewDiffSources
{
    /// <summary>The pull request's own diff (GitHub <c>pulls/{n}</c>).</summary>
    public const string PullRequest = "pull-request";

    /// <summary>The host's diff of the range (a GitHub compare for a recheck or pinned range, a local repo's <c>git diff</c>).</summary>
    public const string Host = "host";

    /// <summary>GitHub's <c>compare/{base}...{head}</c>, read because the pull request diff was refused as too large.</summary>
    public const string Compare = "compare";

    /// <summary>GitHub #296: rebuilt from the changed-file list's per-file patches.</summary>
    public const string Patches = "patches";

    /// <summary>The server's git mirror (or the repo's configured local path), read because the host refused the diff.</summary>
    public const string Mirror = "mirror";

    /// <summary>Nothing rendered it: the reviewers work from the file list.</summary>
    public const string None = "none";

    /// <summary>GitHub #296: whether the host refused the diff, so the run read it elsewhere (or not at all).</summary>
    public static bool Refused(string? source) => source is Compare or Patches or Mirror or None;

    /// <summary>The most paths a diff warning names.</summary>
    public const int MaxNamed = 10;

    /// <summary>
    /// GitHub #296: the changed files that should have diff text and have none: not deleted, with added or removed lines (a binary file or a
    /// pure rename has none to give), and no section in <paramref name="sections"/>. In <paramref name="files"/> order.
    /// </summary>
    public static IReadOnlyList<string> WithoutText(IEnumerable<Interfaces.CodeHostChangedFile> files, IReadOnlyDictionary<string, string> sections) =>
        files.Where(f => f.Status != Interfaces.CodeHostFileStatus.Deleted && f.Additions + f.Deletions > 0 && !sections.ContainsKey(f.Path))
            .Select(f => f.Path).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// GitHub #296: the run warning for a diff the host refused, or one that has no text for some changed files; null when neither.
    /// </summary>
    public static string? Warning(string? source, IReadOnlyList<string> withoutText, int changed)
    {
        var lines = new List<string>();
        if (source == None)
            lines.Add("The code host refused the diff as too large and neither its file patches nor a git mirror could render it: reviewers "
                + "work from the file list, and findings cannot be placed on diff lines.");
        else if (Refused(source))
            lines.Add($"The code host refused the pull request diff as too large; the review read the diff {Note(source)}.");
        if (withoutText.Count > 0 && source != None)
            lines.Add($"The diff has no text for {withoutText.Count} of {changed} changed files: "
                + string.Join(", ", withoutText.Take(MaxNamed)) + (withoutText.Count > MaxNamed ? $" and {withoutText.Count - MaxNamed} more" : "")
                + "; findings on them cannot be placed on diff lines.");
        return lines.Count == 0 ? null : string.Join(" ", lines);
    }

    /// <summary>A readable note for a source other than the usual one, or null: "from compare (GitHub refused the pull request diff as too large)".</summary>
    public static string? Note(string? source) => source switch
    {
        Compare => "from compare (GitHub refused the pull request diff as too large)",
        Patches => "from the changed files' patches (the code host refused the diff as too large)",
        Mirror => "from the server's git mirror (the code host refused the diff as too large)",
        None => "none: the code host refused the diff as too large and neither its file patches nor a git mirror could render it",
        _ => null,
    };
}
