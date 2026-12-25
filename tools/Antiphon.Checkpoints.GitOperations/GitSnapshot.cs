using System.Diagnostics;
using System.Text;
using LibGit2Sharp;

namespace Antiphon.Checkpoints;

/// <summary>
/// The human-readable git.txt a run keeps beside its evidence (HEAD, branch, status, recent log, and the diff stat
/// against origin/master), and the branch a run registers under. HEAD and branch are read in process with libgit2 for
/// a checkout libgit2 opens at its root, exactly as git prints them, and so is the merge base (libgit2's choice
/// where criss-cross history has several best bases, which may differ from git's); status, log and diff stat stay
/// git children, so their text is git's own (they follow the user's and system config, which libgit2 here does not
/// read). git answers everything for anything else: a subdirectory, an unusual layout, an unborn or broken HEAD, a
/// branch name git would print another way, libgit2 not loadable, any error.
/// </summary>
public static class GitSnapshot
{
    public static string Capture(string worktree, bool trackedOnly = false)
    {
        if (CaptureInProcess(worktree, trackedOnly) is { } captured)
            return captured;
        return CaptureWithGit(worktree, trackedOnly, NoRepository(worktree) ? NotARepository : args => Run(worktree, args));
    }

    /// <summary>The snapshot as git children write it, each git call answered by <paramref name="run"/>.</summary>
    internal static string CaptureWithGit(string worktree, bool trackedOnly, Func<string[], string> run)
    {
        var text = new StringBuilder();
        text.AppendLine("HEAD=" + run(["rev-parse", "HEAD"]));
        text.AppendLine("branch=" + run(["rev-parse", "--abbrev-ref", "HEAD"]));
        text.AppendLine("status:");
        text.AppendLine(run(StatusArguments(trackedOnly)));
        text.AppendLine("log:");
        text.AppendLine(run(["log", "-5", "--oneline"]));
        var mergeBase = run(["merge-base", "origin/master", "HEAD"]);
        if (!mergeBase.StartsWith("git-failed", StringComparison.Ordinal) && mergeBase.Length > 0)
        {
            text.AppendLine("diffstat:");
            text.AppendLine(run(["diff", "--stat", mergeBase.Trim() + "..HEAD"]));
        }

        return text.ToString();
    }

    /// <summary>`git rev-parse --abbrev-ref HEAD`: the branch name, or HEAD when detached.</summary>
    public static string Branch(string worktree) =>
        InProcess(worktree, BranchOf) ?? RunUnlessNoRepository(worktree, "rev-parse", "--abbrev-ref", "HEAD");

    /// <summary>`git rev-parse HEAD`.</summary>
    public static string Head(string worktree) =>
        InProcess(worktree, repo => repo.Head.Tip?.Sha) ?? RunUnlessNoRepository(worktree, "rev-parse", "HEAD");

    // What Run returns for every snapshot command where git finds no repository: git exits 128 ("fatal: not a git
    // repository"), and Run keeps only the exit code.
    internal const string NotARepositoryResult = "git-failed 128";

    private static string NotARepository(string[] args) => NotARepositoryResult;

    private static string RunUnlessNoRepository(string worktree, params string[] args) =>
        NoRepository(worktree) ? NotARepositoryResult : Run(worktree, args);

    // Variables that point git at a repository or change how far it searches for one. With any of them set, git's
    // discovery is git's to do.
    internal static readonly string[] RepositoryRedirectVariables =
    [
        "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_CEILING_DIRECTORIES", "GIT_DISCOVERY_ACROSS_FILESYSTEM",
        "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_INDEX_FILE", "GIT_IMPLICIT_WORK_TREE",
        "GIT_NAMESPACE", "GIT_CONFIG", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT",
    ];

    /// <summary>
    /// True only when git run in <paramref name="worktree"/> certainly finds no repository, so every snapshot command
    /// would exit 128 and the git children can be skipped: an existing directory, no repository-redirect variable
    /// set, git on PATH, and neither the directory nor any parent holds a .git entry or a HEAD file (a bare repository
    /// or a git dir) or is a link (git resolves links in its working directory). Anything uncertain is false, and git
    /// runs as before.
    /// </summary>
    internal static bool NoRepository(string worktree, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        if (string.IsNullOrWhiteSpace(worktree)) return false;
        try
        {
            foreach (var name in RepositoryRedirectVariables)
                if (!string.IsNullOrEmpty(environment(name))) return false;
            if (!GitOnPath(environment("PATH"))) return false;
            var directory = new DirectoryInfo(Path.GetFullPath(worktree));
            if (!directory.Exists) return false;
            for (var current = directory; current is not null; current = current.Parent)
            {
                // The root of a drive carries System/Hidden attributes but is never a link.
                if (current.Parent is not null && current.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (Present(Path.Combine(current.FullName, ".git")) || Present(Path.Combine(current.FullName, "HEAD")))
                    return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            return false;
        }
    }

    private static bool Present(string path) =>
        File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private static bool GitOnPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var names = OperatingSystem.IsWindows() ? new[] { "git.exe" } : new[] { "git" };
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var folder = entry.Trim('"');
            if (folder.Length == 0 || !Path.IsPathFullyQualified(folder)) continue;
            foreach (var name in names)
                if (File.Exists(Path.Combine(folder, name))) return true;
        }

        return false;
    }

