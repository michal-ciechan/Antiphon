using Antiphon.HostCleanup.Checkpoints;
using System.ComponentModel;
using System.Globalization;

namespace Antiphon.Checkpoints;

public enum DeleteDisposition
{
    Deleted,
    DryRun,
    Skipped,
    Refused,
}

public sealed class DeleteResult
{
    public DeleteDisposition Disposition { get; init; }
    public string Path { get; init; } = "";
    public string? Reason { get; init; }
}

public sealed class DeleteOwnership
{
    public string IsolatedRoot { get; init; } = "";
    public IReadOnlyCollection<string>? CreatedPaths { get; init; }
    public bool RequireInventory { get; init; } = true;
    public bool RequireBinName { get; init; } = true;
    public bool DryRun { get; init; }
    public bool AllowOutsideRepository { get; init; }
    public bool StampFile { get; init; }
    public bool FileOnly { get; init; }
    public string? GitExecutable { get; init; }
    public int GitTimeoutMilliseconds { get; init; } = 15_000;
}

public static class SafeDelete
{
    public static DeleteResult Apply(string path, DeleteOwnership ownership, Action? beforeDelete = null, Func<string?>? inventoryCheck = null) =>
        new CheckpointDelete(CheckpointCleanupDefaults.Context).Apply(path, ownership, beforeDelete, inventoryCheck);
    internal static DeleteResult ApplyToolCopy(string path, DeleteOwnership ownership, ToolCopyAuthority authority,
        Action? beforeDelete = null) =>
        new CheckpointDelete(CheckpointCleanupDefaults.Context).ApplyToolCopy(path, ownership, authority, beforeDelete);
    public static string? Refusal(string path, DeleteOwnership ownership) =>
        new CheckpointDelete(CheckpointCleanupDefaults.Context).Refusal(path, ownership);
    public static DeleteResult DeleteCreatedFile(string path) =>
        new CheckpointDelete(CheckpointCleanupDefaults.Context).DeleteCreatedFile(path);
    public static DeleteResult DeleteCreatedTree(string path) =>
        new CheckpointDelete(CheckpointCleanupDefaults.Context).DeleteCreatedTree(path);
    public static DeleteOwnership Stamp(string repositoryRoot, string? gitExecutable = null) =>
        new CheckpointDelete(CheckpointCleanupDefaults.Context).Stamp(repositoryRoot, gitExecutable);
    public static string? ExistingPathRefusal(string path, string? gitExecutable = null, int? timeoutMs = null) =>
        new CheckpointDelete(CheckpointCleanupDefaults.Context).ExistingPathRefusal(path, gitExecutable, timeoutMs);
    public static string? PreflightRoots(string repository, IReadOnlyCollection<string> roots, string? gitExecutable = null, int? timeoutMs = null, int? commandLineBudget = null) =>
        new CheckpointDelete(CheckpointCleanupDefaults.Context).PreflightRoots(repository, roots, gitExecutable, timeoutMs, commandLineBudget);
}

public sealed class CheckpointDelete(CheckpointCleanupContext context)
{
    private ICheckpointCleanupIo Io => context.Io;
    private CheckpointWrite SafeWrite => new(context);
    private CheckpointOutputLedger OwnedOutputLedger => new(context);
    private const int GitTimeoutMs = 15_000;
    private const int MaxEntries = 10_000;

    public DeleteResult Apply(string path, DeleteOwnership ownership, Action? beforeDelete = null, Func<string?>? inventoryCheck = null)
        => ApplyCore(path, ownership, beforeDelete, inventoryCheck, null);

    internal DeleteResult ApplyToolCopy(string path, DeleteOwnership ownership, ToolCopyAuthority authority,
        Action? beforeDelete = null) =>
        ApplyCore(path, ownership, beforeDelete, () => authority.Check(tracked: false), authority);

