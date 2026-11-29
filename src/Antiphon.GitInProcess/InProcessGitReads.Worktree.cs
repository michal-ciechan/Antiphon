using LibGit2Sharp;

namespace Antiphon.GitInProcess;

internal static partial class InProcessGitReads
{
    /// <summary>
    /// The runner's worktree creations made in process instead of by a git process:
    /// <c>worktree add -B &lt;branch&gt; &lt;path&gt; &lt;sha&gt;</c> (the mirror) and <c>worktree add --detach &lt;path&gt; &lt;sha&gt;</c>
    /// (a slot; optionally after the slot pool's <c>-c core.longpaths=true</c>). git's own steps, in git's own formats:
    /// the branch created or reset at the commit (reflog <c>branch: Created from</c> / <c>Reset to</c>),
    /// <c>&lt;common&gt;/worktrees/&lt;name&gt;/</c> with gitdir, commondir and HEAD (locked while it is made), the work
    /// tree's <c>.git</c> file, and then what git itself runs in the new worktree, a hard reset (libgit2's checkout,
    /// which writes the index and files). Exit 0, nothing printed (git writes its progress to stderr).
    /// </summary>
    /// <remarks>
    /// Null to run git wherever git's checkout could differ or git would do more or refuse: a post-checkout or
    /// reference-transaction hook (or core.hooksPath), a partial clone (git fetches missing blobs on demand), a
    /// submodule in the tree, config the git child reads differently from libgit2 for checkout (line endings,
    /// symlinks, case, sparse checkout: <see cref="GitStatusConfigAgreement"/>), a filter driver or
    /// working-tree-encoding anywhere git could read attributes from (<see cref="WorkTreeConversion"/>, and every
    /// <c>.gitattributes</c> in the commit), a path too long for this platform's plain APIs, a branch checked out in any
    /// worktree, an existing path or worktree name, a name git would sanitize, the environment differing from this
    /// process's, and every libgit2 failure. Anything made before a failure is removed again (the branch put back),
    /// so git then starts from the state it would have.
    /// </remarks>
    internal static (int ExitCode, string Output)? TryAddWorktree(string repository, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> childEnvironment, CancellationToken ct)
    {
        LastFetchDecline = null;
        if (!Enabled || WorktreeAddShape(arguments) is not { } shape) return null;
        if (!FetchEnvironmentMatches(childEnvironment)) return Declined("environment (" + LastEnvironmentDifference + ")");
        string? createdPath = null, createdAdmin = null, branchRef = null, branchBefore = null;
        var branchWritten = false;
        try
        {
            if (!ChildConfigFilesAllowed(childEnvironment)) return Declined("child config file");
            using var repo = new Repository(repository);
            if (Unusual(repo) || CommonDirectory(repo.Info.Path) is not { } common) return Declined("unusual repository");
            if (MayBePartialClone(repo)) return Declined("partial clone");
            if (HasHook(Path.Combine(common, "hooks"), "post-checkout", "reference-transaction")) return Declined("hook");
            if (ConfigOf(repo) is not { } view) return Declined("per-worktree config");
            try
            {
                if (view.Config.Get<string>("core.hooksPath") is not null) return Declined("hooks path");
                if (view.Config.Get<bool>("core.sparseCheckout")?.Value == true) return Declined("sparse checkout");
                IReadOnlyList<KeyValuePair<string, string>> overrides = shape.LongPaths ? [new("core.longpaths", "true")] : [];
                if (GitStatusConfigAgreement.Disagreement(view.Config, childEnvironment, overrides) is { } differs) return Declined("config: " + differs);
                if (WorkTreeConversion.GitOnly(repo, view.Config, childEnvironment) is { } conversion) return Declined("conversion: " + conversion);
            }
            finally
            {
                if (view.Owned) view.Config.Dispose();
            }
            if (repo.Lookup<Commit>(shape.Sha) is not { } commit) return Declined("commit");
            if (TreeRefusal(commit.Tree, "") is { } tree) return Declined(tree);

            // The path: absolute, absent, under an existing directory; its name a worktree name git keeps as it is.
            var path = Path.GetFullPath(shape.Path);
            if (!Path.IsPathFullyQualified(shape.Path) || Directory.Exists(path) || File.Exists(path)
                || Path.GetDirectoryName(path) is not { } parent || !Directory.Exists(parent)) return Declined("path");
            var name = Path.GetFileName(path);
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9._-]*$") || name.EndsWith(".lock", StringComparison.Ordinal))
                return Declined("worktree name");
            var admin = Path.Combine(common, "worktrees", name);
            if (Directory.Exists(admin) || File.Exists(admin)) return Declined("worktree name taken");
            if (RegisteredElsewhere(common, path)) return Declined("path registered");

            if (shape.Branch is { } branch)
            {
                branchRef = "refs/heads/" + branch;
                if (!IsPlainRef(branchRef) || RefFileIsLink(repo, branchRef)) return Declined("branch name");
                if (RefsIgnoreCase(repo.Info.Path) && repo.Refs.Any(r => r.CanonicalName != branchRef
                        && string.Equals(r.CanonicalName, branchRef, StringComparison.OrdinalIgnoreCase))) return Declined("case-folded branch");
                var existing = repo.Refs[branchRef];
                if (existing is not null and not DirectReference) return Declined("symbolic branch");
                branchBefore = (existing as DirectReference)?.TargetIdentifier;
                if (CheckedOutSomewhere(repo, common, branchRef)) return Declined("branch checked out");
            }
            ct.ThrowIfCancellationRequested();

            // git's order: the admin directory (locked), the work tree's .git file, the branch, HEAD, then the reset.
            Directory.CreateDirectory(admin);
            createdAdmin = admin;
            var gitPath = (Path.DirectorySeparatorChar == '\\' ? path.Replace('\\', '/') : path);
            File.WriteAllText(Path.Combine(admin, "locked"), "initializing\n");
            File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n");
            File.WriteAllText(Path.Combine(admin, "gitdir"), gitPath + "/.git\n");
            Directory.CreateDirectory(path);
            createdPath = path;
            var adminForGit = Path.DirectorySeparatorChar == '\\' ? Path.GetFullPath(admin).Replace('\\', '/') : Path.GetFullPath(admin);
            File.WriteAllText(Path.Combine(path, ".git"), "gitdir: " + adminForGit + "\n");
            if (branchRef is not null)
            {
                branchWritten = true;
                repo.Refs.Add(branchRef, commit.Id,
                    (branchBefore is null ? "branch: Created from " : "branch: Reset to ") + shape.Sha, allowOverwrite: true);
                File.WriteAllText(Path.Combine(admin, "HEAD"), "ref: " + branchRef + "\n");
            }
            else File.WriteAllText(Path.Combine(admin, "HEAD"), shape.Sha + "\n");
            ct.ThrowIfCancellationRequested();
            using (var worktree = new Repository(path))
            {
                worktree.Reset(ResetMode.Hard, commit, new CheckoutOptions
                {
                    OnCheckoutProgress = (_, _, _) => { },
                });
            }
            File.Delete(Path.Combine(admin, "locked"));
            createdPath = createdAdmin = null;
            branchWritten = false;
            return (0, "");
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            Undo();
            if (ex is OperationCanceledException) throw;
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return Declined("libgit2: " + ex.GetType().Name + ": " + ex.Message);
        }

