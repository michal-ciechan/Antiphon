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
        IReadOnlyDictionary<string, string?> childEnvironment, CancellationToken ct,
        InProcessWriteState? abandoned = null)
    {
        LastFetchDecline = null;
        if (!Enabled || WorktreeAddShape(arguments) is not { } shape) return null;
        if (!FetchEnvironmentMatches(childEnvironment)) return Declined("environment (" + LastEnvironmentDifference + ")");
        string? createdPath = null, createdAdmin = null, branchRef = null, branchBefore = null, branchLog = null;
        long branchLogLength = -1;
        var branchWritten = false;
        bool Stopped() => ct.IsCancellationRequested || abandoned?.IsAbandoned == true;
        try
        {
            // worktree.useRelativePaths (git 2.48+) makes git write relative registration paths; core.logAllRefUpdates
            // decides which reflogs git writes, and is taken only from the repository's own config (below).
            if (!ChildConfigFilesAllowed(childEnvironment, key => key.Equals("worktree.useRelativePaths", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("core.logAllRefUpdates", StringComparison.OrdinalIgnoreCase)))
                return Declined("child config file");
            using var repo = new Repository(repository);
            if (Unusual(repo) || CommonDirectory(repo.Info.Path) is not { } common) return Declined("unusual repository");
            if (MayBePartialClone(repo)) return Declined("partial clone");
            if (HasHook(Path.Combine(common, "hooks"), "post-checkout", "reference-transaction")) return Declined("hook");
            if (ConfigOf(repo) is not { } view) return Declined("per-worktree config");
            try
            {
                if (view.Config.Get<string>("core.hooksPath") is not null) return Declined("hooks path");
                if (view.Config.Get<bool>("core.sparseCheckout")?.Value == true) return Declined("sparse checkout");
                if (view.Config.Get<string>("worktree.useRelativePaths") is not null) return Declined("relative worktree paths");
                // libgit2's other levels are not the git child's (its own global file replaces them): only the
                // repository's own setting is one both read.
                if (view.Config.Any(e => e.Key.Equals("core.logAllRefUpdates", StringComparison.OrdinalIgnoreCase)
                        && e.Level != ConfigurationLevel.Local)) return Declined("reflog config outside the repository");
                IReadOnlyList<KeyValuePair<string, string>> overrides = shape.LongPaths ? [new("core.longpaths", "true")] : [];
                if (GitStatusConfigAgreement.Disagreement(view.Config, childEnvironment, overrides) is { } differs) return Declined("config: " + differs);
                if (WorkTreeConversion.GitOnly(repo, view.Config, childEnvironment) is { } conversion) return Declined("conversion: " + conversion);
            }
            finally
            {
                if (view.Owned) view.Config.Dispose();
            }
            if (repo.Lookup<Commit>(shape.Sha) is not { } commit) return Declined("commit");

            // The path: absolute, absent, under an existing directory, with no link on the way to it or to the common
            // directory (git writes real paths); its name a worktree name git keeps as it is.
            var path = Path.GetFullPath(shape.Path);
            if (!Path.IsPathFullyQualified(shape.Path) || Directory.Exists(path) || File.Exists(path)
                || Path.GetDirectoryName(path) is not { } parent || !Directory.Exists(parent)) return Declined("path");
            if (HasLinkOnTheWay(parent) || HasLinkOnTheWay(Path.GetFullPath(common))) return Declined("link in path");
            if (TreeRefusal(commit.Tree, "", path.Length + 1) is { } tree) return Declined(tree);
            var name = Path.GetFileName(path);
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9._-]*$") || name.EndsWith(".lock", StringComparison.Ordinal)
                || name.Contains("..", StringComparison.Ordinal) || name.EndsWith('.') || IsReservedDeviceName(name))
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
                if (CheckedOutSomewhere(common, branchRef)) return Declined("branch checked out");
                branchLog = Path.Combine(common, "logs", branchRef.Replace('/', Path.DirectorySeparatorChar));
                branchLogLength = File.Exists(branchLog) ? new FileInfo(branchLog).Length : -1;
            }
            ct.ThrowIfCancellationRequested();

            // git's order and primitive: mkdir of the admin directory itself (which fails if it exists, so a concurrent
            // git or in-process add of the same name wins and nothing it made is touched), filled in place, locked
            // first; then the work tree's .git file, the branch, HEAD and the reset. Only what this call made is undone.
            var worktreesDir = Path.Combine(common, "worktrees");
            Directory.CreateDirectory(worktreesDir);
            switch (MakeDirectoryExclusive(admin))
            {
                case false: return Declined("worktree name taken");
                case null: return Declined("could not create the admin directory");
            }
            createdAdmin = admin;
            var gitPath = Path.DirectorySeparatorChar == '\\' ? path.Replace('\\', '/') : path;
            File.WriteAllText(Path.Combine(admin, "locked"), "initializing\n");
            File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n");
            File.WriteAllText(Path.Combine(admin, "gitdir"), gitPath + "/.git\n");
            if (Directory.Exists(path) || File.Exists(path)) return Undone("path taken");
            Directory.CreateDirectory(path);
            using (var dotGit = new FileStream(Path.Combine(path, ".git"), FileMode.CreateNew, FileAccess.Write))
            {
                createdPath = path;
                var adminForGit = Path.DirectorySeparatorChar == '\\' ? Path.GetFullPath(admin).Replace('\\', '/') : Path.GetFullPath(admin);
                dotGit.Write(System.Text.Encoding.UTF8.GetBytes("gitdir: " + adminForGit + "\n"));
            }
            if (branchRef is not null)
            {
                branchWritten = true;
                repo.Refs.Add(branchRef, commit.Id,
                    (branchBefore is null ? "branch: Created from " : "branch: Reset to ") + shape.Sha, allowOverwrite: true);
                File.WriteAllText(Path.Combine(admin, "HEAD"), "ref: " + branchRef + "\n");
            }
            else File.WriteAllText(Path.Combine(admin, "HEAD"), shape.Sha + "\n");
            if (Stopped()) return Undone("cancelled");
            using (var worktree = new Repository(path))
            {
                worktree.Reset(ResetMode.Hard, commit, new CheckoutOptions
                {
                    // Called while libgit2 plans the checkout, before it writes a file: a cancellation stops it there.
                    // Once writing it runs to the end (nothing calls back that can stop it), and the check after it
                    // undoes the worktree.
                    CheckoutNotifyFlags = CheckoutNotifyFlags.Updated,
                    OnCheckoutNotify = (_, _) => !Stopped(),
                });
            }
            if (Stopped()) return Undone("cancelled");
            // Everything that reads config or can fail on content is settled before the commit point, so only plain
            // file writes follow it.
            var headLog = GitReflogLines(repo, shape.Sha, branch: branchRef is not null, childEnvironment);
            // The commit point: from here the worktree is the answer, unless its caller has already abandoned it.
            if (abandoned is not null && !abandoned.TryCommit()) return Undone("cancelled");
            if (headLog is not null)
            {
                Directory.CreateDirectory(Path.Combine(admin, "logs"));
                File.WriteAllText(Path.Combine(admin, "logs", "HEAD"), headLog);
            }
            File.WriteAllText(Path.Combine(admin, "ORIG_HEAD"), shape.Sha + "\n");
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
            return Declined(Stopped() ? "cancelled" : "libgit2: " + ex.GetType().Name + ": " + ex.Message);
        }

        (int ExitCode, string Output)? Undone(string reason)
        {
            Undo();
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return Declined(reason);
        }

        // Each step on its own, so one that fails (a file held open) does not keep the others from running.
        void Undo()
        {
            if (createdPath is not null)
                try { if (Directory.Exists(createdPath)) DeleteTree(createdPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (createdAdmin is not null)
                try { if (Directory.Exists(createdAdmin)) DeleteTree(createdAdmin); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (branchWritten && branchRef is not null)
                try
                {
                    using var repo = new Repository(repository);
                    if (repo.Refs[branchRef] is DirectReference now && now.TargetIdentifier == shape.Sha)
                    {
                        if (branchBefore is null) repo.Refs.Remove(now);
                        else
                        {
                            repo.Refs.UpdateTarget(now, new ObjectId(branchBefore), "undone");
                            // The branch's reflog as it was (or none, if it had none): git, running next, appends its own.
                            if (branchLog is not null && File.Exists(branchLog))
                            {
                                if (branchLogLength < 0) File.Delete(branchLog);
                                else
                                    using (var log = new FileStream(branchLog, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                                        log.SetLength(branchLogLength);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LibGit2SharpException) { }
            createdPath = createdAdmin = null;
            branchWritten = false;
        }
    }

    /// <summary>
    /// The new worktree's HEAD reflog as git leaves it: HEAD set with no message, then (for a branch) git's
    /// <c>reset: moving to HEAD</c>. The identity is git's committer: GIT_COMMITTER_NAME/EMAIL in the child's
    /// environment, else the user in the child's own global file (the server2 runner's identity file), else the user
    /// libgit2 reads, else git's fallback shape (login at host).
    /// </summary>
    /// <summary>The new worktree's HEAD reflog as git writes it, or null where git writes none (reflogs off).</summary>
    private static string? GitReflogLines(Repository repo, string sha, bool branch, IReadOnlyDictionary<string, string?> child)
    {
        string? Env(string name) => child.TryGetValue(name, out var v) && !string.IsNullOrEmpty(v) ? v : null;
        // git writes no HEAD reflog for a new worktree where reflogs are off.
        // (Set only at the repository level here: other levels are declined.)
        if (GitChildValue(repo, child, "core.logAllRefUpdates") is { } logSetting && GitRemoteConfigView.GitBool(logSetting) == false) return null;
        var now = DateTimeOffset.Now;
        // git's committer identity, field by field: the environment, then committer.<field>, then user.<field>, each
        // resolved over the levels the git child reads (GitChildValue), then for the email $EMAIL, then git's
        // fallback (the login name at the host).
        string Field(string variable, string field, string? alsoEnv, string fallback) =>
            Env(variable) ?? GitChildValue(repo, child, "committer." + field) ?? GitChildValue(repo, child, "user." + field)
            ?? (alsoEnv is null ? null : Env(alsoEnv)) ?? fallback;
        var who = Field("GIT_COMMITTER_NAME", "name", null, Environment.UserName) + " <"
            + Field("GIT_COMMITTER_EMAIL", "email", "EMAIL", Environment.UserName + "@" + Environment.MachineName) + ">";
        var offset = now.Offset;
        var zone = (offset < TimeSpan.Zero ? "-" : "+") + offset.Duration().ToString("hhmm", System.Globalization.CultureInfo.InvariantCulture);
        var identity = who + " " + now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + zone;
        var lines = new string('0', 40) + " " + sha + " " + identity + "\n";
        if (branch) lines += sha + " " + sha + " " + identity + "\treset: moving to HEAD\n";
        return lines;
    }

    /// <summary>
    /// <paramref name="key"/> as the git child resolves it, highest level first: the repository's own config; the
    /// global level (the child's GIT_CONFIG_GLOBAL file if it names one, which replaces ~/.gitconfig and the XDG file,
    /// else libgit2's global and XDG files); the system level (none under GIT_CONFIG_NOSYSTEM, the child's
    /// GIT_CONFIG_SYSTEM file if it names one, else libgit2's system files). Null when unset everywhere.
    /// </summary>
    private static string? GitChildValue(Repository repo, IReadOnlyDictionary<string, string?> child, string key)
    {
        string? Env(string name) => child.TryGetValue(name, out var v) ? v : null;
        var nullFile = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        string? FromFile(string? file)
        {
            if (file is null || file == nullFile || !Path.IsPathFullyQualified(file) || !File.Exists(file)) return null;
            using var config = Configuration.BuildFrom(file);
            return config.Get<string>(key, ConfigurationLevel.Local)?.Value;
        }
        string? At(params ConfigurationLevel[] levels) => repo.Config
            .Where(e => levels.Contains(e.Level) && e.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Value).LastOrDefault();
        if (At(ConfigurationLevel.Local) is { } local) return local;
        var global = Env("GIT_CONFIG_GLOBAL") is { } named ? FromFile(named) : At(ConfigurationLevel.Global) ?? At(ConfigurationLevel.Xdg);
        if (global is not null) return global;
        if (Env("GIT_CONFIG_NOSYSTEM") is { } noSystem && GitRemoteConfigView.GitBool(noSystem) == true) return null;
        return Env("GIT_CONFIG_SYSTEM") is { } system ? FromFile(system) : At(ConfigurationLevel.System) ?? At(ConfigurationLevel.ProgramData);
    }

    /// <summary>
    /// mkdir of <paramref name="path"/> itself, as git makes a worktree's admin directory: true when this call made it,
    /// false when it already existed (someone else's), null on any other failure. The platform call, not
    /// Directory.CreateDirectory (which succeeds on an existing directory) or a rename (which on Linux replaces an
    /// empty one).
    /// </summary>
    private static bool? MakeDirectoryExclusive(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (NativeDirectory.CreateDirectoryW(path, IntPtr.Zero)) return true;
            return System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 183 /* ERROR_ALREADY_EXISTS */ ? false : null;
        }
        if (NativeDirectory.mkdir(path, Convert.ToUInt32("777", 8)) == 0) return true;
        return System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == 17 /* EEXIST */ ? false : null;
    }

    private static class NativeDirectory
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        internal static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        internal static extern int mkdir(string path, uint mode);
    }

    /// <summary>Whether any directory from <paramref name="path"/> up to its root is a link (symlink or junction).</summary>
    private static bool HasLinkOnTheWay(string path)
    {
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
            if (dir.Exists && dir.LinkTarget is not null) return true;
        return false;
    }

    /// <summary>A Windows reserved device name (CON, NUL, AUX, PRN, COM1-9, LPT1-9), with or without an extension.</summary>
    private static bool IsReservedDeviceName(string name)
    {
        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
            || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]);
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
    private static string? TreeRefusal(Tree tree, string prefix, int rootLength)
    {
        foreach (var entry in tree)
        {
            var path = prefix + entry.Name;
            // The full path, the worktree's own prefix included: past this git's core.longpaths handling is needed.
            if (OperatingSystem.IsWindows() && rootLength + path.Length > 240) return "long path";
            switch (entry.TargetType)
            {
                case TreeEntryTargetType.GitLink:
                    return "submodule";
                case TreeEntryTargetType.Tree:
                    if (TreeRefusal((Tree)entry.Target, path + "/", rootLength) is { } inner) return inner;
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
    private static bool CheckedOutSomewhere(string common, string branchRef)
    {
        // The main worktree's git dir and every linked one's admin directory: its HEAD, and a rebase or bisect in
        // progress there (which holds a branch while HEAD is detached), are git's to judge.
        var dirs = new List<string> { common };
        var worktrees = Path.Combine(common, "worktrees");
        if (Directory.Exists(worktrees)) dirs.AddRange(Directory.EnumerateDirectories(worktrees));
        foreach (var dir in dirs)
        {
            try
            {
                if (Directory.Exists(Path.Combine(dir, "rebase-merge")) || Directory.Exists(Path.Combine(dir, "rebase-apply"))
                    || File.Exists(Path.Combine(dir, "BISECT_START"))) return true;
                var head = Path.Combine(dir, "HEAD");
                if (!File.Exists(head)) continue;
                var text = File.ReadAllText(head).Trim();
                if (text == "ref: " + branchRef || !text.StartsWith("ref: ", StringComparison.Ordinal) && !GitText.IsOid(text)) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
        return false;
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