    private DeleteResult ApplyCore(string path, DeleteOwnership ownership, Action? beforeDelete,
        Func<string?>? inventoryCheck, ToolCopyAuthority? toolAuthority)
    {
        var full = Canonical(path);
        var reason = full is null ? "path-unsafe" : Evaluate(full, ownership);
        if (reason is not null)
            return new DeleteResult { Disposition = DeleteDisposition.Refused, Path = full ?? path, Reason = reason };
        if (!Exists(full!))
            return new DeleteResult { Disposition = DeleteDisposition.Skipped, Path = full!, Reason = null };

        beforeDelete?.Invoke();
        // The recheck after beforeDelete repeats every check but the tracked lookup, which this delete made once above
        // (owner decision 2026-12-17: one tracked check per delete; a path tracked mid-delete is the accepted residue).
        reason = Evaluate(full!, ownership, trackedChecked: true) ?? inventoryCheck?.Invoke();
        if (reason is not null)
            return new DeleteResult { Disposition = DeleteDisposition.Refused, Path = full!, Reason = reason };
        if (ownership.DryRun)
            return new DeleteResult { Disposition = DeleteDisposition.DryRun, Path = full!, Reason = null };

        if (ownership.FileOnly)
        {
            if (!SafeWrite.MatchesCreation(full!))
                return new DeleteResult { Disposition = DeleteDisposition.Refused, Path = full!, Reason = "left in place: " + full + "; current-process creation record missing or changed" };
            if (context.Registry.Identity(full!) is not { } expected)
                return new DeleteResult { Disposition = DeleteDisposition.Refused, Path = full!, Reason = "left in place: " + full + "; current-process creation record missing or changed" };
            Io.DeleteAnchored(full!, expected, directory: false);
        }
        else
        {
            var custody = toolAuthority is null ? OwnedOutputLedger.Remove(full!, false, trackedChecked: true) : toolAuthority.Remove(full!, trackedChecked: true);
            if (custody is not null) return new DeleteResult { Disposition = DeleteDisposition.Refused, Path = full!, Reason = custody };
        }
        return new DeleteResult { Disposition = DeleteDisposition.Deleted, Path = full!, Reason = null };
    }

    public string? Refusal(string path, DeleteOwnership ownership)
    {
        var full = Canonical(path);
        return full is null ? "path-unsafe" : Evaluate(full, ownership);
    }

    public DeleteResult DeleteCreatedFile(string path)
    {
        var full = Canonical(path);
        var parent = full is null ? null : Path.GetDirectoryName(full);
        if (full is null || parent is null)
            return new DeleteResult { Disposition = DeleteDisposition.Refused, Path = path, Reason = "path-unsafe" };
        return Apply(full, Private(parent, full, fileOnly: true));
    }

    public DeleteResult DeleteCreatedTree(string path)
    {
        var full = Canonical(path);
        var parent = full is null ? null : Path.GetDirectoryName(full);
        if (full is null || parent is null)
            return new DeleteResult { Disposition = DeleteDisposition.Refused, Path = path, Reason = "path-unsafe" };
        return Apply(full, Private(parent, full, fileOnly: false));
    }

    public DeleteOwnership Stamp(string repositoryRoot, string? gitExecutable = null) => new()
    {
        IsolatedRoot = repositoryRoot,
        RequireInventory = false,
        RequireBinName = false,
        AllowOutsideRepository = true,
        StampFile = true,
        FileOnly = true,
        GitExecutable = gitExecutable,
    };

    private DeleteOwnership Private(string root, string path, bool fileOnly) => new()
    {
        IsolatedRoot = root,
        CreatedPaths = [path],
        RequireInventory = true,
        RequireBinName = false,
        AllowOutsideRepository = true,
        FileOnly = fileOnly,
    };

