using LibGit2Sharp;

namespace Antiphon.GitInProcess;

internal static partial class InProcessGitReads
{
    /// <summary>
    /// The runner's single-branch fetches from a local-path remote made by libgit2 instead of a git process:
    /// <c>fetch origin &lt;branch&gt;</c> and <c>fetch origin +refs/heads/&lt;branch&gt;:refs/remotes/origin/&lt;branch&gt;</c>.
    /// Both leave what their callers read the way git does: <c>refs/remotes/origin/&lt;branch&gt;</c> at the remote's
    /// tip (git's opportunistic update under the forced default refspec, or the explicit one), with git's reflog
    /// message, and FETCH_HEAD's first line <c>&lt;sha&gt;\t\tbranch '&lt;branch&gt;' of &lt;url&gt;</c>. One deliberate
    /// difference: no tag is followed (git's default auto-follow would add the tags pointing into the fetched
    /// history), and no runner caller reads a tag. Exit 0 and nothing printed, or null to run git: anything libgit2
    /// cannot prove it does the same way (config git would read differently, a hook, an environment that differs
    /// from this process's, a submodule, a partial clone, an unusual repository, a bare name git would resolve to
    /// another remote ref, a branch the remote does not have) and every libgit2 failure, which git then repeats
    /// and reports in its own words.
    /// </summary>
    /// <remarks>
    /// Only a local-path remote is fetched in process: libgit2's network transports cannot be timed out or killed the
    /// way a git child is (LibGit2Sharp exposes no timeout option, and a stalled connect calls nothing back), so an
    /// https or ssh remote is git's until a managed, cancellable transport replaces them. Being on this disk, the
    /// remote is read first, before anything is written here: whether git's lookup of a bare name would take another
    /// ref (refs/&lt;name&gt;, refs/tags/&lt;name&gt;), the branch tip, and whether the tracking ref's update is a
    /// fast-forward (git's reflog message). libgit2 then writes the tracking ref and FETCH_HEAD, which is put back as
    /// it was if git is to run instead, with the tracking ref (on every path that does not answer: a decline after the
    /// fetch, a failure, a cancellation). A local fetch calls its progress callbacks throughout, so a cancellation
    /// stops it promptly; with <paramref name="abandoned"/> set (the caller has stopped waiting), it writes nothing more. libgit2 runs no auto gc or maintenance (a runner child disables
    /// both anyway) and writes the received objects as a pack.
    /// </remarks>
    internal static (int ExitCode, string Output)? TryFetch(string repository, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> childEnvironment, CancellationToken ct,
        InProcessWriteState? abandoned = null)
    {
        LastFetchDecline = null;
        if (!Enabled || FetchShape(arguments) is not { } shape) return null;
        var branch = shape.Branch;
        if (!FetchEnvironmentMatches(childEnvironment)) return Declined("environment (" + LastEnvironmentDifference + ")");
        byte[]? previousFetchHead = null;
        string? fetchHead = null;
        var fetched = false;
        // Set once libgit2 may have written the tracking ref: every path that does not answer puts it back.
        string? rollbackTracking = null, rollbackOld = null, expectedTip = null;
        try
        {
            if (!ChildConfigFilesAllowed(childEnvironment)) return Declined("child config file");
            using var repo = new Repository(repository);
            if (Unusual(repo) || CommonDirectory(repo.Info.Path) is not { } common) return Declined("unusual repository");
            // A reference-transaction hook (git would run it), a submodule (git's on-demand recursion) or a partial
            // clone (libgit2 sends no filter: the remote would send deltas against blobs the clone never had, or every
            // blob of the new history, and its pack would not be a promisor pack): git's.
            if (File.Exists(Path.Combine(common, "hooks", "reference-transaction"))
                || Directory.Exists(Path.Combine(common, "modules"))
                || Directory.Exists(Path.Combine(common, "objects", "pack")) &&
                    Directory.EnumerateFiles(Path.Combine(common, "objects", "pack"), "*.promisor").Any()) return Declined("hook, submodule or promisor pack");
            if (HasContinuedLine(Path.Combine(common, "config"))) return Declined("continued config line");
            if (ConfigOf(repo) is not { } view) return Declined("per-worktree config");
            string url;
            try
            {
                if (LocalUrl(view.Config, "origin") is not { } local) return Declined("origin config");
                url = local;
                if (view.Config.Any(RefusedForFetch)) return Declined("config entry");
                // The bare-branch form updates the tracking ref only through the configured refspec (git's
                // opportunistic update): forced only under the forced default, absent without one.
                if (!shape.Explicit)
                {
                    var configured = view.Config.Where(e => e.Level == ConfigurationLevel.Local
                        && e.Key.Equals("remote.origin.fetch", StringComparison.OrdinalIgnoreCase)).Select(e => e.Value).ToList();
                    if (configured is not ["+refs/heads/*:refs/remotes/origin/*"]) return Declined("fetch refspec");
                }
            }
            finally
            {
                if (view.Owned) view.Config.Dispose();
            }
            if (!IsLocalRemote(url)) return Declined("network remote");
            var remoteRef = "refs/heads/" + branch;
            var tracking = "refs/remotes/origin/" + branch;
            if (RefFileIsLink(repo, tracking)) return Declined("linked tracking ref");
            if (RefsIgnoreCase(repo.Info.Path) && repo.Refs.Any(r => r.CanonicalName != tracking
                    && string.Equals(r.CanonicalName, tracking, StringComparison.OrdinalIgnoreCase))) return Declined("case-folded ref");
            var old = repo.Refs[tracking];
            if (old is not null and not DirectReference) return Declined("symbolic tracking ref");
            var oldSha = (old as DirectReference)?.TargetIdentifier;
            // The remote is on this disk: read it first, before anything is written here. git's lookup of a bare name
            // tries refs/<name> and refs/tags/<name> before refs/heads/<name> (it would fetch that instead), and git's
            // reflog message says whether the tracking ref's update is a fast-forward.
            string sha, how;
            using (var remote = new Repository(LocalRemotePath(url)))
            {
                // git fetches through the remote's upload-pack, which hides refs its uploadpack.*/transfer.* config
                // names; the direct read and libgit2's local transport would not.
                if (remote.Config.Any(e => e.Level == ConfigurationLevel.Local
                        && (e.Key.StartsWith("uploadpack.", StringComparison.OrdinalIgnoreCase)
                            || e.Key.StartsWith("transfer.", StringComparison.OrdinalIgnoreCase))))
                    return Declined("remote upload-pack config");
                if (!shape.Explicit && (remote.Refs["refs/" + branch] is not null || remote.Refs["refs/tags/" + branch] is not null))
                    return Declined("another remote ref of that name");
                // A branch the remote lacks (git fails), or a symbolic one: git answers.
                if (remote.Refs[remoteRef] is not DirectReference { Target: Commit remoteTip }) return Declined("branch absent on the remote");
                sha = remoteTip.Sha;
                how = oldSha is null ? "storing head"
                    : remote.Lookup<Commit>(oldSha) is { } before && remote.ObjectDatabase.FindMergeBase(before, remoteTip)?.Sha == oldSha
                        ? "fast-forward" : "forced-update";
            }
            ct.ThrowIfCancellationRequested();
            var options = new FetchOptions
            {
                TagFetchMode = TagFetchMode.None,
                Prune = false,
                OnTransferProgress = _ => !ct.IsCancellationRequested,
                OnProgress = _ => !ct.IsCancellationRequested,
            };
            fetchHead = Path.Combine(repo.Info.Path, "FETCH_HEAD");
            previousFetchHead = File.Exists(fetchHead) ? File.ReadAllBytes(fetchHead) : null;
            File.Delete(fetchHead);
            fetched = true;
            // libgit2 writes the tracking ref (the explicit refspec, and the same update again through origin's forced
            // default refspec), with git's reflog message.
            var command = "fetch origin " + (shape.Explicit ? "+" + remoteRef + ":" + tracking : branch);
            (rollbackTracking, rollbackOld, expectedTip) = (tracking, oldSha, sha);
            Commands.Fetch(repo, "origin", ["+" + remoteRef + ":" + tracking], options, command + ": " + how);
            ct.ThrowIfCancellationRequested();
            if (abandoned?.IsAbandoned == true) return Restore("abandoned by the caller");
            // The remote moved between the read and the fetch: git's answer (it fetches the newer tip).
            if (FetchHeadLines(fetchHead) is not [{ Sha: var fetchedSha, Description: var described }]
                || fetchedSha != sha || described != "branch '" + branch + "'") return Restore("remote moved during the fetch");
            if (repo.Refs[tracking] is not DirectReference { TargetIdentifier: var updated } || updated != sha)
                return Restore("tracking ref not updated");
            // The commit point: from here the fetch is the answer, unless its caller has already abandoned it.
            if (abandoned is not null && !abandoned.TryCommit()) return Restore("abandoned by the caller");
            WriteFetchHead(repo.Info.Path, sha, branch, url);
            fetched = false;
            rollbackTracking = null;
            return (0, "");
        }
        catch (OperationCanceledException) { RestoreFetchHead(); throw; }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            if (ct.IsCancellationRequested) { RestoreFetchHead(); throw new OperationCanceledException(ct); }
            return Restore("libgit2: " + ex.GetType().Name + ": " + ex.Message);
        }

