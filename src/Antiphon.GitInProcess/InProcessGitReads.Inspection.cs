using Antiphon.Server.Application.Dtos;
using LibGit2Sharp;

namespace Antiphon.GitInProcess;

/// <summary>
/// The completed-card removal proof's remaining reads: whether the source is a sparse checkout (under the isolated
/// inspection child's config), whether it is shallow, and which staged paths differ from HEAD.
/// </summary>
internal static partial class InProcessGitReads
{
    /// <summary>
    /// <c>config --bool --get &lt;key&gt;</c> as a child with exactly <paramref name="childEnvironment"/> prints it, when
    /// that child reads no config file outside the repository (no system level, the null device as its global file):
    /// its command-level GIT_CONFIG_COUNT pairs, else the repository's own config file. "true\n"/"false\n" (exit 0),
    /// or exit 1 when the key is unset; null for anything git must judge (includes, continued lines, per-worktree
    /// config, a value that is not a boolean, an environment that reads other files).
    /// </summary>
    internal static (int ExitCode, string Output)? TryAnswerConfigBool(string repository, string key,
        IReadOnlyDictionary<string, string?> childEnvironment)
    {
        if (!Enabled) return null;
        string? Env(string name) => childEnvironment.TryGetValue(name, out var v) ? v : null;
        if (Env("GIT_CONFIG_NOSYSTEM") is not ("1" or "true")) return null;
        if (Env("GIT_CONFIG_GLOBAL") is not { } global || !(OperatingSystem.IsWindows() ? global.Equals("NUL", StringComparison.OrdinalIgnoreCase) : global == "/dev/null"))
            return null;
        if (!string.IsNullOrEmpty(Env("GIT_CONFIG_PARAMETERS")) || !string.IsNullOrEmpty(Env("GIT_CONFIG"))) return null;
        foreach (var redirect in RepositoryRedirects)
            if (Env(redirect) is { } value && Redirects(redirect, value)) return null;
        if (Canonical(key) is not { } wanted) return null;
        if (InjectedKeys(childEnvironment) is not { } injected) return null;
        // Command-level pairs win over the repository's file; the last one of the same key wins among them.
        string? commandValue = null;
        var commandSet = false;
        for (var i = 0; i < injected.Count; i++)
        {
            if (Canonical(injected[i]) is not { } injectedKey) return null;
            if (injectedKey != wanted) continue;
            commandValue = Env("GIT_CONFIG_VALUE_" + i);
            commandSet = true;
        }
        if (commandSet) return Bool(commandValue);
        try
        {
            using var repo = new Repository(repository);
            if (Unusual(repo)) return null;
            var gitDir = repo.Info.Path;
            if (CommonDirectory(gitDir) is not { } common) return null;
            if (File.Exists(Path.Combine(gitDir, "config.worktree")) || File.Exists(Path.Combine(common, "config.worktree"))) return null;
            var file = Path.Combine(common, "config");
            if (!File.Exists(file)) return null;
            if (HasContinuedLine(file)) return null;
            if (File.ReadAllText(file).Contains("include", StringComparison.OrdinalIgnoreCase)) return null;
            using var config = Configuration.BuildFrom(file);
            var entry = config.Get<string>(key, ConfigurationLevel.Local);
            if (entry is null) return (1, "");
            return Bool(entry.Value);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or OperationCanceledException))
        {
            return null;
        }

        // A valueless key is true; git's boolean words and integers otherwise; anything else makes git die.
        static (int, string)? Bool(string? value)
        {
            if (value is null) return (0, "true\n");
            // A padded value (a quoted " false ") is not a boolean to git, which dies: git's to answer.
            if (value != value.Trim()) return null;
            return value.ToLowerInvariant() switch
            {
                "true" or "yes" or "on" => (0, "true\n"),
                "false" or "no" or "off" or "" => (0, "false\n"),
                var other => int.TryParse(other, System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out var n) ? (0, n != 0 ? "true\n" : "false\n") : null,
            };
        }
    }

    /// <summary>A config key as git names it (section and variable lowercased), or null for a key git refuses.</summary>
    private static string? Canonical(string key)
    {
        var (first, last) = (key.IndexOf('.'), key.LastIndexOf('.'));
        if (first <= 0 || last == key.Length - 1) return null;
        var variable = key[(last + 1)..];
        if (!char.IsAsciiLetter(variable[0]) || !variable.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return null;
        return key[..first].ToLowerInvariant() + key[first..(last + 1)] + variable.ToLowerInvariant();
    }

    /// <summary>
    /// <c>diff-index --cached --name-only -z --no-ext-diff --no-textconv HEAD --</c>: every path whose staged entry
    /// differs from HEAD's (added, removed, or a different mode or object), NUL-terminated in path order. Null (git
    /// answers) for an unborn HEAD, a conflicted index, a possible intent-to-add entry, or a non-ASCII path.
    /// </summary>
    private static LandingGitResult? StagedNames(Repository repo)
    {
        if (HeadOf(repo).Tip is not { } head) return null;
        var tree = new Dictionary<string, (Mode Mode, ObjectId Id)>(StringComparer.Ordinal);
        var pending = new Stack<Tree>();
        pending.Push(head.Tree);
        while (pending.Count > 0)
            foreach (var entry in pending.Pop())
            {
                if (entry.TargetType == TreeEntryTargetType.Tree) pending.Push((Tree)entry.Target);
                else tree[entry.Path.Replace('\\', '/')] = (entry.Mode, entry.Target.Id);
            }
        var changed = new SortedSet<string>(StringComparer.Ordinal);
        var staged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in repo.Index)
        {
            if (entry.StageLevel != StageLevel.Staged) return null;
            var path = entry.Path.Replace('\\', '/');
            if (!path.All(char.IsAscii)) return null;
            staged.Add(path);
            if (tree.TryGetValue(path, out var committed))
            {
                if (committed.Mode != entry.Mode || committed.Id != entry.Id) changed.Add(path);
            }
            else
            {
                // An intent-to-add entry records the empty blob and is not a staged change to git; libgit2 does not
                // expose the flag, so an empty new file is git's to judge.
                if (entry.Id.Sha == EmptyBlob) return null;
                changed.Add(path);
            }
        }
        foreach (var path in tree.Keys)
        {
            if (!path.All(char.IsAscii)) return null;
            if (!staged.Contains(path)) changed.Add(path);
        }
        return Ok(string.Concat(changed.Select(p => p + "\0")));
    }

    private static LandingGitResult? FetchHead(Repository repo)
    {
        var file = Path.Combine(repo.Info.Path, "FETCH_HEAD");
        if (!File.Exists(file)) return null;
        string? first;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream))
            first = reader.ReadLine();
        if (first is null || first.Length < 41 || first[40] != '\t') return null;
        var id = first[..40];
        if (!id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return null;
        // A ref the same name resolves to under git's other rules makes git warn of the ambiguity: git's to answer.
        foreach (var other in new[] { "refs/FETCH_HEAD", "refs/tags/FETCH_HEAD", "refs/heads/FETCH_HEAD", "refs/remotes/FETCH_HEAD", "refs/remotes/FETCH_HEAD/HEAD" })
            if (Ref(repo, other) is not null) return null;
        return repo.ObjectDatabase.Contains(new ObjectId(id)) ? Ok(id + "\n") : null;
    }

    private const string EmptyBlob ="e69de29bb2d1d6434b8b29ae775ad8c2e48c5391";
}