    private string? Evaluate(string full, DeleteOwnership ownership, bool trackedChecked = false)
    {
        var reparse = ReparseReason(full, ownership.IsolatedRoot);
        if (reparse is not null)
            return reparse;
        if (!string.IsNullOrWhiteSpace(ownership.IsolatedRoot) && !context.IsStrictlyInside(ownership.IsolatedRoot, full))
            return "outside-isolated-root";
        if (ownership.StampFile)
        {
            var parent = Path.GetFileName(Path.GetDirectoryName(full) ?? "");
            if (!string.Equals(Path.GetFileName(full), "checkpoint-build-source.json", StringComparison.Ordinal)
                || !CheckpointOutputNames.IsIsolatedOutputId(parent))
                return "not-isolated-output";
        }
        else if (ownership.RequireBinName && !CheckpointOutputNames.IsIsolatedOutputId(Path.GetFileName(full)))
            return "not-isolated-output";
        if (ownership.RequireInventory)
        {
            if (ownership.CreatedPaths is null)
                return "inventory-missing";
            if (!Listed(ownership.CreatedPaths, full))
                return "not-created-by-run";
        }

        var git = GitRefusal(full, ownership.AllowOutsideRepository, ownership.GitExecutable, ownership.GitTimeoutMilliseconds, trackedChecked);
        if (git is not null)
            return git;
        if (ownership.FileOnly || !Io.DirectoryExists(full))
            return null;
        return TreeReason(full);
    }

    private string? ReparseReason(string full, string? isolatedRoot)
    {
        for (var current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (!IsReparse(current))
                continue;
            var target = LinkTargetOf(current);
            if (target is not null && !string.IsNullOrWhiteSpace(isolatedRoot))
            {
                var resolved = ResolveTarget(current, target);
                if (resolved is null || !context.IsStrictlyInside(isolatedRoot, resolved))
                    return "reparse-outside-root";
            }

            return "reparse-point";
        }

        return null;
    }

    // An existing path may not be replaced until the same tracked-file and link checks a delete uses
    // have succeeded. A missing path is a create, not an overwrite.
    public string? ExistingPathRefusal(string path, string? gitExecutable = null, int? timeoutMs = null)
    {
        if (!Io.FileExists(path) && !Io.DirectoryExists(path))
            return null;
        var full = Canonical(path);
        if (full is null)
            return "path-unsafe";
        var reparse = ReparseReason(full, null);
        if (reparse is not null)
            return reparse;
        return GitRefusal(full, allowOutsideRepository: true, gitExecutable, timeoutMs ?? GitTimeoutMs);
    }

    private string? TreeReason(string root)
    {
        if (IsGitMetadataName(root))
            return "nested_repository";
        var pending = new Stack<string>();
        pending.Push(root);
        var seen = 0;
        while (pending.Count > 0)
        {
            var path = pending.Pop();
            if (++seen > MaxEntries)
                return "unsafe-tree";
            if (IsReparse(path))
                return "reparse-point";
            if (IsGitMetadataName(path))
                return "nested_repository";
            try
            {
                if ((Io.Attributes(path) & FileAttributes.Directory) == 0)
                    continue;
                foreach (var child in Io.Enumerate(path))
                {
                    // Name check before push: do not follow a link, and do not enter .git.
                    if (IsGitMetadataName(child))
                        return "nested_repository";
                    pending.Push(child);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "unsafe-tree";
            }
        }

        return null;
    }

    private bool IsGitMetadataName(string path) =>
        string.Equals(Path.GetFileName(path), ".git", StringComparison.Ordinal);

    // A git answer is required. No metadata is "not a repository", and that is a refusal
    // unless the caller proved this file sits outside any repository.
    // trackedChecked: this operation already asked the tracked-path question for this path; the repository checks
    // still run, the lookup does not.
    private string? GitRefusal(string full, bool allowOutsideRepository, string? gitExecutable, int timeoutMs, bool trackedChecked = false)
    {
        var start = Io.DirectoryExists(full) && !IsReparse(full) ? full : Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(start))
            return "path-unsafe";
        var owner = FindOwner(start);
        if (owner is null)
            return allowOutsideRepository ? null : "not-a-repository";
        if (trackedChecked)
            return null;
        if (Answered(owner, [full], [], gitExecutable, out var answer))
            return answer;

        var git = string.IsNullOrWhiteSpace(gitExecutable) ? "git" : gitExecutable;
        var top = RunGit(git, owner, ["-C", owner, "rev-parse", "--show-toplevel"], timeoutMs);
        if (top.Failure is not null)
            return top.Failure;
        if (top.ExitCode != 0)
            return top.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)
                ? "not-a-repository"
                : "git-failed";
        var toplevel = top.Stdout.Trim();
        if (toplevel.Length == 0)
            return "git-failed";