        void Undo()
        {
            try
            {
                if (createdPath is not null && Directory.Exists(createdPath)) DeleteTree(createdPath);
                if (createdAdmin is not null && Directory.Exists(createdAdmin)) DeleteTree(createdAdmin);
                if (branchWritten && branchRef is not null)
                {
                    using var repo = new Repository(repository);
                    if (repo.Refs[branchRef] is DirectReference now && now.TargetIdentifier == shape.Sha)
                    {
                        if (branchBefore is null) repo.Refs.Remove(now);
                        else repo.Refs.UpdateTarget(now, new ObjectId(branchBefore), "branch: in-process worktree add undone");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LibGit2SharpException) { }
        }
    }

    /// <summary>Whether <paramref name="arguments"/> is a worktree creation <see cref="TryAddWorktree"/> takes.</summary>
    internal static bool IsWorktreeAdd(IReadOnlyList<string> arguments) => WorktreeAddShape(arguments) is not null;

    private static (string? Branch, string Path, string Sha, bool LongPaths)? WorktreeAddShape(IReadOnlyList<string> arguments)
    {
        var longPaths = arguments is ["-c", "core.longpaths=true", ..];
        if (longPaths) arguments = arguments.Skip(2).ToArray();
        return arguments switch
        {
            ["worktree", "add", "-B", var b, var p, var s] when GitText.IsOid(s) && !b.StartsWith('-') && !p.StartsWith('-') => (b, p, s, longPaths),
            ["worktree", "add", "--detach", var p, var s] when GitText.IsOid(s) && !p.StartsWith('-') => (null, p, s, longPaths),
            _ => null,
        };
    }

    /// <summary>
    /// Why the commit's tree is git's to check out, or null: a submodule (gitlink), a <c>.gitattributes</c> naming a
    /// filter driver or working-tree-encoding, or (on Windows) a path long enough to need git's long-path handling.
    /// </summary>
    private static string? TreeRefusal(Tree tree, string prefix)
    {
        foreach (var entry in tree)
        {
            var path = prefix + entry.Name;
            if (OperatingSystem.IsWindows() && path.Length > 180) return "long path";
            switch (entry.TargetType)
            {
                case TreeEntryTargetType.GitLink:
                    return "submodule";
                case TreeEntryTargetType.Tree:
                    if (TreeRefusal((Tree)entry.Target, path + "/") is { } inner) return inner;
                    break;
                case TreeEntryTargetType.Blob when entry.Name == ".gitattributes":
                    var blob = (Blob)entry.Target;
                    if (blob.Size > 1 << 20) return "large .gitattributes";
                    var text = blob.GetContentText();
                    if (text.Contains("filter", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("working-tree-encoding", StringComparison.OrdinalIgnoreCase)) return ".gitattributes conversion";
                    break;
            }
        }
        return null;
    }

    /// <summary>Whether a worktree's admin directory already names <paramref name="path"/> (git: "already registered").</summary>
    private static bool RegisteredElsewhere(string common, string path)
    {
        var worktrees = Path.Combine(common, "worktrees");
        if (!Directory.Exists(worktrees)) return false;
        foreach (var admin in Directory.EnumerateDirectories(worktrees))
        {
            var gitdir = Path.Combine(admin, "gitdir");
            if (!File.Exists(gitdir)) return true; // git's to judge
            var named = File.ReadAllText(gitdir).Trim();
            if (named.EndsWith("/.git", StringComparison.Ordinal) || named.EndsWith("\\.git", StringComparison.Ordinal))
                named = named[..^5];
            if (GitText.PathsEqual(Path.GetFullPath(named).TrimEnd('\\', '/'), path.TrimEnd('\\', '/'))) return true;
        }
        return false;
    }

    /// <summary>Whether <paramref name="branchRef"/> is any worktree's HEAD (the main one's or a linked one's); unreadable counts.</summary>
    private static bool CheckedOutSomewhere(Repository repo, string common, string branchRef)
    {
        var heads = new List<string> { Path.Combine(common, "HEAD") };
        var worktrees = Path.Combine(common, "worktrees");
        if (Directory.Exists(worktrees)) heads.AddRange(Directory.EnumerateDirectories(worktrees).Select(d => Path.Combine(d, "HEAD")));
        foreach (var head in heads)
        {
            try
            {
                if (!File.Exists(head)) continue;
                var text = File.ReadAllText(head).Trim();
                if (text == "ref: " + branchRef || !text.StartsWith("ref: ", StringComparison.Ordinal) && !GitText.IsOid(text)) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
        // A bisect or rebase in progress can hold the branch too: git's.
        return Directory.Exists(Path.Combine(common, "rebase-merge")) || Directory.Exists(Path.Combine(common, "rebase-apply"))
            || File.Exists(Path.Combine(common, "BISECT_START"));
    }

    /// <summary>Removes a directory this creation made (read-only files included), no link followed.</summary>
    private static void DeleteTree(string root)
    {
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
        {
            if (entry.LinkTarget is not null) { entry.Delete(); continue; }
            if (entry is DirectoryInfo dir) { DeleteTree(dir.FullName); continue; }
            entry.Attributes = FileAttributes.Normal;
            entry.Delete();
        }
        Directory.Delete(root);
    }
}
