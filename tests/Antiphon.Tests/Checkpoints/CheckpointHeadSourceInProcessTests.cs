using System.Diagnostics;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// The head source mode's in-process reading (Antiphon.GitInProcess.WorkTreeHeadState) against its git
/// reading, on real repositories: the same observation (status, refusal code, HEAD, dirty count, fingerprint and
/// worktree root) in every state, read in process where the shape allows it and through git where it declines. Each
/// scenario names which: <c>InProcess</c> (no git read ran), or the git reads it falls back to.
/// </summary>
[Category("Integration")]
[Category("C835")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointHeadSourceInProcessTests
{
    private const string Status = "status --porcelain=v1 -z --untracked-files=no --ignore-submodules=untracked --no-renames";

    private sealed record Scenario(string Name, Action<Repo> Arrange, bool InProcess = true, string? Code = null,
        int? Dirty = null, bool UnixOnly = false, Func<Repo, string>? From = null);

    private static readonly Scenario[] Scenarios =
    [
        // Right after the fixture commit every entry is racy (same second as the index): checked by content.
        new("clean", _ => { }, Dirty: 0),
        new("clean-settled", r => r.Settle(), Dirty: 0),
        new("modified", r => r.Write("seed.txt", "edited\n"), Dirty: 1),
        new("modified-same-size-settled", r => { r.Settle(); r.Write("seed.txt", "SEED\n"); }, Dirty: 1),
        new("staged", r => { r.Write("seed.txt", "staged\n"); r.Git("add", "seed.txt"); }, Dirty: 1),
        new("staged-and-modified", r => { r.Write("seed.txt", "staged\n"); r.Git("add", "seed.txt"); r.Write("seed.txt", "again\n"); }, Dirty: 1),
        new("staged-then-reverted", r => { r.Write("seed.txt", "staged\n"); r.Git("add", "seed.txt"); r.Write("seed.txt", "seed\n"); }, Dirty: 1),
        new("deleted", r => File.Delete(r.Full("seed.txt")), Dirty: 1),
        new("removed-from-index", r => r.Git("rm", "-q", "--cached", "seed.txt"), Dirty: 1),
        new("staged-new", r => { r.Write("new.txt", "new\n"); r.Git("add", "new.txt"); }, Dirty: 1),
        new("untracked-only", r => r.Write("loose.txt", "loose\n"), Dirty: 0),
        new("ignored-output", r => r.Write("bin-x/out.txt", "out\n"), Dirty: 0),
        new("tracked-output-edit", r => r.Write("bin-x/tracked.txt", "changed\n"), Dirty: 1),
        new("detached-head", r => r.Git("checkout", "-q", "--detach"), Dirty: 0),
        new("nested-repository", r =>
        {
            Directory.CreateDirectory(r.Full("inner"));
            Run(r.Full("inner"), "init", "-q");
            File.WriteAllText(r.Full("inner/x.txt"), "x\n");
            Run(r.Full("inner"), "add", "x.txt");
            Run(r.Full("inner"), "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "inner");
        }, Dirty: 0),
        new("autocrlf-settled-clean", r => r.AutoCrlf(edit: false), Dirty: 0),
        new("autocrlf-settled-edit", r => r.AutoCrlf(edit: true), Dirty: 1),
        // A racy entry holding CR: git's clean conversion may change its bytes, so the content check declines.
        new("autocrlf-racy", r =>
        {
            r.Git("config", "core.autocrlf", "true");
            r.Write("crlf.txt", "one\r\ntwo\r\n");
            r.Git("add", "crlf.txt");
            r.Git("commit", "-qm", "crlf");
        }, InProcess: false, Dirty: 0),
        // git's accepted racy divergence (LibGit2VsGitWorkingTreeVerdictTests): a same-size edit whose mtime is put
        // back inside the index's own second, earlier by nanoseconds. libgit2 trusts the stat; git re-reads it.
        new("racy-same-second-edit", r =>
        {
            var second = DateTime.UtcNow.AddMinutes(-10);
            second = second.AddTicks(-(second.Ticks % TimeSpan.TicksPerSecond));
            r.Write("s.txt", "alpha\n");
            File.SetLastWriteTimeUtc(r.Full("s.txt"), second.AddMilliseconds(100));
            r.Git("add", "s.txt");
            r.Git("commit", "-qm", "s");
            File.SetLastWriteTimeUtc(Path.Combine(r.Root, ".git", "index"), second.AddMilliseconds(500));
            r.Write("s.txt", "AAAAA\n");
            File.SetLastWriteTimeUtc(r.Full("s.txt"), second.AddMilliseconds(100));
            // Git for Windows compares at second precision: dirty to git (libgit2 alone would call it clean).
        }, InProcess: false, Dirty: OperatingSystem.IsWindows() ? 1 : null),
        new("assume-unchanged-edit", r =>
        {
            r.Git("update-index", "--assume-unchanged", "seed.txt");
            r.Write("seed.txt", "hidden\n");
        }, Code: "indexed_path_hidden"),
        new("assume-unchanged-clean", r => r.Git("update-index", "--assume-unchanged", "seed.txt"), Code: "indexed_path_hidden"),
        // A version 3 index: ls-files -v and the status are git's.
        new("skip-worktree", r => r.Git("update-index", "--skip-worktree", "seed.txt"), InProcess: false, Code: "indexed_path_hidden"),
        new("intent-to-add", r => { r.Write("planned.txt", "p\n"); r.Git("add", "-N", "planned.txt"); }, InProcess: false, Dirty: 1),
        new("index-version-4", r => { r.Write("seed.txt", "edited\n"); r.Git("update-index", "--index-version", "4"); }, InProcess: false, Dirty: 1),
        // git pairs an added and a deleted path as a rename unless --no-renames; the in-process listing declines.
        new("staged-rename", r => r.Git("mv", "seed.txt", "renamed.txt"), InProcess: false, Dirty: 2),
        new("submodule-gitlink", r => r.Git("update-index", "--add", "--cacheinfo", "160000," + r.Head + ",sub"), InProcess: false),
        new("unmerged", r => r.Conflict(), InProcess: false),
        new("executable-bit", r =>
        {
            r.Git("config", "core.filemode", "true");
            File.SetUnixFileMode(r.Full("seed.txt"), File.GetUnixFileMode(r.Full("seed.txt")) | UnixFileMode.UserExecute);
        }, Dirty: 1, UnixOnly: true),
        new("symlink-retargeted", r =>
        {
            File.CreateSymbolicLink(r.Full("link"), "seed.txt");
            r.Git("add", "link");
            r.Git("commit", "-qm", "link");
            r.Settle();
            File.Delete(r.Full("link"));
            File.CreateSymbolicLink(r.Full("link"), ".gitignore");
        }, Dirty: 1, UnixOnly: true),
        new("file-to-symlink", r =>
        {
            r.Settle();
            File.Delete(r.Full("seed.txt"));
            File.CreateSymbolicLink(r.Full("seed.txt"), ".gitignore");
        }, Dirty: 1, UnixOnly: true),
        // A subdirectory is git's to discover: the whole reading declines to git.
        new("from-subdirectory", r => r.Write("nested/x.txt", "x\n"), InProcess: false, Dirty: 0, From: r => r.Full("nested")),
    ];

    public static IEnumerable<string> ScenarioNames() => Scenarios.Select(s => s.Name);

    [Test]
    [MethodDataSource(nameof(ScenarioNames))]
    public void in_process_head_reading_is_the_git_reading(string name)
    {
        var scenario = Scenarios.Single(s => s.Name == name);
        // Executable bits and symlinks: the same early return as LibGit2VsGitWorkingTreeVerdictTests' platform cases
        // (no platform skip to roster; these arguments still run off Windows).
        if (scenario.UnixOnly && OperatingSystem.IsWindows()) return;
        using var repo = new Repo();
        scenario.Arrange(repo);
        var from = scenario.From?.Invoke(repo) ?? repo.Root;

        // In process first: git's own reads here never write the index (GIT_OPTIONAL_LOCKS=0), but keep the order.
        var gitReads = new List<string>();
        var mine = Read(from, inProcess: true, gitReads);
        var git = Read(from, inProcess: false, null);

        Facts(mine).ShouldBe(Facts(git), name);
        if (scenario.InProcess) gitReads.ShouldBeEmpty(name + ": every read in process");
        else gitReads.ShouldNotBeEmpty(name + ": declined to git");
        if (scenario.From is not null) gitReads.ShouldContain("rev-parse --show-toplevel", name);
        if (scenario.Code is { } code)
        {
            mine.CaptureStatus.ShouldBe("unknown", name);
            mine.ErrorCode.ShouldBe(code, name);
        }
        if (scenario.Dirty is { } dirty)
        {
            mine.CaptureStatus.ShouldBe("known", name);
            mine.DirtyFiles.ShouldBe(dirty, name);
        }
        // The whole capture (two passes) agrees with one reading.
        var captured = SourceSnapshot.CaptureHead(from);
        Facts(captured).ShouldBe(Facts(git), name + ": capture");
    }

    [Test]
    public void unborn_head_is_git_exit_both_ways()
    {
        var root = Path.Combine(Path.GetTempPath(), "c835-head-unborn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Run(root, "init", "-q");
            var gitReads = new List<string>();
            var mine = Read(root, inProcess: true, gitReads);
            Facts(mine).ShouldBe(Facts(Read(root, inProcess: false, null)));
            mine.ErrorCode.ShouldBe("git_exit");
            gitReads.ShouldContain("rev-parse --verify HEAD^{commit}", "HEAD is git's to refuse");
        }
        finally { GitFixtureCleanup.Delete(root); }
    }

    [Test]
    public void linked_worktree_reads_in_process()
    {
        using var repo = new Repo();
        var linked = Path.Combine(Path.GetTempPath(), "c835-head-linked-" + Guid.NewGuid().ToString("N"));
        try
        {
            repo.Git("worktree", "add", "-q", "--detach", linked);
            File.WriteAllText(Path.Combine(linked, "seed.txt"), "linked edit\n");
            var gitReads = new List<string>();
            var mine = Read(linked, inProcess: true, gitReads);
            Facts(mine).ShouldBe(Facts(Read(linked, inProcess: false, null)));
            mine.DirtyFiles.ShouldBe(1);
            gitReads.ShouldBeEmpty();
        }
        finally
        {
            repo.Git("worktree", "remove", "--force", linked);
        }
    }

    private static SourceObservation Read(string repository, bool inProcess, ICollection<string>? gitReads)
    {
        try { return SourceSnapshot.ReadHead(repository, inProcess, gitReads); }
        catch (SourceReadException ex) { return SourceObservation.Unknown(ex.Code); }
    }

    private static (string, string?, string?, int?, string?, string?) Facts(SourceObservation o) =>
        (o.CaptureStatus, o.ErrorCode, o.Commit, o.DirtyFiles, o.Fingerprint, o.WorktreeRoot);

    private static string Run(string cwd, params string[] args) => Run(cwd, true, args);

    private static string Run(string cwd, bool check, params string[] args)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000)) { process.Kill(true); throw new TimeoutException("git " + string.Join(' ', args)); }
        if (check && process.ExitCode != 0)
            throw new InvalidOperationException("git " + string.Join(' ', args) + " exit " + process.ExitCode + ": " + stderr.GetAwaiter().GetResult());
        return stdout.GetAwaiter().GetResult();
    }

    private sealed class Repo : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "c835-head-" + Guid.NewGuid().ToString("N"));

        public Repo()
        {
            Directory.CreateDirectory(Root);
            Git("init", "-q");
            Git("config", "user.name", "Checkpoint Test");
            Git("config", "user.email", "checkpoint@example.invalid");
            Git("config", "core.autocrlf", "false");
            Write(".gitignore", "bin/\nobj/\nbin-*/\n");
            Write("seed.txt", "seed\n");
            Write("bin-x/tracked.txt", "tracked\n");
            Git("add", ".gitignore", "seed.txt");
            Git("add", "-f", "bin-x/tracked.txt");
            Git("commit", "-qm", "seed");
        }

        public string Head => Git("rev-parse", "HEAD").Trim();

        public string Full(string relative) => Path.Combine(Root, relative);

        public void Write(string relative, string text)
        {
            var full = Full(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        public string Git(params string[] args) => Run(Root, args);

        /// <summary>Every tracked file an hour old, then the index rewritten: no entry is racy.</summary>
        public void Settle()
        {
            foreach (var path in Git("ls-files", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
                if (new FileInfo(Full(path)) is { Exists: true, LinkTarget: null } file)
                    file.LastWriteTimeUtc = DateTime.UtcNow.AddHours(-1);
            Git("update-index", "-q", "--refresh");
        }

        /// <summary>A CRLF file committed under core.autocrlf=true with an old mtime (not racy); optionally edited.</summary>
        public void AutoCrlf(bool edit)
        {
            Git("config", "core.autocrlf", "true");
            Write("crlf.txt", "one\r\ntwo\r\n");
            File.SetLastWriteTimeUtc(Full("crlf.txt"), DateTime.UtcNow.AddHours(-1));
            Git("add", "crlf.txt");
            Git("commit", "-qm", "crlf");
            Settle();
            if (edit)
            {
                Write("crlf.txt", "one\r\nTWO\r\n");
                File.SetLastWriteTimeUtc(Full("crlf.txt"), DateTime.UtcNow.AddHours(-1).AddSeconds(5));
            }
        }

        /// <summary>A content conflict on seed.txt from a merge.</summary>
        public void Conflict()
        {
            Git("checkout", "-q", "-b", "other");
            Write("seed.txt", "other\n");
            Git("commit", "-qam", "other");
            Git("checkout", "-q", "-");
            Write("seed.txt", "mine\n");
            Git("commit", "-qam", "mine");
            Run(Root, false, "merge", "-q", "other");
        }

        public void Dispose() => GitFixtureCleanup.Delete(Root);
    }
}