        var listed = RunGit(git, toplevel, [.. LsFiles(toplevel), full], timeoutMs);
        if (listed.Failure is not null)
            return listed.Failure;
        if (listed.ExitCode != 0)
            return listed.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)
                ? "not-a-repository"
                : "git-failed";
        return listed.Stdout.Length == 0 ? FoldedMatch(git, toplevel, [full], timeoutMs) : "tracked";
    }

    // git's --icase-pathspecs folds ASCII only, while NTFS also folds non-ASCII letters: C:\repo\ädir\é.txt opens the
    // tracked ÄDir/É.txt that git calls untracked. So on Windows, when git found nothing and a path's part inside the
    // checkout holds a non-ASCII character (or cannot be placed under the root as spelled), one full listing of the
    // index is compared with Unicode case folding (OrdinalIgnoreCase: an entry equal to the path or under it).
    // A match is tracked; a failed or undecodable listing refuses. ASCII-only paths start no extra child.
    private string? FoldedMatch(string git, string root, IReadOnlyCollection<string> fulls, int timeoutMs)
    {
        if (Io.Platform != CheckpointPlatform.Windows)
            return null;
        var rootSlash = root.Replace('\\', '/').TrimEnd('/');
        var relatives = new List<string>();
        foreach (var full in fulls)
        {
            var spelled = full.Replace('\\', '/').TrimEnd('/');
            string? relative = string.Equals(spelled, rootSlash, StringComparison.OrdinalIgnoreCase) ? ""
                : spelled.StartsWith(rootSlash + "/", StringComparison.OrdinalIgnoreCase) ? spelled[(rootSlash.Length + 1)..]
                : null;
            if (relative is null)
            {
                if (spelled.Any(c => c > 0x7F)) return "git-failed";
                continue;
            }
            if (relative.Any(c => c > 0x7F))
                relatives.Add(relative);
        }
        if (relatives.Count == 0)
            return null;
        var listed = RunGit(git, root, ["-C", root, "ls-files", "-z", "--", "."], timeoutMs);
        if (listed.Failure is not null)
            return listed.Failure;
        if (listed.ExitCode != 0 || listed.Stdout.Contains('\uFFFD'))
            return "git-failed";
        var entries = listed.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (var relative in relatives)
            foreach (var entry in entries)
                if (relative.Length == 0
                    || string.Equals(entry, relative, StringComparison.OrdinalIgnoreCase)
                    || entry.StartsWith(relative + "/", StringComparison.OrdinalIgnoreCase))
                    return "tracked";
        return null;
    }

    // The tracked-path question through the context's answerer (CheckpointCleanupContext.TrackedPaths): true with its
    // reason (null untracked, "tracked", or a refusal), or false when git answers instead: a caller that names its own
    // git executable (custom-git), or a context with no answerer (a test's git runner or modelled filesystem).
    private bool Answered(string owner, IReadOnlyCollection<string> fullPaths, IReadOnlyCollection<string> exactPaths, string? gitExecutable, out string? reason)
    {
        reason = null;
        if (!string.IsNullOrWhiteSpace(gitExecutable) || context.TrackedPaths is not { } answerer)
            return false;
        try
        {
            reason = answerer.Tracked(owner, fullPaths, exactPaths).Reason;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            reason = "tracked-index-refused: error " + ex.GetType().Name;
        }
        return true;
    }

    // The git tracked-path query. Deliberately stricter than plain git on Windows: git matches a pathspec
    // case-sensitively, but NTFS opens C:\repo\SRC\x.cs as the tracked src/x.cs, so a delete or overwrite of a
    // case variant would destroy a tracked file. --icase-pathspecs makes git call it tracked (a refusal).
    // Linux and macOS directories that fold case (casefold, APFS) are not detected: there git's exact match stands.
    internal string[] LsFiles(string at) => Io.Platform == CheckpointPlatform.Windows
        ? ["-C", at, "--icase-pathspecs", "ls-files", "-z", "--"]
        : ["-C", at, "ls-files", "-z", "--"];

    // CreateProcess rejects a command line at 32,767 characters, and cmd.exe at 8,191.
    // 8,000 leaves room for the runner's fixed Git hardening prefix and Windows quoting.
    internal const int DefaultCommandLineBudget = 8_000;

    internal static int ArgumentCharacters(IReadOnlyList<string> arguments)
    {
        long total = 0;
        foreach (var argument in arguments)
        {
            if (total != 0) total++;
            total += argument.Length;
            if (total >= int.MaxValue) return int.MaxValue;
        }

        return (int)total;
    }

    private static string FormatStartFailure(Win32Exception ex, IReadOnlyList<string> arguments) =>
        "git-start-failed: Win32Exception win32="
        + ex.NativeErrorCode.ToString(CultureInfo.InvariantCulture)
        + " " + ex.Message
        + " argumentCharacters="
        + ArgumentCharacters(arguments).ToString(CultureInfo.InvariantCulture);

    // One ls-files of every write root. A git failure refuses; a missing repository has nothing tracked.
    // Paths that fit the command-line budget stay one invocation, in the same order.
    // A longer list is split. Any batch failure fails the call. Emptiness is the union.
    // tracked false: the caller's operation already asked the tracked-path question for these roots (one lookup per
    // write or delete); the shape checks still run.
    public string? PreflightRoots(string repository, IReadOnlyCollection<string> roots, string? gitExecutable = null, int? timeoutMs = null, int? commandLineBudget = null)
        => PreflightRoots(repository, roots, gitExecutable, timeoutMs, commandLineBudget, tracked: true);

    // exact: paths tracked only when an index entry is equal to one (a write's missing ancestors), asked in the same
    // query as the roots.
    internal string? PreflightRoots(string repository, IReadOnlyCollection<string> roots, string? gitExecutable, int? timeoutMs, int? commandLineBudget, bool tracked,
        IReadOnlyCollection<string>? exact = null)
    {
        if (roots.Count == 0)
            return "git-failed";
        var budget = commandLineBudget ?? DefaultCommandLineBudget;
        if (budget < 1)
            return "git-start-failed: argumentCharacters=0 budget=" + budget.ToString(CultureInfo.InvariantCulture);
        var start = Canonical(repository);
        if (start is null)
            return "path-unsafe";
        var owner = FindOwner(Io.DirectoryExists(start) ? start : Path.GetDirectoryName(start) ?? start);
        if (owner is null)
            return string.IsNullOrWhiteSpace(gitExecutable) ? null : "git-failed";
        var timeout = timeoutMs ?? GitTimeoutMs;
        var git = string.IsNullOrWhiteSpace(gitExecutable) ? "git" : gitExecutable;
        var paths = new List<string>(roots.Count);
        foreach (var root in roots)
        {
            var full = Canonical(root);
            if (full is null)
                return "path-unsafe";
            paths.Add(full);
        }
        if (!tracked)
            return null;
        var exactPaths = new List<string>();
        foreach (var path in exact ?? [])
        {
            var full = Canonical(path);
            if (full is null)
                return "path-unsafe";
            exactPaths.Add(full);
        }
        if (Answered(owner, paths, exactPaths, gitExecutable, out var answer))
            return answer;

        var prefix = LsFiles(owner);
        var batch = new List<string>(prefix);
        var matched = false;
        // With exact paths an entry git lists counts only when it is equal to or under a root, or equal to an exact path.
        var classify = exactPaths.Count == 0 ? null : new ListedClassifier(owner, paths, exactPaths, Io.Platform == CheckpointPlatform.Windows);
        foreach (var path in paths.Concat(exactPaths))
        {
            if (batch.Count > prefix.Length)
            {
                var trial = (long)ArgumentCharacters(batch) + 1 + path.Length;
                if (trial > budget)
                {
                    var flushed = Consume(batch, ref matched);
                    if (flushed is not null)
                        return flushed;
                    batch = new List<string>(prefix);
                }
            }

            batch.Add(path);
            if (ArgumentCharacters(batch) > budget)
                return "git-start-failed: argumentCharacters="
                    + ArgumentCharacters(batch).ToString(CultureInfo.InvariantCulture)
                    + " budget=" + budget.ToString(CultureInfo.InvariantCulture)
                    + " one path exceeds the command-line budget";
        }

        var last = Consume(batch, ref matched);
        if (last is not null)
            return last;
        return matched ? "tracked" : FoldedMatch(git, owner, paths, timeout);

        string? Consume(List<string> arguments, ref bool any)
        {
            var listed = RunGit(git, owner, arguments, timeout);
            if (listed.Failure is not null)
                return listed.Failure;
            if (listed.ExitCode != 0)
                return "git-failed";
            if (listed.Stdout.Length != 0 && (classify is null || classify.AnyTracked(listed.Stdout)))
                any = true;
            return null;
        }
    }

    // Classifies git's ls-files -z listing (paths relative to the checkout) for a query that mixes roots (an entry equal
    // or under) with exact paths (an entry equal). ASCII case folded on Windows, as --icase-pathspecs matched.
    private sealed class ListedClassifier
    {
        private readonly List<string>? _roots;
        private readonly HashSet<string> _exact;
        private readonly StringComparison _comparison;
        private readonly bool _windows;

        public ListedClassifier(string owner, IReadOnlyCollection<string> roots, IReadOnlyCollection<string> exact, bool fold)
        {
            _comparison = fold ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            _windows = fold;
            var ownerSlash = Slashed(owner);
            _roots = [];
            foreach (var root in roots)
            {
                if (Relative(ownerSlash, root) is not { } relative) { _roots = null; break; }
                _roots.Add(relative);
            }
            _exact = new HashSet<string>(fold ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var path in exact)
                if (Relative(ownerSlash, path) is { Length: > 0 } relative) _exact.Add(relative);
        }

        public bool AnyTracked(string listing)
        {
            foreach (var entry in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                // A root outside the checkout as spelled cannot be placed: any listed entry is tracked, as before.
                if (_roots is null || _exact.Contains(entry)) return true;
                foreach (var root in _roots)
                    if (root.Length == 0 || string.Equals(entry, root, _comparison)
                        || entry.Length > root.Length && entry[root.Length] == '/' && entry.StartsWith(root, _comparison))
                        return true;
            }
            return false;
        }

        // Windows separators become '/'; elsewhere a backslash is part of a name.
        private string Slashed(string path) => (_windows ? path.Replace('\\', '/') : path).TrimEnd('/');

        private string? Relative(string ownerSlash, string full)
        {
            var spelled = Slashed(full);
            return string.Equals(spelled, ownerSlash, _comparison) ? ""
                : spelled.StartsWith(ownerSlash + "/", _comparison) ? spelled[(ownerSlash.Length + 1)..]
                : null;
        }
    }

    private string? FindOwner(string start)
    {
        var current = start;
        while (!string.IsNullOrEmpty(current))
        {
            var git = Path.Combine(current, ".git");
            if (Io.Exists(git))
                return current;
            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }

        return null;
    }

    private readonly record struct GitRun(int ExitCode, string Stdout, string Stderr, string? Failure);

    // The shared CheckpointProcessRunner owns one deadline for Git config inspection, process
    // exit and both output drains. Expiry kills the owned Linux process group (Windows job), so an
    // exited child's descendant cannot keep a pipe open, and Git runs with fsmonitor, hooks,
    // optional locks, global/system config and named filter/textconv drivers disabled.
    // A missing executable is git-unavailable. ETXTBSY, EAGAIN, and a settle race are retried
    // a few times inside that deadline when the executable is present, then still reported as
    // git-unavailable. Any other Win32 start failure names the native code, the OS message,
    // and argumentCharacters. A child that was created and then does not finish is git-timeout.
    // A live child that cannot be assigned to a job is git-custody, not a timeout. An
    // already-exited child keeps its result.
    private GitRun RunGit(string git, string workingDirectory, IReadOnlyList<string> args, int timeoutMs)
    {
        if (timeoutMs < 1)
            timeoutMs = GitTimeoutMs;
        var started = context.Time.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            var remaining = timeoutMs - (int)Math.Min(context.Time.GetElapsedTime(started).TotalMilliseconds, timeoutMs);
            if (remaining < 1)
                return new GitRun(-1, "", "", "git-unavailable");
            CheckpointGitResult result;
            try
            {
                result = context.Git.Run(new(git, workingDirectory, args, remaining));
            }
            catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or DirectoryNotFoundException)
            {
                if (ex is Win32Exception win && ExecutableExists(git) && !IsTransientSpawn(ex, git))
                    return new GitRun(-1, "", "", FormatStartFailure(win, args));
                if (attempt >= SpawnAttempts || !IsTransientSpawn(ex, git))
                    return new GitRun(-1, "", "", "git-unavailable");
                context.Delay(TimeSpan.FromMilliseconds(Math.Min(25 << (attempt - 1), Math.Max(0, timeoutMs - context.Time.GetElapsedTime(started).TotalMilliseconds))));
                continue;
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("process custody", StringComparison.Ordinal))
            {
                return new GitRun(-1, "", "", "git-custody: " + ex.Message);
            }
            catch (InvalidOperationException)
            {
                return new GitRun(-1, "", "", "git-timeout");
            }

            if (result.TimedOut)
                return new GitRun(-1, "", "", "git-timeout");
            // Linux starts Git through setsid; its exec failure is a start failure, not a Git answer.
            if (StartFailed(result))
            {
                if (attempt >= SpawnAttempts || !ExecutableExists(git))
                    return new GitRun(-1, "", "", "git-unavailable");
                context.Delay(TimeSpan.FromMilliseconds(Math.Min(25 << (attempt - 1), Math.Max(0, timeoutMs - context.Time.GetElapsedTime(started).TotalMilliseconds))));
                continue;
            }

            return new GitRun(result.Exit, result.Stdout, result.Stderr, null);
        }
    }

    private const int SpawnAttempts = 6;

    private bool StartFailed(CheckpointGitResult result) =>
        Io.Platform == CheckpointPlatform.Linux && result.Exit is (126 or 127)
        && result.Stderr.StartsWith("setsid: failed to execute ", StringComparison.Ordinal);

    private bool IsTransientSpawn(Exception ex, string git)
    {
        if (ex is not Win32Exception win || !ExecutableExists(git))
            return false;
        var code = win.NativeErrorCode;
        if (Io.Platform == CheckpointPlatform.Windows)
            return code is 8 or 1450;
        return code is 4 or 11 or 12 or 26 or 2 or 13;
    }

    private bool ExecutableExists(string git)
    {
        if (Io.FileExists(git))
            return true;
        if (git.Contains('/') || git.Contains('\\'))
            return false;
        var path = Io.EnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
            return false;
        foreach (var dir in path.Split(Io.Platform == CheckpointPlatform.Windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Io.FileExists(Path.Combine(dir, git)))
                return true;
            if (Io.Platform == CheckpointPlatform.Windows && Io.FileExists(Path.Combine(dir, git + ".exe")))
                return true;
        }

        return false;
    }

    private bool Listed(IReadOnlyCollection<string> created, string full)
    {
        var comparison = Io.Platform == CheckpointPlatform.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var candidate in created)
        {
            var other = Canonical(candidate);
            if (other is not null && string.Equals(other, full, comparison))
                return true;
        }

        return false;
    }

    private string? Canonical(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private bool Exists(string full) => Io.FileExists(full) || Io.DirectoryExists(full);

    // One attribute read answers an ordinary entry, a missing name and the drive root; LinkTarget then Attributes
    // would make the same read again (both fail for a missing name, which is "not a reparse point" below).
    private bool IsReparse(string path) =>
        !Io.PlainlyNotLinkOrAbsent(path) && (LinkTargetOf(path) is not null || HasReparseAttribute(path));

    private string? LinkTargetOf(string path)
    {
        try
        {
            return Io.LinkTarget(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private bool HasReparseAttribute(string path)
    {
        try
        {
            return (Io.Attributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private string? ResolveTarget(string link, string target)
    {
        try
        {
            var combined = Path.IsPathRooted(target)
                ? target
                : Path.Combine(Path.GetDirectoryName(link) ?? link, target);
            return Path.GetFullPath(combined);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
