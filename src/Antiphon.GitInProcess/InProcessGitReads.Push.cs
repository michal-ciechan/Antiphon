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
    /// origin's; refs/remotes/origin/&lt;b&gt; is left alone (git 2.43 does; 2.56 updates it, and no caller reads it
    /// before fetching again).</item>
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
    /// The remote is on this disk, so it is read first: its config and hooks, its bareness, and the target ref's old
    /// tip. libgit2 then sends the objects under a scratch ref, and the destination is swapped here from that old tip
    /// (compare-and-swap, as receive-pack does): until the swap nothing anyone reads has changed, so a failure or a
    /// remote that moved is still git's. receive-pack's own upkeep (unpacking small pushes, its gc --auto) is not
    /// done; libgit2 leaves each push as a pack.
    /// </remarks>
    internal static (int ExitCode, string Output)? TryPush(string repository, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> childEnvironment, CancellationToken ct,
        InProcessWriteState? abandoned = null)
    {
        LastFetchDecline = null;
        if (!Enabled || PushShape(arguments) is not { } shape) return null;
        if (!FetchEnvironmentMatches(childEnvironment)) return Declined("environment (" + LastEnvironmentDifference + ")");
        try
        {
            // The remote's receive-pack inherits the child's config files too: receive.*, a shared repository and
            // reflog settings there are its to apply.
            if (!ChildConfigFilesAllowed(childEnvironment, key => key.StartsWith("receive.", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("core.sharedRepository", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("core.logAllRefUpdates", StringComparison.OrdinalIgnoreCase)))
                return Declined("child config file");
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
                // libgit2's push updates the local tracking refs origin's fetch refspec maps the pushed ref to; only
                // the default maps it (and the scratch ref nowhere), as the tracking update below assumes.
                var configured = view.Config.Where(e => e.Level == ConfigurationLevel.Local
                    && e.Key.Equals("remote.origin.fetch", StringComparison.OrdinalIgnoreCase)).Select(e => e.Value).ToList();
                if (configured is not (["+refs/heads/*:refs/remotes/origin/*"] or ["refs/heads/*:refs/remotes/origin/*"]))
                    return Declined("fetch refspec");
            }
            finally
            {
                if (view.Owned) view.Config.Dispose();
            }
            // The park push names the origin's URL itself; any other URL is git's.
            if (shape.Url is { } named && named != url) return Declined("push url");
            if (!IsLocalRemote(url)) return Declined("network remote");
            // The slot publication (a push to origin by name) updates refs/remotes/origin/<b>, as git's does; the park
            // push to the URL leaves it alone (git 2.43 does; 2.56 treats origin's URL as origin and updates it, and no
            // caller reads it before fetching again).
            var tracking = "refs/remotes/origin/" + shape.DestinationRef["refs/heads/".Length..];
            if (shape.Url is null)
            {
                if (repo.Refs[tracking] is { } t && t is not DirectReference) return Declined("symbolic tracking ref");
                if (RefFileIsLink(repo, tracking)) return Declined("linked tracking ref");
                if (RefsIgnoreCase(repo.Info.Path) && repo.Refs.Any(r => r.CanonicalName != tracking
                        && string.Equals(r.CanonicalName, tracking, StringComparison.OrdinalIgnoreCase))) return Declined("case-folded ref");
            }
            // The source: a sha (the park push) or the local branch (the slot publication).
            var source = shape.Source.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? (repo.Refs[shape.Source] as DirectReference)?.Target as Commit
                : repo.Lookup<Commit>(shape.Source);
            if (source is null) return Declined("source");
            var remotePath = LocalRemotePath(url);
            string? remoteOld;
            string? remoteCommonDir;
            using (var remote = new Repository(remotePath))
            {
                if (!remote.Info.IsBare) return Declined("non-bare remote");
                if (CommonDirectory(remote.Info.Path) is not { } remoteCommon
                    || HasHook(Path.Combine(remoteCommon, "hooks"), null)) return Declined("remote hook");
                remoteCommonDir = remoteCommon;
                // The swap below writes the loose ref itself: no reflog (receive-pack writes one where reflogs are on
                // or the ref already has one), and a name on a file system that folds case only where no other ref
                // differs from it by case alone.
                if (remote.Config.Any(e => e.Key.Equals("core.logAllRefUpdates", StringComparison.OrdinalIgnoreCase)
                        && GitRemoteConfigView.GitBool(e.Value ?? "true") != false)
                    || File.Exists(Path.Combine(remoteCommon, "logs", shape.DestinationRef.Replace('/', Path.DirectorySeparatorChar)))
                    // HEAD naming the pushed branch: receive-pack appends to HEAD's reflog as well.
                    || File.Exists(Path.Combine(remoteCommon, "logs", "HEAD")) && remote.Refs.Head is SymbolicReference { TargetIdentifier: var headTarget }
                        && headTarget == shape.DestinationRef)
                    return Declined("remote reflog");
                if (RefsIgnoreCase(remote.Info.Path) && remote.Refs.Any(r => r.CanonicalName != shape.DestinationRef
                        && string.Equals(r.CanonicalName, shape.DestinationRef, StringComparison.OrdinalIgnoreCase))) return Declined("case-folded remote ref");
                // receive-pack's own config, at any level it reads (the repository's, and this process's global and
                // system files the remote child would inherit; a child's own files are judged above).
                if (remote.Config.Any(e => e.Key.StartsWith("receive.", StringComparison.OrdinalIgnoreCase)
                        || e.Key.StartsWith("transfer.", StringComparison.OrdinalIgnoreCase)
                        || e.Key.Equals("core.hooksPath", StringComparison.OrdinalIgnoreCase)
                        || e.Key.Equals("core.sharedRepository", StringComparison.OrdinalIgnoreCase))) return Declined("remote config");
                if (RefFileIsLink(remote, shape.DestinationRef)) return Declined("linked remote ref");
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
                ? "*\t" + src + ":" + shape.DestinationRef + "\t[new branch]"
                : remoteOld == source.Sha
                    ? "=\t" + src + ":" + shape.DestinationRef + "\t[up to date]"
                    : " \t" + src + ":" + shape.DestinationRef + "\t" + remoteOld + ".." + source.Sha;
            if (remoteOld != source.Sha)
            {
                // libgit2's local push writes its destination with force, where receive-pack swaps it only from the tip
                // it advertised. So libgit2 sends the objects to a scratch ref nobody else writes, and the destination
                // is swapped here from the tip read above by git's ref-locking protocol (SwapRef: a ref that moved, or
                // a new one that now exists or clashes, is refused). Until the swap nothing anyone reads has changed,
                // so any failure or a remote that moved is still git's to push or refuse.
                var scratch = "refs/antiphon/inprocess-push/" + Guid.NewGuid().ToString("N");
                var options = new PushOptions
                {
                    OnPushTransferProgress = (_, _, _) => !ct.IsCancellationRequested,
                    OnPackBuilderProgress = (_, _, _) => !ct.IsCancellationRequested,
                };
                string? refused = null;
                options.OnPushStatusError = e => refused = e.Message ?? "rejected";
                // The scratch ref goes, whatever happens from here (a failure, a cancellation, a refusal, the swap).
                try
                {
                    repo.Network.Push(repo.Network.Remotes["origin"], source.Sha + ":" + scratch, options);
                    if (refused is not null) return Declined("scratch push refused");
                    ct.ThrowIfCancellationRequested();
                    // The commit point: the swap publishes, so it is made only if the caller has not abandoned the push.
                    if (abandoned is not null && !abandoned.TryCommit()) return Declined("abandoned by the caller");
                    if (!SwapRef(remoteCommonDir!, shape.DestinationRef, remoteOld, source.Sha)) return Declined("remote moved");
                }
                finally
                {
                    RemoveScratch(remotePath, scratch);
                }
            }
            // Published: from here the answer is success, whatever the local bookkeeping below does. An up-to-date
            // push commits here (the swap above already did; this is then a no-op), so an abandoned one writes nothing.
            if (abandoned is not null && !abandoned.TryCommit()) return Declined("abandoned by the caller");
            if (shape.Url is null)
            {
                try
                {
                    if ((repo.Refs[tracking] as DirectReference)?.TargetIdentifier != source.Sha)
                        repo.Refs.Add(tracking, source.Id, "update by push", allowOverwrite: true);
                }
                catch (LibGit2SharpException) { /* git warns and still exits 0 */ }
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

    /// <summary>
    /// Sets <paramref name="name"/> in the repository at <paramref name="common"/> to <paramref name="newSha"/> only if
    /// it is still <paramref name="oldSha"/> (null: still absent), by git's own ref-locking protocol: the
    /// <c>&lt;ref&gt;.lock</c> file created exclusively (a git writer holding it makes this fail), the current value read
    /// under the lock (the loose file, else packed-refs), the new value written into the lock and renamed over the
    /// ref. False when the ref moved, is symbolic, or the lock could not be taken; nothing is then changed.
    /// </summary>
    internal static bool SwapRef(string common, string name, string? oldSha, string newSha)
    {
        var path = Path.Combine(common, name.Replace('/', Path.DirectorySeparatorChar));
        var lockPath = path + ".lock";
        // A new name must not clash with a ref by directory prefix (refs/heads/a against refs/heads/a/b, loose or
        // packed): git refuses that, and a loose file beside the packed one would break its refs.
        if (oldSha is null && ClashesByPrefix(common, name)) return false;
        var created = new List<string>();
        for (var dir = Path.GetDirectoryName(path); dir is not null && !Directory.Exists(dir); dir = Path.GetDirectoryName(dir))
            created.Add(dir);
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { RemoveEmpty(created); return false; }
        FileStream lockFile;
        try { lockFile = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException) { RemoveEmpty(created); return false; }
        var renamed = false;
        try
        {
            string? current;
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path).Trim();
                if (!GitText.IsOid(text)) return false;
                current = text;
            }
            else
            {
                current = PackedRefValue(common, name, out var readable);
                if (!readable) return false;
            }
            if (!string.Equals(current, oldSha, StringComparison.Ordinal)) return false;
            var bytes = System.Text.Encoding.ASCII.GetBytes(newSha + "\n");
            lockFile.Write(bytes);
            lockFile.Flush(flushToDisk: true);
            lockFile.Dispose();
            // A directory in the way (an empty one left by a deleted ref git would clear) is a refusal, not a throw.
            if (Directory.Exists(path)) return false;
            try { File.Move(lockPath, path, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            renamed = true;
            return true;
        }
        finally
        {
            lockFile.Dispose();
            if (!renamed)
            {
                try { File.Delete(lockPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                RemoveEmpty(created);
            }
        }
    }

    /// <summary>Whether a ref (loose or packed) is a directory prefix of <paramref name="name"/>, or has it as one.</summary>
    private static bool ClashesByPrefix(string common, string name)
    {
        var parts = name.Split('/');
        for (var i = 2; i < parts.Length; i++)
        {
            var prefix = string.Join('/', parts[..i]);
            if (File.Exists(Path.Combine(common, prefix.Replace('/', Path.DirectorySeparatorChar)))
                || PackedRefValue(common, prefix, out _) is not null) return true;
        }
        var below = Path.Combine(common, name.Replace('/', Path.DirectorySeparatorChar));
        if (Directory.Exists(below) && Directory.EnumerateFileSystemEntries(below, "*", SearchOption.AllDirectories).Any()) return true;
        var packed = Path.Combine(common, "packed-refs");
        if (!File.Exists(packed)) return false;
        try
        {
            using var stream = new FileStream(packed, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
                if (line.Length > 41 && line[40] == ' ' && line.AsSpan(41).StartsWith(name + "/")) return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Removes the directories (deepest first) a refused swap created, while they are empty.</summary>
    private static void RemoveEmpty(List<string> created)
    {
        foreach (var dir in created)
            try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The value packed-refs records for <paramref name="name"/>, or null (<paramref name="readable"/> false when the file could not be read).</summary>
    private static string? PackedRefValue(string common, string name, out bool readable)
    {
        readable = true;
        var packed = Path.Combine(common, "packed-refs");
        if (!File.Exists(packed)) return null;
        try
        {
            using var stream = new FileStream(packed, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length > 41 && line[40] == ' ' && line.AsSpan(41).SequenceEqual(name) && GitText.IsOid(line[..40]))
                    return line[..40];
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            readable = false;
            return null;
        }
    }

    /// <summary>Removes the scratch ref a push sent its objects under (its objects stay, unreferenced, as a refused git push's would).</summary>
    private static void RemoveScratch(string remotePath, string scratch)
    {
        try
        {
            using var remote = new Repository(remotePath);
            if (remote.Refs[scratch] is { } r) remote.Refs.Remove(r);
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException) { }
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
