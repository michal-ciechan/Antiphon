using LibGit2Sharp;

namespace Antiphon.GitInProcess;

internal static partial class InProcessGitReads
{
    /// <summary>
    /// The runner's single-branch fetches made by libgit2 instead of a git process:
    /// <c>fetch origin &lt;branch&gt;</c> and <c>fetch origin +refs/heads/&lt;branch&gt;:refs/remotes/origin/&lt;branch&gt;</c>.
    /// Both leave what their callers read the way git does: <c>refs/remotes/origin/&lt;branch&gt;</c> forced to the
    /// remote's tip (git's opportunistic update under the default refspec, or the explicit one), and FETCH_HEAD's
    /// first line <c>&lt;sha&gt;\t\tbranch '&lt;branch&gt;' of &lt;url&gt;</c>. One deliberate difference: no tag is
    /// followed (git's default auto-follow would add the tags pointing into the fetched history; libgit2's own takes
    /// others too, so it is off), and no runner caller reads a tag. Exit 0 and nothing printed, or null to run git: anything libgit2
    /// cannot prove it does the same way (config git would read differently, a hook, an environment that differs
    /// from this process's, a submodule, an unusual repository, a branch the remote does not have) and every libgit2
    /// failure (connect, authentication, transfer), which git then repeats and reports in its own words. A fetch
    /// is idempotent: a partial libgit2 fetch followed by git's is the same as git's alone.
    /// </summary>
    /// <remarks>
    /// The transport is libgit2's: a local path is read directly, https through the platform's TLS (WinHTTP on
    /// Windows, OpenSSL elsewhere), ssh by running the system <c>ssh</c> as git does (libgit2's exec transport honours
    /// core.sshCommand and GIT_SSH, but in 1.8 not GIT_SSH_COMMAND, which leaves an ssh fetch to git; ssh_config applies), so a host's ssh identity and known hosts apply. libgit2 asks no credential
    /// helper: a remote that needs credentials fails here and git fetches. libgit2 runs no auto gc or maintenance
    /// (a runner child disables both anyway) and writes the received pack as a pack.
    /// </remarks>
    internal static (int ExitCode, string Output)? TryFetch(string repository, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> childEnvironment, CancellationToken ct)
    {
        LastFetchDecline = null;
        if (!Enabled || FetchShape(arguments) is not { } shape) return null;
        var branch = shape.Branch;
        if (!FetchEnvironmentMatches(childEnvironment)) return Declined("environment");
        byte[]? previousFetchHead = null;
        string? fetchHead = null;
        var fetched = false;
        try
        {
            if (!ChildConfigFilesAllowed(childEnvironment, out var childSshCommand)) return Declined("child config file");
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
                // opportunistic update): forced only under the forced default, absent without one. libgit2 forces it.
                if (!shape.Explicit)
                {
                    var refspecs = view.Config.Where(e => e.Level == ConfigurationLevel.Local
                        && e.Key.Equals("remote.origin.fetch", StringComparison.OrdinalIgnoreCase)).Select(e => e.Value).ToList();
                    if (refspecs is not ["+refs/heads/*:refs/remotes/origin/*"]) return Declined("fetch refspec");
                }
                if (IsSshUrl(url) && SshCommandDiffers(view.Config, childEnvironment, childSshCommand))
                    return Declined("ssh command");
                if (IsHttpUrl(url) && ProxyVariableSet(childEnvironment)) return Declined("proxy environment");
            }
            finally
            {
                if (view.Owned) view.Config.Dispose();
            }
            var remoteRef = "refs/heads/" + branch;
            var tracking = "refs/remotes/origin/" + branch;
            if (RefFileIsLink(repo, tracking)) return Declined("linked tracking ref");
            if (RefsIgnoreCase(repo.Info.Path) && repo.Refs.Any(r => r.CanonicalName != tracking
                    && string.Equals(r.CanonicalName, tracking, StringComparison.OrdinalIgnoreCase))) return Declined("case-folded ref");
            if (repo.Refs[tracking] is { } existing && existing is not DirectReference) return Declined("symbolic tracking ref");
            ct.ThrowIfCancellationRequested();
            var options = new FetchOptions
            {
                // No tags: libgit2's auto-follow also takes tags outside the fetched history, git's takes only those
                // into it, and no runner caller reads a tag (the slot pool's own refresh fetches with --no-tags).
                TagFetchMode = TagFetchMode.None,
                Prune = false,
                OnTransferProgress = _ => !ct.IsCancellationRequested,
                OnProgress = _ => !ct.IsCancellationRequested,
                // A cancelled fetch (the caller's budget spent) writes no ref, even one that finishes afterwards.
                OnUpdateTips = (_, _, _) => !ct.IsCancellationRequested,
            };
            // libgit2 rewrites FETCH_HEAD with what the remote had; a stale one must not stand for this fetch. The
            // previous one is put back if git is to run instead.
            fetchHead = Path.Combine(repo.Info.Path, "FETCH_HEAD");
            previousFetchHead = File.Exists(fetchHead) ? File.ReadAllBytes(fetchHead) : null;
            File.Delete(fetchHead);
            fetched = true;
            // The bare name as git's remote lookup reads it: refs/<name> and refs/tags/<name> outrank refs/heads/<name>.
            // Fetched into FETCH_HEAD only, they show whether the remote has either (git would fetch that instead).
            string[] refspecs2 = shape.Explicit
                ? ["+" + remoteRef + ":" + tracking]
                : ["+" + remoteRef + ":" + tracking, "refs/" + branch, "refs/tags/" + branch];
            Commands.Fetch(repo, "origin", refspecs2, options,
                "fetch origin " + (shape.Explicit ? "+" + remoteRef + ":" + tracking : branch));
            ct.ThrowIfCancellationRequested();
            var heads = FetchHeadLines(fetchHead);
            if (heads.Any(h => h.Description != "branch '" + branch + "'")) return Restore("another remote ref of that name");
            // A branch the remote lacks is absent there (libgit2 fetches nothing for it, where git fails): git answers.
            if (heads is not [{ Sha: var sha }] || repo.Lookup<Commit>(sha) is null) return Restore("branch absent on the remote");
            if (repo.Refs[tracking] is not DirectReference { TargetIdentifier: var updated } || updated != sha) return Restore("tracking ref not updated");
            ct.ThrowIfCancellationRequested();
            WriteFetchHead(repo.Info.Path, sha, branch, url);
            fetched = false;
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

        void RestoreFetchHead()
        {
            if (!fetched || fetchHead is null) return;
            fetched = false;
            try
            {
                if (previousFetchHead is null) File.Delete(fetchHead);
                else File.WriteAllBytes(fetchHead, previousFetchHead);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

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
                // The file the child names is judged itself (ChildConfigFilesAllowed), and libgit2's own view too.
                || comparer.Equals(name, "GIT_CONFIG_GLOBAL") || comparer.Equals(name, "GIT_CONFIG_SYSTEM");
            if (!allowed) return false;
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
    /// judged separately, and only for an ssh remote (<see cref="SshCommandDiffers"/>).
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
    /// <paramref name="sshCommands"/>: for each of the two variables the child sets, the core.sshCommand its file
    /// gives (null for none, or the null device).
    /// </summary>
    private static bool ChildConfigFilesAllowed(IReadOnlyDictionary<string, string?> child,
        out Dictionary<string, string?> sshCommands)
    {
        sshCommands = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? Env(string name) => child.TryGetValue(name, out var v) ? v : null;
        if (!string.IsNullOrEmpty(Env("GIT_CONFIG_PARAMETERS")) || !string.IsNullOrEmpty(Env("GIT_CONFIG_COUNT"))
            || !string.IsNullOrEmpty(Env("GIT_CONFIG"))) return false;
        var nullFile = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        foreach (var name in new[] { "GIT_CONFIG_GLOBAL", "GIT_CONFIG_SYSTEM" })
        {
            if (Env(name) is not { } file) continue;
            sshCommands[name] = null;
            if (file == nullFile) continue;
            if (file.Length == 0 || !Path.IsPathFullyQualified(file)) return false;
            if (!File.Exists(file)) continue;
            if (HasContinuedLine(file)) return false;
            using var config = Configuration.BuildFrom(file);
            foreach (var entry in config.Where(e => e.Level == ConfigurationLevel.Local))
            {
                if (RefusedForFetch(entry.Key, entry.Value, repositoryLevel: false)) return false;
                if (entry.Key.Equals("core.sshCommand", StringComparison.OrdinalIgnoreCase)) sshCommands[name] = entry.Value;
            }
        }
        return true;
    }

    /// <summary>
    /// Whether the ssh program a git child would run for an ssh remote can differ from libgit2's. libgit2 1.8's exec
    /// transport reads GIT_SSH and core.sshCommand (of its own config levels) but not GIT_SSH_COMMAND, and splits the
    /// command itself where git hands it to a shell: so any ssh variable in the environment, a core.sshCommand git
    /// would take from a level libgit2 does not read (the child's own global or system file, or one the child turns
    /// off), or a command beyond words of plain path and option characters, is git's.
    /// </summary>
    private static bool SshCommandDiffers(Configuration view, IReadOnlyDictionary<string, string?> child,
        Dictionary<string, string?> childFiles)
    {
        foreach (var name in new[] { "GIT_SSH", "GIT_SSH_COMMAND", "GIT_SSH_VARIANT" })
            if (child.TryGetValue(name, out var v) && !string.IsNullOrEmpty(v)) return true;
        string? At(params ConfigurationLevel[] levels) => view
            .Where(e => levels.Contains(e.Level) && e.Key.Equals("core.sshCommand", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Value).LastOrDefault();
        var local = At(ConfigurationLevel.Local);
        var global = At(ConfigurationLevel.Global, ConfigurationLevel.Xdg);
        var system = At(ConfigurationLevel.System, ConfigurationLevel.ProgramData);
        var libgit2 = local ?? global ?? system;
        var noSystem = child.TryGetValue("GIT_CONFIG_NOSYSTEM", out var nosys) && nosys is "1" or "true" or "yes";
        var gitGlobal = childFiles.TryGetValue("GIT_CONFIG_GLOBAL", out var g) ? g : global;
        var gitSystem = noSystem ? null : childFiles.TryGetValue("GIT_CONFIG_SYSTEM", out var s) ? s : system;
        var git = local ?? gitGlobal ?? gitSystem;
        if (!string.Equals(git, libgit2, StringComparison.Ordinal)) return true;
        return git is not null && (string.IsNullOrWhiteSpace(git)
            || !git.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '/' or ':' or '=' or '@'));
    }

    private static bool IsHttpUrl(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>A proxy variable git's curl honours; libgit2's proxy handling is not proven the same, so git fetches.</summary>
    private static bool ProxyVariableSet(IReadOnlyDictionary<string, string?> child) =>
        child.Any(e => !string.IsNullOrEmpty(e.Value) && e.Key.ToLowerInvariant() is "http_proxy" or "https_proxy" or "all_proxy");


    /// <summary>An ssh URL as git reads one: <c>ssh://</c>, <c>git+ssh://</c>, <c>ssh+git://</c>, or scp-like <c>[user@]host:path</c>.</summary>
    private static bool IsSshUrl(string url)
    {
        if (url.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("git+ssh://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("ssh+git://", StringComparison.OrdinalIgnoreCase)) return true;
        if (url.Contains("://", StringComparison.Ordinal)) return false;
        var colon = url.IndexOf(':');
        var slash = url.IndexOfAny(['/', '\\']);
        // A drive letter (C:/...) is a local path, as git reads it on Windows.
        return colon > 1 && (slash < 0 || colon < slash);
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