    /// <summary>The snapshot read in process, or null when git must answer (see the class summary).</summary>
    internal static string? CaptureInProcess(string worktree, bool trackedOnly = false) =>
        InProcess(worktree, repo => CaptureWith(repo, worktree, trackedOnly));

    private static string? InProcess(string worktree, Func<Repository, string?> read)
    {
        if (string.IsNullOrWhiteSpace(worktree) || !ToolLibGit2.Available) return null;
        try
        {
            using var repo = new Repository(worktree);
            // Only a checkout opened at its own root, as git run there would see it.
            if (repo.Info.IsBare || repo.Info.WorkingDirectory is null
                || !string.Equals(Path.GetFullPath(repo.Info.WorkingDirectory).TrimEnd('\\', '/'),
                    Path.GetFullPath(worktree).TrimEnd('\\', '/'),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || Antiphon.GitInProcess.InProcessGitReads.Unusual(repo)
                || repo.Info.IsHeadUnborn || repo.Head.Tip is null)
                return null;
            return read(repo);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or OperationCanceledException))
        {
            // Any failure (a missing object, an odd path, libgit2 not loadable): git answers, as before.
            return null;
        }
    }

    // git prints refs/heads/<name> shortened as far as it stays unambiguous (shorten_unambiguous_ref): "heads/<name>"
    // when the bare name ($GIT_DIR/<name>, such as a branch called ORIG_HEAD) or a ref of that short name elsewhere
    // also resolves. Such a name is git's to print.
    private static string? BranchOf(Repository repo)
    {
        if (repo.Info.IsHeadDetached) return "HEAD";
        var name = repo.Head.FriendlyName;
        foreach (var other in new[] { "refs/" + name, "refs/tags/" + name, "refs/remotes/" + name, "refs/remotes/" + name + "/HEAD" })
            if (repo.Refs[other] is not null) return null;
        // The bare name can only be a file in the git dir (packed-refs holds refs/ names alone); LibGit2Sharp refuses
        // to look a bare lower-case name up at all.
        var common = Antiphon.GitInProcess.InProcessGitReads.CommonDirectory(repo.Info.Path);
        if (File.Exists(Path.Combine(repo.Info.Path, name)) || common is null || File.Exists(Path.Combine(common, name)))
            return null;
        return name;
    }

    private static string? CaptureWith(Repository repo, string worktree, bool trackedOnly)
    {
        var head = repo.Head.Tip;
        if (BranchOf(repo) is not { } branch) return null;
        var upstream = repo.Branches["origin/master"]?.Tip;
        var mergeBase = upstream is null ? null : repo.ObjectDatabase.FindMergeBase(upstream, head);
        var text = new StringBuilder();
        text.AppendLine("HEAD=" + head.Sha);
        text.AppendLine("branch=" + branch);
        text.AppendLine("status:");
        // --no-optional-locks: a diagnostic read never takes index.lock from a worktree an agent may be committing in.
        text.AppendLine(Status(worktree, trackedOnly));
        text.AppendLine("log:");
        // The commit read above, not the symbolic HEAD: a commit landing meanwhile cannot split the snapshot.
        text.AppendLine(Run(worktree, "log", "-5", "--oneline", head.Sha));
        if (mergeBase is not null)
        {
            text.AppendLine("diffstat:");
            text.AppendLine(Run(worktree, "diff", "--stat", mergeBase.Sha + ".." + head.Sha));
        }

        return text.ToString();
    }

    private static string Status(string worktree, bool trackedOnly) => Run(worktree, StatusArguments(trackedOnly));

    private static string[] StatusArguments(bool trackedOnly) => trackedOnly
        ? ["--no-optional-locks", "status", "--porcelain", "--untracked-files=no", "--ignore-submodules=untracked"]
        : ["--no-optional-locks", "status", "--porcelain"];

    public static string Run(string worktree, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = worktree,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                // A console of its own (and its conhost.exe) only when this process has none to share. Standard input
                // is a pipe closed at once and git prompts for nothing, so a child sharing the console never reads it.
                CreateNoWindow = CheckpointProcessRunner.ChildNeedsOwnConsole(),
                RedirectStandardInput = true,
            };
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            psi.Environment["GCM_INTERACTIVE"] = "never";
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process is null)
                return "git-failed";
            try { process.StandardInput.Close(); } catch (IOException) { }
            var stdout = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(30_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return "git-failed timeout";
            }

            // A console Ctrl+C that reached the shared-console child first is the caller's cancellation, not git's answer.
            if (CheckpointProcessRunner.EndedByConsoleInterrupt(OperatingSystem.IsWindows() && !psi.CreateNoWindow, process.ExitCode))
                throw new CheckpointProcessRunner.ConsoleInterruptedException();
            // Only the end: porcelain status opens with a space column (" M path") that a full trim would cut.
            return process.ExitCode == 0 ? stdout.TrimEnd() : "git-failed " + process.ExitCode;
        }
        catch (Exception ex) when (ex is not CheckpointProcessRunner.ConsoleInterruptedException)
        {
            return "git-failed " + ex.Message;
        }
    }
}
