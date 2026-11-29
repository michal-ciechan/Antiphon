using LibGit2Sharp;

namespace Antiphon.GitInProcess;

internal static partial class InProcessGitReads
{
    /// <summary>
    /// The runner's single-ref pushes to a local, bare origin made by libgit2 instead of a git process:
    /// <list type="bullet">
    /// <item><c>push --porcelain --no-follow-tags --recurse-submodules=no -- &lt;origin url&gt; &lt;sha&gt;:refs/heads/&lt;b&gt;</c>
    /// (the park publication): git's porcelain report, <c>To &lt;url&gt;</c>, one status line and <c>Done</c>. The
    /// summary of an update carries full object ids (git abbreviates them; the caller resolves either). The URL is
    /// origin's, so git treats it as that remote and updates refs/remotes/origin/&lt;b&gt;, as libgit2 does.</item>
    /// <item><c>push origin refs/heads/&lt;b&gt;:refs/heads/&lt;b&gt;</c> (the slot publication): exit 0, and
    /// refs/remotes/origin/&lt;b&gt; updated as git's push to a named remote updates it.</item>
    /// </list>
    /// Only what git would accept is pushed: a new ref, a fast-forward (the remote's old tip present here and an
    /// ancestor), or an equal tip (git's "up to date": nothing is written). Everything else is git's to refuse or
    /// make, in its own words: a non-fast-forward, anything the remote would decide itself (a hook, receive.* or
    /// transfer.* config, a non-bare remote), a local pre-push or reference-transaction hook, push or URL config,
    /// the environment differing from this process's, a network remote (libgit2's transports cannot be timed out
    /// or killed like a git child), and every libgit2 failure. Null to run git.
    /// </summary>
    /// <remarks>
    /// A push is not idempotent the way a fetch is, so it is declined only before libgit2 has sent anything; once
    /// the push has started its outcome is the answer (a failure after that is exit 1, as a rejected push is). The
    /// remote is on this disk, so it is read first: its config and hooks, its bareness, and the target ref's old tip.
    /// </remarks>
    internal static (int ExitCode, string Output)? TryPush(string repository, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> childEnvironment, CancellationToken ct,
        System.Runtime.CompilerServices.StrongBox<bool>? abandoned = null)
    {
        LastFetchDecline = null;
        if (!Enabled || PushShape(arguments) is not { } shape) return null;
        if (!FetchEnvironmentMatches(childEnvironment)) return Declined("environment (" + LastEnvironmentDifference + ")");
        try
        {
            if (!ChildConfigFilesAllowed(childEnvironment)) return Declined("child config file");
            using var repo = new Repository(repository);
            if (Unusual(repo) || CommonDirectory(repo.Info.Path) is not { } common) return Declined("unusual repository");
            if (HasHook(Path.Combine(common, "hooks"), "pre-push", "reference-transaction")) return Declined("local hook");
            if (HasContinuedLine(Path.Combine(common, "config"))) return Declined("continued config line");
            if (ConfigOf(repo) is not { } view) return Declined("per-worktree config");
            string url;
            try
            {
                if (LocalUrl(view.Config, "origin", refusePushUrl: true) is not { } local) return Declined("origin config");
                url = local;
                if (view.Config.Any(e => RefusedForFetch(e)
                        || e.Key.StartsWith("push.", StringComparison.OrdinalIgnoreCase)
                        || e.Key.StartsWith("url.", StringComparison.OrdinalIgnoreCase)
                        || e.Key.Equals("remote.origin.push", StringComparison.OrdinalIgnoreCase)))
                    return Declined("config entry");
            }
            finally
            {
                if (view.Owned) view.Config.Dispose();
            }
            // The park push names the origin's URL itself; any other URL is git's.
            if (shape.Url is { } named && named != url) return Declined("push url");
            if (!IsLocalRemote(url)) return Declined("network remote");
            // git updates origin's tracking ref after the push (a URL equal to origin's is that remote to git), as
            // libgit2's push through origin does.
            var tracking = "refs/remotes/origin/" + shape.DestinationRef["refs/heads/".Length..];
            if (repo.Refs[tracking] is { } t && t is not DirectReference) return Declined("symbolic tracking ref");
            // The source: a sha (the park push) or the local branch (the slot publication).
            var source = shape.Source.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? (repo.Refs[shape.Source] as DirectReference)?.Target as Commit
                : repo.Lookup<Commit>(shape.Source);
            if (source is null) return Declined("source");
            string? remoteOld;
            using (var remote = new Repository(LocalRemotePath(url)))
            {
                if (!remote.Info.IsBare) return Declined("non-bare remote");
                if (CommonDirectory(remote.Info.Path) is not { } remoteCommon
                    || HasHook(Path.Combine(remoteCommon, "hooks"), null)) return Declined("remote hook");
                if (remote.Config.Any(e => e.Level == ConfigurationLevel.Local
                        && (e.Key.StartsWith("receive.", StringComparison.OrdinalIgnoreCase)
                            || e.Key.StartsWith("transfer.", StringComparison.OrdinalIgnoreCase)
                            || e.Key.Equals("core.hooksPath", StringComparison.OrdinalIgnoreCase)))) return Declined("remote config");
                var target = remote.Refs[shape.DestinationRef];
                if (target is not null and not DirectReference) return Declined("symbolic remote ref");
                remoteOld = (target as DirectReference)?.TargetIdentifier;
            }
            if (remoteOld is not null && remoteOld != source.Sha
                && (repo.Lookup<Commit>(remoteOld) is not { } old || repo.ObjectDatabase.FindMergeBase(old, source)?.Sha != remoteOld))
                return Declined("not a fast-forward");
            ct.ThrowIfCancellationRequested();
            var src = shape.Source;
            var status = remoteOld is null
                ? "*\t" + src + ":" + shape.DestinationRef + "\t" + (shape.DestinationRef.StartsWith("refs/heads/", StringComparison.Ordinal) ? "[new branch]" : "[new reference]")
                : remoteOld == source.Sha
                    ? "=\t" + src + ":" + shape.DestinationRef + "\t[up to date]"
                    : " \t" + src + ":" + shape.DestinationRef + "\t" + remoteOld + ".." + source.Sha;
            if (remoteOld != source.Sha)
            {
                string? rejected = null;
                var options = new PushOptions
                {
                    OnPushTransferProgress = (_, _, _) => !ct.IsCancellationRequested,
                    OnPackBuilderProgress = (_, _, _) => !ct.IsCancellationRequested,
                    OnPushStatusError = e => rejected = e.Message ?? "rejected",
                };
                var remoteHandle = repo.Network.Remotes["origin"];
                // From here on the push may have reached the remote: its outcome is the answer, never git's retry.
                try
                {
                    repo.Network.Push(remoteHandle, source.Sha + ":" + shape.DestinationRef, options);
                }
                catch (Exception ex) when (ex is LibGit2SharpException)
                {
                    // Cancelled mid-push: uncertain publication, as a killed git push is.
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    rejected = ex.Message;
                }
                if (rejected is not null) return (1, "To " + url + "\n!\t" + src + ":" + shape.DestinationRef + "\t[remote rejected]\nDone\n");
            }
            return shape.Url is null ? (0, "") : (0, "To " + url + "\n" + status + "\nDone\n");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return Declined("libgit2: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Whether <paramref name="arguments"/> is a push <see cref="TryPush"/> takes.</summary>
    internal static bool IsSingleRefPush(IReadOnlyList<string> arguments) => PushShape(arguments) is not null;

    /// <summary>The source, destination ref and (for the park form) the URL named; null for any other push.</summary>
    private static (string Source, string DestinationRef, string? Url)? PushShape(IReadOnlyList<string> arguments)
    {
        string spec;
        string? url = null;
        if (arguments is ["push", "--porcelain", "--no-follow-tags", "--recurse-submodules=no", "--", var u, var s])
        {
            (url, spec) = (u, s);
            var colon = spec.IndexOf(':');
            if (colon != 40 || !GitText.IsOid(spec[..40])) return null;
        }
        else if (arguments is ["push", "origin", var s2]) spec = s2;
        else return null;
        var split = spec.IndexOf(':');
        if (split <= 0 || spec.IndexOf(':', split + 1) >= 0) return null;
        var (source, destination) = (spec[..split], spec[(split + 1)..]);
        if (!destination.StartsWith("refs/heads/", StringComparison.Ordinal) || !IsPlainRef(destination)
            || destination.Contains('*')) return null;
        // The slot publication pushes a branch to the same name.
        if (url is null && source != destination) return null;
        return (source, destination, url);
    }

    /// <summary>Whether <paramref name="hooks"/> holds a hook git would run: one of <paramref name="names"/>, or any (null).</summary>
    private static bool HasHook(string hooks, params string[]? names)
    {
        if (!Directory.Exists(hooks)) return false;
        foreach (var file in Directory.EnumerateFileSystemEntries(hooks))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".sample", StringComparison.Ordinal)) continue;
            if (names is null || names.Length == 0 || names.Contains(name, StringComparer.Ordinal)) return true;
        }
        return false;
    }
}
