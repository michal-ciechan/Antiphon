using System.ComponentModel;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// CARD-2505 nested repository custody for the Linux slot clean and scheduled disposal. Build and package output
/// may use Git-looking names (refs, objects, packed-refs, *.Git); only a positive signature is a repository:
/// a <c>.git</c> directory holding <c>HEAD</c>, a non-directory <c>.git</c> (gitdir: file or link), or a
/// non-directory <c>HEAD</c> beside an <c>objects</c> directory (bare). A signature is deleted only when every
/// ref is reachable from its own remote-tracking refs and a work tree's status and index prove it clean. Anything else,
/// including a repository Git cannot read, quarantines as class <c>custody</c>. No fetch and no ref delete:
/// the clean never touches a remote.
/// </summary>
internal static class WorkspaceSlotNestedRepositories
{
    /// <summary>D-8: distinct nested repositories one clean or disposal may check before it quarantines.</summary>
    internal const int Limit = 128;

    internal const string Unpushed = "nested_unpushed";
    internal const string Dirty = "nested_dirty";
    internal const string Unknown = "nested_unknown";
    internal const string OverLimit = "nested_limit";

    internal enum Kind { WorkTree, Bare }

    /// <summary>A repository signature; <see cref="Directory"/> is relative to the inventory root or absolute.</summary>
    internal sealed record Signature(string Directory, Kind Kind);

    internal delegate Task<(int ExitCode, string Stdout, string Stderr)> GitRunner(
        string workingDirectory, CancellationToken ct, params string[] args);

