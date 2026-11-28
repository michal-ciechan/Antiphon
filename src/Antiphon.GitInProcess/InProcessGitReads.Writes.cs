using LibGit2Sharp;

namespace Antiphon.GitInProcess;

internal static partial class InProcessGitReads
{
    /// <summary>
    /// <c>update-ref -d &lt;ref&gt;</c> made by libgit2 instead of a git process, for a branch or remote-tracking ref
    /// (<c>refs/heads/</c>, <c>refs/remotes/</c>): the ref, loose or packed, and its reflog removed, under git's own
    /// lock files. A missing ref is exit 0, as git answers it. Null (git runs it) wherever git could do something
    /// else: a reference-transaction hook or core.hooksPath (git would run a hook), config injected through the
    /// environment, an unusual repository (<see cref="Unusual"/>), a symbolic or linked ref, or a name that differs
    /// only in case from another ref where the file system ignores case.
    /// </summary>
    internal static (int ExitCode, string Output)? TryDeleteRef(string repository, IReadOnlyList<string> arguments)
    {
        if (!Enabled || arguments is not ["update-ref", "-d", var name]) return null;
        if (!(name.StartsWith("refs/heads/", StringComparison.Ordinal) || name.StartsWith("refs/remotes/", StringComparison.Ordinal))
            || !IsPlainRef(name)) return null;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_CONFIG_PARAMETERS"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT"))) return null;
        try
        {
            using var repo = new Repository(repository);
            if (Unusual(repo) || CommonDirectory(repo.Info.Path) is not { } common) return null;
            if (File.Exists(Path.Combine(common, "hooks", "reference-transaction"))) return null;
            if (ConfigOf(repo) is not { } view) return null;
            try
            {
                if (view.Config.Get<string>("core.hooksPath") is not null) return null;
            }
            finally
            {
                if (view.Owned) view.Config.Dispose();
            }
            if (RefFileIsLink(repo, name)) return null;
            if (RefsIgnoreCase(repo.Info.Path) && repo.Refs.Any(r => r.CanonicalName != name
                    && string.Equals(r.CanonicalName, name, StringComparison.OrdinalIgnoreCase))) return null;
            var found = repo.Refs[name];
            if (found is null) return HasLooseRef(repo, name) ? null : (0, "");
            if (found is not DirectReference) return null;
            repo.Refs.Remove(found);
            return repo.Refs[name] is null && !HasLooseRef(repo, name) ? (0, "") : null;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or OperationCanceledException))
        {
            return null;
        }
    }
}