        (int ExitCode, string Output)? Restore(string reason)
        {
            RestoreFetchHead();
            return Declined(reason);
        }

        // Puts back what this fetch wrote, so git's fetch (or none) finds the repository as it was: the tracking ref,
        // where it now names what libgit2 fetched (not what someone else has written since), and FETCH_HEAD. Nothing
        // is written once the caller has gone on without this fetch.
        void RestoreFetchHead()
        {
            if (!fetched || fetchHead is null) return;
            fetched = false;
            if (abandoned?.IsAbandoned == true) return;
            try
            {
                if (rollbackTracking is not null)
                {
                    var wrote = FetchHeadLines(fetchHead).Select(h => h.Sha).Append(expectedTip).ToHashSet(StringComparer.Ordinal);
                    using var again = new Repository(repository);
                    if (again.Refs[rollbackTracking] is DirectReference now && now.TargetIdentifier != rollbackOld
                        && wrote.Contains(now.TargetIdentifier))
                    {
                        if (rollbackOld is null) again.Refs.Remove(now);
                        else again.Refs.UpdateTarget(now, new ObjectId(rollbackOld), "fetch: in-process fetch undone, git fetches");
                    }
                }
                if (previousFetchHead is null) File.Delete(fetchHead);
                else File.WriteAllBytes(fetchHead, previousFetchHead);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LibGit2SharpException) { }
        }
    }

    /// <summary>
    /// A remote git reads from this machine's own disk: an absolute path, or a <c>file:///</c> URL with no host and no
    /// percent escape (which git and libgit2 could resolve differently). Never a share: no UNC or <c>//host</c> path,
    /// and on Windows only a fixed local drive (a mapped network drive can stall where nothing calls back).
    /// </summary>
    private static bool IsLocalRemote(string url)
    {
        string path;
        if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) || url.Contains('%')) return false;
            path = new Uri(url).LocalPath;
        }
        else if (url.Contains("://", StringComparison.Ordinal)) return false;
        else path = url;
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(path)) return false;
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            return Path.GetPathRoot(path) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The directory a local remote's URL names (a <c>file:///</c> URL's path, else the path itself).</summary>
    private static string LocalRemotePath(string url) =>
        url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(url).LocalPath : url;

    /// <summary>
    /// Whether <paramref name="arguments"/> is a fetch <see cref="TryFetch"/> takes (optionally after the slot
    /// pool's <c>-c core.longpaths=true</c>, which only lets git open long work-tree paths).
    /// </summary>
    internal static bool IsSingleBranchFetch(IReadOnlyList<string> arguments) => FetchShape(arguments) is not null;

    private static (string Branch, bool Explicit)? FetchShape(IReadOnlyList<string> arguments)
    {
        if (arguments is ["-c", "core.longpaths=true", ..]) arguments = arguments.Skip(2).ToArray();
        if (arguments is not ["fetch", "origin", var spec]) return null;
        string branch;
        var explicitSpec = spec.StartsWith("+refs/heads/", StringComparison.Ordinal);
        if (explicitSpec)
        {
            var colon = spec.IndexOf(':');
            if (colon < 0) return null;
            branch = spec["+refs/heads/".Length..colon];
            if (spec[(colon + 1)..] != "refs/remotes/origin/" + branch) return null;
        }
        else branch = spec;
        // A plain branch name: no option, refspec syntax, glob, or anything git would resolve another way
        // (HEAD, a full ref, a sha, a name with a '/' segment git might take for a remote-qualified ref is fine).
        if (branch.Length == 0 || branch.StartsWith('-') || branch.StartsWith("refs/", StringComparison.Ordinal)
            || branch == "HEAD" || branch.Contains(':') || branch.Contains('*') || branch.Contains('+')
            || GitText.IsOid(branch) || !IsPlainRef("refs/heads/" + branch)) return null;
        return (branch, explicitSpec);
    }

    /// <summary>The variable that made the last environment check on this thread fail (diagnostics only; never its value).</summary>
    [ThreadStatic] internal static string? LastEnvironmentDifference;

    /// <summary>
    /// The git child would see this process's environment except for what the runner sets itself: no prompt, no
    /// optional locks, and the config files it names (no system file, another global one: a test's isolation, the
    /// server2 runner's identity file), which <see cref="ChildConfigFilesAllowed"/> judges as git reads them while
    /// <see cref="RefusedForFetch(ConfigurationEntry{string})"/> judges libgit2's own view. Any other difference (an
    /// ssh command, a proxy, injected config) is git's to apply.
    /// </summary>
    private static bool FetchEnvironmentMatches(IReadOnlyDictionary<string, string?> child)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var mine = new Dictionary<string, string?>(comparer);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            mine[(string)e.Key] = (string?)e.Value;
        foreach (var name in mine.Keys.Union(child.Keys, comparer))
        {
            var theirs = child.TryGetValue(name, out var t) ? t : null;
            var ours = mine.TryGetValue(name, out var o) ? o : null;
            if (string.Equals(theirs ?? "", ours ?? "", StringComparison.Ordinal)) continue;
            var allowed = comparer.Equals(name, "GIT_TERMINAL_PROMPT") && theirs == "0"
                || comparer.Equals(name, "GIT_OPTIONAL_LOCKS") && theirs == "0"
                || comparer.Equals(name, "GIT_CONFIG_NOSYSTEM") && theirs == "1"
                // A count of zero injects nothing (a test's isolation sets it so).
                || comparer.Equals(name, "GIT_CONFIG_COUNT") && theirs == "0"
                // Identity: it names who a reflog entry is by, which the worktree add writes as git does.
                || name.StartsWith("GIT_COMMITTER_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("GIT_AUTHOR_", StringComparison.OrdinalIgnoreCase)
                // The file the child names is judged itself (ChildConfigFilesAllowed), and libgit2's own view too.
                || comparer.Equals(name, "GIT_CONFIG_GLOBAL") || comparer.Equals(name, "GIT_CONFIG_SYSTEM");
            if (!allowed) { LastEnvironmentDifference = name; return false; }
        }
        return true;
    }

    private static bool RefusedForFetch(ConfigurationEntry<string> entry) =>
        RefusedForFetch(entry.Key, entry.Value, repositoryLevel: entry.Level == ConfigurationLevel.Local);

    /// <summary>
    /// A config entry that could make git's fetch differ from libgit2's: a URL rewrite (a push-only
    /// <c>url.*.pushInsteadOf</c> is inert for a fetch, and libgit2 applies it only to a push too), an include,
    /// http.* other than the TLS backend choice, fetch.*/transfer.*/protocol.* behaviour, a proxy command,
    /// submodule recursion, a repository extension, a hooks path, or any remote.* or branch.* key outside the
    /// repository's own config (whose remote section <see cref="LocalUrl"/> already judged). core.sshCommand is
    /// inert: only a local-path remote is fetched in process.
    /// </summary>
    private static bool RefusedForFetch(string rawKey, string? value, bool repositoryLevel)
    {
        var key = rawKey.ToLowerInvariant();
        if (key.StartsWith("url.") && key.EndsWith(".pushinsteadof") && !repositoryLevel) return false;
        if (key.StartsWith("url.") || key.StartsWith("include") || key.StartsWith("fetch.") || key.StartsWith("transfer.")
            || key.StartsWith("protocol.") || key.StartsWith("submodule.") || key.StartsWith("extensions.")
            || key.StartsWith("uploadpack.") || key.StartsWith("lfs.")) return true;
        if (key.StartsWith("http.") && key != "http.sslbackend") return true;
        if (key is "core.gitproxy" or "core.hookspath") return true;
        if (key == "core.repositoryformatversion" && value is not ("0" or "1")) return true;
        if (!repositoryLevel && (key.StartsWith("remote.") || key.StartsWith("branch."))) return true;
        return false;
    }

    /// <summary>
    /// The config files a git child names through its environment and libgit2 never reads: GIT_CONFIG_GLOBAL (it
    /// replaces ~/.gitconfig and the XDG file for git; libgit2 still reads those, and they are judged with the rest
    /// of its view) and GIT_CONFIG_SYSTEM. Each one named, unless the null device, must be an absolute path whose
    /// entries (if it exists) <see cref="RefusedForFetch(string, string?, bool)"/> allows. Injected command-level
    /// config (GIT_CONFIG_PARAMETERS, GIT_CONFIG_COUNT) and the legacy GIT_CONFIG are git's.
    /// </summary>
    private static bool ChildConfigFilesAllowed(IReadOnlyDictionary<string, string?> child, Func<string, bool>? alsoRefused = null)
    {
        string? Env(string name) => child.TryGetValue(name, out var v) ? v : null;
        if (!string.IsNullOrEmpty(Env("GIT_CONFIG_PARAMETERS")) || Env("GIT_CONFIG_COUNT") is { Length: > 0 } count && count != "0"
            || !string.IsNullOrEmpty(Env("GIT_CONFIG"))) return false;
        var nullFile = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        foreach (var name in new[] { "GIT_CONFIG_GLOBAL", "GIT_CONFIG_SYSTEM" })
        {
            if (Env(name) is not { } file) continue;
            if (file == nullFile) continue;
            if (file.Length == 0 || !Path.IsPathFullyQualified(file)) return false;
            if (!File.Exists(file)) continue;
            if (HasContinuedLine(file)) return false;
            using var config = Configuration.BuildFrom(file);
            foreach (var entry in config.Where(e => e.Level == ConfigurationLevel.Local))
            {
                if (RefusedForFetch(entry.Key, entry.Value, repositoryLevel: false) || alsoRefused?.Invoke(entry.Key) == true) return false;
            }
        }
        return true;
    }

    /// <summary>Why the last <see cref="TryFetch"/> on this thread handed the fetch to git (diagnostics and tests).</summary>
    [ThreadStatic] internal static string? LastFetchDecline;

    private static (int ExitCode, string Output)? Declined(string reason)
    {
        LastFetchDecline = reason;
        return null;
    }

    /// <summary>
    /// libgit2's FETCH_HEAD lines: each fetched remote ref's sha and its description up to " of &lt;url&gt;"
    /// (<c>branch 'b'</c>, <c>tag 't'</c>, <c>'refs/x'</c>). A line of another shape is described as itself.
    /// </summary>
    private static List<(string Sha, string Description)> FetchHeadLines(string fetchHead)
    {
        var lines = new List<(string, string)>();
        if (!File.Exists(fetchHead)) return lines;
        foreach (var line in File.ReadAllLines(fetchHead))
        {
            if (line.Length == 0) continue;
            var parts = line.Split('\t');
            var of = parts.Length == 3 ? parts[2].IndexOf(" of ", StringComparison.Ordinal) : -1;
            lines.Add(parts.Length == 3 && GitText.IsOid(parts[0]) && parts[1] is "" or "not-for-merge" && of > 0
                ? (parts[0], parts[2][..of]) : ("", line));
        }
        return lines;
    }

    /// <summary>
    /// FETCH_HEAD as git writes it for one fetched branch: its URL anonymized as git's transport_anonymize_url does
    /// (no user or password, for a scheme URL or an scp-like <c>user@host:path</c>), without trailing slashes or
    /// <c>.git</c>.
    /// </summary>
    private static void WriteFetchHead(string gitDir, string sha, string branch, string url)
    {
        var shown = url;
        var scheme = shown.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0)
        {
            var hostStart = scheme + 3;
            var hostEnd = shown.IndexOf('/', hostStart) is var slash and >= 0 ? slash : shown.Length;
            var at = shown.LastIndexOf('@', hostEnd - 1, hostEnd - hostStart);
            if (at >= 0) shown = shown[..hostStart] + shown[(at + 1)..];
        }
        else if (shown.IndexOf(':') is var colon and > 1 && shown.IndexOf('/') is var firstSlash && (firstSlash < 0 || colon < firstSlash)
                 && shown.IndexOf('@') is var user and >= 0 && user < colon)
            shown = shown[(user + 1)..];
        shown = shown.TrimEnd('/');
        if (shown.Length > 4 && shown.EndsWith(".git", StringComparison.Ordinal)) shown = shown[..^4];
        var path = Path.Combine(gitDir, "FETCH_HEAD");
        var temp = path + ".antiphon-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, sha + "\t\tbranch '" + branch + "' of " + shown + "\n");
        File.Move(temp, path, overwrite: true);
    }
}