    /// <summary>
    /// The repository signatures in a no-follow inventory, as directories relative to its root.
    /// <paramref name="skipRoot"/> excludes the root itself (the slot's own repository, whose custody already ran).
    /// </summary>
    internal static IReadOnlyList<Signature> Signatures(IReadOnlyList<RunnerWorkspaceNoFollowDelete.Entry> entries,
        bool skipRoot)
    {
        var byPath = new Dictionary<string, RunnerWorkspaceNoFollowDelete.Entry>(StringComparer.Ordinal);
        foreach (var entry in entries)
            byPath[entry.Path] = entry;
        var found = new List<Signature>();
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry.Path);
            var directory = Path.GetDirectoryName(entry.Path) ?? "";
            if (skipRoot && directory.Length == 0)
                continue;
            if (name == ".git" && (!entry.Directory || byPath.ContainsKey(Path.Combine(entry.Path, "HEAD"))))
                found.Add(new(directory, Kind.WorkTree));
            else if (name == "HEAD" && !entry.Directory && Path.GetFileName(directory) != ".git"
                     && byPath.TryGetValue(Path.Combine(directory, "objects"), out var objects) && objects.Directory)
                found.Add(new(directory, Kind.Bare));
        }
        return found;
    }

    /// <summary>
    /// Signatures on the directories strictly between <paramref name="slotRoot"/> and <paramref name="candidate"/>,
    /// as absolute directories, read with no-follow leaf probes. The slot root itself is the slot's own repository.
    /// </summary>
    internal static IReadOnlyList<Signature> AncestorSignatures(string candidate, string slotRoot)
    {
        var found = new List<Signature>();
        for (var parent = Path.GetDirectoryName(candidate);
             parent is not null && parent.Length > slotRoot.Length && parent != slotRoot;
             parent = Path.GetDirectoryName(parent))
        {
            var git = Path.Combine(parent, ".git");
            if (LeafKind(git) is { } gitKind && (gitKind != DirectoryKind || LeafKind(Path.Combine(git, "HEAD")) is not null))
                found.Add(new(parent, Kind.WorkTree));
            else if (Path.GetFileName(parent) != ".git"
                     && LeafKind(Path.Combine(parent, "HEAD")) is { } head && head != DirectoryKind
                     && LeafKind(Path.Combine(parent, "objects")) == DirectoryKind)
                found.Add(new(parent, Kind.Bare));
        }
        return found;

        static int? LeafKind(string path) =>
            RunnerWorkspaceNoFollowDelete.IsLinuxEntryAbsent(path) ? null : RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(path).Kind;
    }

    /// <summary>
    /// CARD-2943. Until the checked clean of Linux runs here too, a slot off Linux is reset only when a walk of every entry
    /// finds neither a repository nor anything it cannot judge: a link or an unreadable directory refuses like a
    /// repository does, also in bin/ or obj/, which a warm reset would leave alone. It runs before the checkout that may
    /// replace files and again before the clean. Even a repository that is pushed and clean refuses, because nobody
    /// would repeat the proof right before its deletion.
    /// </summary>
    internal static async Task<string?> RefuseOffLinuxAsync(GitRunner git, string slotRoot, CancellationToken ct)
    {
        var repositories = new List<Signature>();
        if (Search(slotRoot, repositories, TimeSpan.MaxValue, ct) is { } refusal) return refusal;
        if (repositories.Count == 0) return null;
        return await CustodyAsync(git, slotRoot, repositories, ct)
            ?? Unknown + ": " + Relative(slotRoot, repositories[0].Directory) + " is a repository; off Linux none is deleted yet";
    }

    /// <summary>
    /// What an operator's release of a folder set aside would delete along with it. Such a folder is full of output, so
    /// this only searches for signs of a repository: no limit in entries or bytes, as the inventory of a disposal has.
    /// </summary>
    internal static async Task<string?> RefuseReleaseAsync(GitRunner git, string slotRoot, TimeSpan limit, CancellationToken ct)
    {
        var repositories = new List<Signature>();
        if (Search(slotRoot, repositories, limit, ct) is { } refusal) return refusal;
        if (repositories.Count == 0) return null;
        return await CustodyAsync(git, slotRoot, repositories, ct)
            ?? (OperatingSystem.IsLinux() ? null
                : Unknown + ": " + Relative(slotRoot, repositories[0].Directory) + " is a repository; off Linux none is deleted yet");
    }

    /// <summary>
    /// Walks every directory without following a link and collects the repositories below the root. Returns why it could not
    /// judge. On Linux the signs are those of <see cref="Signatures"/> and a link is passed over, since a deletion takes the
    /// link and not its target. Off Linux any <c>.git</c> counts, names differ in no case, and a link refuses.
    /// </summary>
    private static string? Search(string slotRoot, List<Signature> repositories, TimeSpan limit, CancellationToken ct)
    {
        var linux = OperatingSystem.IsLinux();
        var every = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false };
        var pending = new Stack<string>([slotRoot]);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            if (watch.Elapsed >= limit)
                return Unknown + $": the search for repositories stopped after {limit.TotalSeconds:0} s at {Relative(slotRoot, directory)}; the release may be repeated";
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(directory).GetFileSystemInfos("*", every);
                foreach (var entry in entries)
                    if (UnjudgedEntry(entry.Name, entry.Attributes, linux) is { } why)
                        return Unknown + ": " + Relative(slotRoot, directory) + " " + why;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Unknown + ": " + Relative(slotRoot, directory) + " cannot be read";
            }
            var root = directory == slotRoot;
            if (!root && entries.FirstOrDefault(entry => Is(entry, ".git")) is { } git
                && (!linux || !IsDirectory(git) || File.Exists(Path.Combine(git.FullName, "HEAD")) || new FileInfo(Path.Combine(git.FullName, "HEAD")).LinkTarget is not null))
                repositories.Add(new(directory, Kind.WorkTree));
            else if (!Path.GetFileName(directory).Equals(".git", StringComparison.Ordinal)
                     && entries.Any(entry => Is(entry, "HEAD") && !IsDirectory(entry))
                     && entries.Any(entry => Is(entry, "objects") && IsDirectory(entry)))
                repositories.Add(new(directory, Kind.Bare));
            foreach (var entry in entries)
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    if (linux) continue;
                    return Unknown + ": " + Relative(slotRoot, entry.FullName) + " is a link";
                }
                // The slot's own .git is the pointer ProveOwnership has just read.
                if (entry is DirectoryInfo && !(root && Is(entry, ".git"))) pending.Push(entry.FullName);
            }
        }
        return null;

        bool Is(FileSystemInfo entry, string name) => entry.Name.Equals(name, linux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        static bool IsDirectory(FileSystemInfo entry) => entry is DirectoryInfo && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>
    /// Why an entry cannot be told apart, before anything asks for its path or kind. On Linux .NET shows a byte of a name
    /// that is not UTF-8 as U+FFFD, and the path with it names nothing, or another entry. The attributes of a path that
    /// names nothing are -1, which has every flag set, the one of a link included.
    /// </summary>
    internal static string? UnjudgedEntry(string name, FileAttributes attributes, bool linux) =>
        linux && name.Contains('\uFFFD') ? "holds a name that is not valid UTF-8"
        : (int)attributes == -1 ? "holds " + name + ", whose kind is unknown" : null;

    private const int DirectoryKind = 0x4000;

    /// <summary>
    /// Custody of each distinct repository (absolute directories). Returns the first refusal as
    /// <c>&lt;reason&gt;: &lt;slot-relative dir&gt;[ commit &lt;sha&gt;|&lt;stderr&gt;]</c>, or null when every
    /// repository is pushed and clean. More than <see cref="Limit"/> repositories refuse before any Git runs.
    /// </summary>
    internal static async Task<string?> CustodyAsync(GitRunner git, string slotRoot, IEnumerable<Signature> repositories,
        CancellationToken ct)
    {
        var distinct = repositories.GroupBy(repository => repository.Directory, StringComparer.Ordinal)
            .Select(group => group.OrderBy(repository => repository.Kind).First()).ToList();
        if (distinct.Count > Limit)
            return OverLimit + ": " + distinct.Count + " repositories (limit " + Limit + ")";
        // D-1 (Review c19d28dd): status runs the clean/smudge/process filter drivers a repository configures for
        // itself, and recurses into submodules, which run theirs. A config read runs nothing and follows includes,
        // so every signature (submodule work trees and gitdirs included) is read before any status runs, and a
        // repository that defines any filter driver quarantines without a status.
        foreach (var repository in distinct)
        {
            if (await FilterDriversAsync(git, slotRoot, repository, ct) is { } refusal)
                return refusal;
        }
        foreach (var repository in distinct)
        {
            if (await CustodyAsync(git, slotRoot, repository, ct) is { } refusal)
                return refusal;
        }
        return null;
    }

    /// <summary>Config keys whose value is a command Git runs for a path: filter clean, smudge and process.</summary>
    internal const string FilterDriverPattern = @"^filter\..*\.(clean|smudge|process)$";

    private static async Task<string?> FilterDriversAsync(GitRunner git, string slotRoot, Signature repository,
        CancellationToken ct)
    {
        var relative = Relative(slotRoot, repository.Directory);
        try
        {
            var drivers = await git(slotRoot, ct, [.. Location(repository), "config", "--get-regexp", FilterDriverPattern]);
            // config --get-regexp exits 0 when a key matches and 1 when none does; anything else is unreadable.
            if (drivers.ExitCode == 1 && drivers.Stdout.Trim().Length == 0)
                return null;
            if (drivers.ExitCode == 0)
                return Unknown + ": " + relative + " filter driver " + Bound(drivers.Stdout.Trim().Split('\n')[0].Split(' ')[0]);
            return Unknown + ": " + relative + " " + Bound(drivers.Stderr);
        }
        catch (Exception ex) when (ex is PhoneHomeAdmissionException or IOException or Win32Exception
                                       or InvalidOperationException)
        {
            return Unknown + ": " + relative + " " + Bound(ex.Message);
        }
    }

    // Explicit --git-dir: discovery (-C) would walk up to the slot repository when a bare signature lacks refs.
    // The leading -c pair keeps the read in a git child, never an in-process answer about the working directory.
    private static string[] Location(Signature repository) => repository.Kind == Kind.WorkTree
        ? ["-c", "core.fsmonitor=false", "--git-dir", Path.Combine(repository.Directory, ".git"),
            "--work-tree", repository.Directory]
        : ["-c", "core.fsmonitor=false", "--git-dir", repository.Directory];

    private static async Task<string?> CustodyAsync(GitRunner git, string slotRoot, Signature repository,
        CancellationToken ct)
    {
        var relative = Relative(slotRoot, repository.Directory);
        var location = Location(repository);
        try
        {
            var history = await git(slotRoot, ct, [.. location, "rev-list", "--max-count=1", "--all", "--not", "--remotes"]);
            if (history.ExitCode != 0)
                return Unknown + ": " + relative + " " + Bound(history.Stderr);
            if (history.Stdout.Trim() is { Length: > 0 } commit)
                return Unpushed + ": " + relative + " commit " + Bound(commit);
            if (repository.Kind == Kind.Bare)
                return null;
            var status = await git(slotRoot, ct, [.. location, "status", "--porcelain=v1", "-z", "--untracked-files=all",
                "--ignore-submodules=none"]);
            if (status.ExitCode != 0)
                return Unknown + ": " + relative + " " + Bound(status.Stderr);
            if (status.Stdout.Length > 0)
                return Dirty + ": " + relative;
            if (await TrackedIndexFailureAsync(git, slotRoot, location, ct) is { } failure)
                return Unknown + ": " + relative + " " + failure;
            return null;
        }
        catch (Exception ex) when (ex is PhoneHomeAdmissionException or IOException or Win32Exception
                                       or InvalidOperationException)
        {
            return Unknown + ": " + relative + " " + Bound(ex.Message);
        }
    }

    // A clean status can hide tracked edits in the slot itself or in any nested worktree.
    internal static async Task<string?> TrackedIndexFailureAsync(GitRunner git, string workingDirectory,
        string[] location, CancellationToken ct)
    {
        var tracked = await git(workingDirectory, ct, [.. location, "ls-files", "-v", "-z"]);
        if (tracked.ExitCode != 0 || RunnerCompletedCardWorkspaceRemoval.FlaggedTrackedPaths(tracked.Stdout) is not { Count: 0 })
            return "tracked index flags are present or unreadable";

        // Git status still trusts each submodule's own index, including flags that hide edits.
        var staged = await git(workingDirectory, ct, [.. location, "ls-files", "--stage", "-z"]);
        if (staged.ExitCode != 0 || (staged.Stdout.Length > 0 && staged.Stdout[^1] != '\0'))
            return "tracked index modes are unreadable";
        if (staged.Stdout.Split('\0').Any(entry => entry.StartsWith("160000 ", StringComparison.Ordinal)))
            return "submodule content requires an operator disposition";
        return null;
    }

    // Slot paths are written with / on every host, as in the ledger and in Git.
    private static string Relative(string slotRoot, string path)
    {
        var relative = Path.GetRelativePath(slotRoot, path);
        return Path.DirectorySeparatorChar == '/' ? relative : relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>The quarantine reason of a custody refusal, or null for any other clean refusal.</summary>
    internal static string? Reason(string refusal)
    {
        var colon = refusal.IndexOf(':');
        var reason = colon < 0 ? refusal : refusal[..colon];
        return reason is Unpushed or Dirty or Unknown or OverLimit ? reason : null;
    }

    private static string Bound(string text)
    {
        var trimmed = text.Replace("\r", "").Replace('\n', ' ').Trim();
        return trimmed.Length > 300 ? trimmed[..300] : trimmed;
    }
}
