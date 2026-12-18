using System.Text;

namespace Antiphon.Checkpoints;

/// <summary>
/// BuildConfinement's git reads (moved here from BuildConfinement.cs with the git seam, unchanged): each answered in
/// process by libgit2 where the layout allows it, else by a hardened git child, with the same commands, outputs and
/// refusal codes as before. The tool sees only the parsed answers (<see cref="ICheckpointGit"/>).
/// </summary>
internal static class ConfinementGitReads
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal readonly record struct GitResult(int Exit, string Stdout, string? Error);

    public static GitAnswer<string> TopLevel(string workingDirectory)
    {
        var repo = Git(workingDirectory, ["rev-parse", "--show-toplevel"]);
        if (repo.Error is not null || repo.Exit != 0 || string.IsNullOrWhiteSpace(repo.Stdout))
            return GitAnswer<string>.Refused(repo.Error ?? "git-toplevel");
        return GitAnswer<string>.Of(repo.Stdout.Trim());
    }

    public static GitAnswer<string> Head(string repository)
    {
        var head = Git(repository, ["rev-parse", "HEAD"]);
        if (head.Error is not null || head.Exit != 0 || string.IsNullOrWhiteSpace(head.Stdout))
            return GitAnswer<string>.Refused(head.Error ?? "git-head");
        return GitAnswer<string>.Of(head.Stdout.Trim());
    }

    public static GitAnswer<IReadOnlyDictionary<string, string>> IndexEntries(string repository)
    {
        var listed = Git(repository, ["ls-files", "-z", "-s"]);
        if (listed.Error is not null || listed.Exit != 0)
            return GitAnswer<IReadOnlyDictionary<string, string>>.Refused(listed.Error ?? "git-ls-files");
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var record in listed.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = record.IndexOf('\t');
            if (tab < 1 || tab >= record.Length - 1)
                return GitAnswer<IReadOnlyDictionary<string, string>>.Refused("index-record");
            entries[record[(tab + 1)..]] = record[..tab];
        }

        return GitAnswer<IReadOnlyDictionary<string, string>>.Of(entries);
    }

    public static GitAnswer<IReadOnlyList<string>> OtherPaths(string repository, bool ignored)
    {
        var listed = Git(repository, ignored
            ? ["ls-files", "-z", "--others", "--ignored", "--exclude-standard"]
            : ["ls-files", "-z", "--others", "--exclude-standard"]);
        if (listed.Error is not null || listed.Exit != 0)
            return GitAnswer<IReadOnlyList<string>>.Refused(listed.Error ?? "git-ls-files");
        return GitAnswer<IReadOnlyList<string>>.Of(listed.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries));
    }

    public static GitAnswer<IReadOnlyList<string>> DirtyTrackedPaths(string repository)
    {
        // In process, or git for a layout GitInProcess declines.
        if (InProcessStatus(repository) is { } dirty)
            return GitAnswer<IReadOnlyList<string>>.Of(dirty);
        var status = Git(repository, ["status", "--porcelain=v2", "-z", "--untracked-files=no"]);
        if (status.Error is not null || status.Exit != 0)
            return GitAnswer<IReadOnlyList<string>>.Refused(status.Error ?? "git-status");
        return ParseStatus(status.Stdout);
    }

    private static List<string>? InProcessStatus(string repository)
    {
        // The tracked paths status lists (renames as both paths, conflicts included), read in process; null for a
        // layout GitInProcess declines.
        if (!ToolLibGit2.Available) return null;
        try
        {
            return Antiphon.GitInProcess.InProcessGitStatus.StatusPaths(repository, untracked: false, agrees: AgreesWithGitChild)
                is { } dirty && !AnyLossyName(dirty) ? dirty.Order(StringComparer.Ordinal).ToList() : null;
        }
        catch (Exception ex) when (ex is LibGit2Sharp.LibGit2SharpException or IOException or UnauthorizedAccessException || ToolLibGit2.IsNativeUnavailable(ex))
        {
            return null;
        }
    }

    private static GitAnswer<IReadOnlyList<string>> ParseStatus(string text)
    {
        var parts = text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var paths = new List<string>();
        for (var i = 0; i < parts.Length; i++)
        {
            var entry = parts[i];
            var count = entry[0] switch { '1' => 9, '2' => 10, 'u' => 11, _ => 0 };
            if (count == 0) return GitAnswer<IReadOnlyList<string>>.Refused("status-record");
            var fields = entry.Split(' ', count);
            if (fields.Length != count || fields[^1].Length == 0) return GitAnswer<IReadOnlyList<string>>.Refused("status-record");
            paths.Add(fields[^1]);
            if (entry[0] == '2')
            {
                if (++i >= parts.Length) return GitAnswer<IReadOnlyList<string>>.Refused("status-rename");
                paths.Add(parts[i]);
            }
        }
        // Ordinal order, as the in-process answer lists them.
        return GitAnswer<IReadOnlyList<string>>.Of(paths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());
    }

    internal static GitResult Git(string workingDirectory, IReadOnlyList<string> args)
    {
        if (InProcessRead(workingDirectory, args) is { } answered)
            return answered;
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE" })
            psi.Environment.Remove(name);
        CheckpointProcessRunner.BytesResult result;
        try { result = CheckpointProcessRunner.RunBytes(psi, 30_000, true, Antiphon.GitInProcess.GitExecutable.Current); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        { return new GitResult(128, "", "git-unavailable"); }
        if (result.TimedOut) return new GitResult(128, "", "git-timeout");
        if (result.Exit != 0) return new GitResult(result.Exit, "", "git-failed");
        // CARD-1608: -z paths are raw UTF-8 bytes, read whatever the console code page. A replacement character would
        // rename a path and its content stamp would miss it, so invalid bytes fail closed (run-checkpoint.ps1's wording).
        try { return new GitResult(0, StrictUtf8.GetString(result.Stdout), null); }
        catch (DecoderFallbackException)
        {
            return new GitResult(128, "", args.Count > 0 && args[0] == "ls-files"
                ? "git-ls-files git output is not valid UTF-8 (a non-UTF-8 file name?)" : "git-encoding");
        }
    }

    /// <summary>
    /// The confinement's git reads answered in process by libgit2 (GitInProcess), so a confined build starts no
    /// git child for them: toplevel and HEAD as git prints them, the stage listing byte for byte, and the
    /// untracked and ignored path sets (each pinned against git by the LibGit2VsGit verdict tests; callers parse
    /// them into sets). Null for a layout GitInProcess declines (shallow, sparse, gitlinks, a split or version 3+
    /// index, per-worktree config, a subdirectory for toplevel), or when the user's default ignore file applies
    /// (<see cref="AgreesWithGitChild"/>): git answers those.
    /// </summary>
    private static GitResult? InProcessRead(string workingDirectory, IReadOnlyList<string> args)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory)) return null;
        if (!ToolLibGit2.Available) return null;
        try
        {
            switch (args)
            {
                case ["rev-parse", "--show-toplevel"] or ["rev-parse", "HEAD"]:
                    return Antiphon.GitInProcess.InProcessGitReads.TryAnswer(workingDirectory, args) is { ExitCode: 0 } exact
                        ? new GitResult(0, exact.Output, null) : null;
                case ["ls-files", "-z", "-s"]:
                    return Antiphon.GitInProcess.InProcessGitStatus.IndexListing(workingDirectory, stage: true) is { } listing
                        ? new GitResult(0, listing, null) : null;
                case ["ls-files", "-z", "--others", "--exclude-standard"]:
                case ["ls-files", "-z", "--others", "--ignored", "--exclude-standard"]:
                    return Antiphon.GitInProcess.InProcessGitStatus.OtherPaths(workingDirectory, ignored: args.Count == 5, agrees: AgreesWithGitChild) is { } paths
                        && !AnyLossyName(paths)
                        ? new GitResult(0, string.Concat(paths.Order(StringComparer.Ordinal).Select(path => path + "\0")), null) : null;
                default:
                    return null;
            }
        }
        catch (Exception ex) when (ex is LibGit2Sharp.LibGit2SharpException or IOException or UnauthorizedAccessException || ToolLibGit2.IsNativeUnavailable(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// libgit2's status names a path its bytes do not decode as UTF-8 with U+FFFD in it (CARD-1608): such a listing
    /// is not read in process, so git answers and its strict decode fails closed (git-encoding) instead of a renamed
    /// path being stamped absent. A real name containing U+FFFD goes to git too, which reads it correctly.
    /// </summary>
    private static bool AnyLossyName(IEnumerable<string> paths) => paths.Any(path => path.Contains((char)0xFFFD));

    /// <summary>
    /// The untracked, ignored and tracked-dirty path sets depend on ignore rules. libgit2 here reads only the
    /// repository's config, as the hardened git child does, but the child also reads the user's default ignore
    /// file: when that applies, git answers instead.
    /// </summary>
    private static bool AgreesWithGitChild(LibGit2Sharp.Configuration repositoryConfig) =>
        !Antiphon.GitInProcess.WorkTreeIdentity.UserDefaultIgnoreApplies(repositoryConfig);
}
