using System.Diagnostics;
using System.Security.Cryptography;
using Antiphon.GitInProcess;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// The runner's worktree creations made in process (<see cref="InProcessGitReads.TryAddWorktree"/>) against git's own
/// <c>worktree add</c> of the same command in a twin repository: every checked-out file's bytes (and executable bit
/// off Windows), the index entries, a clean status, the worktree's registration files, the branch and HEAD. Over a
/// new branch, a branch reset, a detached HEAD, nested directories, an executable file and eol attributes. What git
/// would check out differently, or refuse, is handed back (null) with nothing left behind. Real temp repositories,
/// git on PATH.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class LibGit2WorktreeAddVsGitTests
{
    private static readonly string NullFile = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    private static IReadOnlyDictionary<string, string?> Child()
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var env = new Dictionary<string, string?>(comparer);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            env[(string)e.Key] = (string?)e.Value;
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_CONFIG_GLOBAL"] = NullFile;
        env["GIT_TERMINAL_PROMPT"] = "0";
        env["GIT_OPTIONAL_LOCKS"] = "0";
        env["GIT_CONFIG_COUNT"] = "0";
        // The committer git's child runs as (RunAsync), so the in-process reflog identity can be compared.
        env["GIT_COMMITTER_NAME"] = "t";
        env["GIT_COMMITTER_EMAIL"] = "t@example.invalid";
        return env;
    }

    private static async Task<(int Exit, string Output, string Error)> RunAsync(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var (key, value) in Child()) start.Environment[key] = value;
        foreach (var (key, value) in new[] { ("GIT_AUTHOR_NAME", "t"), ("GIT_AUTHOR_EMAIL", "t@example.invalid"),
                     ("GIT_COMMITTER_NAME", "t"), ("GIT_COMMITTER_EMAIL", "t@example.invalid"),
                     ("GIT_AUTHOR_DATE", "2026-01-01T00:00:00Z"), ("GIT_COMMITTER_DATE", "2026-01-01T00:00:00Z") })
            start.Environment[key] = value;
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await output, await error);
    }

    private static async Task<string> GitAsync(string cwd, params string[] args)
    {
        var (exit, output, error) = await RunAsync(cwd, args);
        exit.ShouldBe(0, $"git {string.Join(' ', args)}{Environment.NewLine}{error}");
        return output;
    }

    private sealed class World : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("wtadd-diff-").FullName;
        public string Mine => Path.Combine(Root, "mine");
        public string Theirs => Path.Combine(Root, "theirs");
        public void Dispose() { try { ReadOnlyDirectory.Delete(Root); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    /// <summary>Two repositories with the same commits (fixed identities and dates, so the same ids).</summary>
    private static async Task<(World World, string Sha)> WorldAsync(bool attributes = false)
    {
        var w = new World();
        foreach (var repo in new[] { w.Mine, w.Theirs })
        {
            Directory.CreateDirectory(repo);
            await GitAsync(repo, "init", "-q", "-b", "master");
            Directory.CreateDirectory(Path.Combine(repo, "src", "deep", "er"));
            await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "readme\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "src", "a.txt"), "line one\nline two\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "src", "deep", "er", "b.cs"), "class B {}\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "run.sh"), "#!/bin/sh\necho hi\n");
            await File.WriteAllBytesAsync(Path.Combine(repo, "bin.dat"), [0, 1, 2, 13, 10, 255]);
            if (attributes) await File.WriteAllTextAsync(Path.Combine(repo, ".gitattributes"), "*.txt text eol=crlf\n*.dat binary\n");
            await GitAsync(repo, "add", "-A");
            await GitAsync(repo, "update-index", "--chmod=+x", "run.sh");
            await GitAsync(repo, "commit", "-q", "-m", "seed");
            await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "readme 2\n");
            await GitAsync(repo, "commit", "-q", "-am", "second");
        }
        var sha = (await GitAsync(w.Mine, "rev-parse", "HEAD")).Trim();
        (await GitAsync(w.Theirs, "rev-parse", "HEAD")).Trim().ShouldBe(sha);
        return (w, sha);
    }

    /// <summary>Every file under <paramref name="root"/> but its .git: relative path, content hash, executable bit.</summary>
    private static SortedDictionary<string, string> Files(string root)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative == ".git") continue;
            var exec = !OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != 0;
            files[relative] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) + (exec ? " +x" : "");
        }
        return files;
    }

    private static string Admin(string repo, string name, string file) =>
        File.ReadAllText(Path.Combine(repo, ".git", "worktrees", name, file)).Replace(repo.Replace('\\', '/'), "<repo>");

    /// <summary>libgit2 adds the worktree in Mine, git in Theirs; everything a caller or an agent sees agrees.</summary>
    private static async Task AddBothAsync(World w, Func<string, string[]> Args)
    {
        var shape = string.Join(' ', Args("<repo>"));
        var answered = InProcessGitReads.TryAddWorktree(w.Mine, Args(w.Mine), Child(), CancellationToken.None);
        answered.ShouldNotBeNull("must be added in process: " + shape + ": " + InProcessGitReads.LastFetchDecline);
        answered.Value.ShouldBe((0, ""), shape);
        var (exit, _, error) = await RunAsync(w.Theirs, Args(w.Theirs));
        exit.ShouldBe(0, shape + Environment.NewLine + error);
        var args = Args(w.Mine);
        var name = Path.GetFileName(args[^2]);
        var mine = args[^2];
        var theirs = Args(w.Theirs)[^2];
        Files(mine).ShouldBe(Files(theirs), shape);
        (await GitAsync(mine, "ls-files", "-s")).ShouldBe(await GitAsync(theirs, "ls-files", "-s"), shape);
        (await GitAsync(mine, "status", "--porcelain", "--untracked-files=all")).ShouldBe("", shape);
        (await GitAsync(mine, "rev-parse", "HEAD", "--symbolic-full-name", "HEAD", "--git-dir", "--git-common-dir"))
            .Replace(w.Mine.Replace('\\', '/'), "<repo>")
            .ShouldBe((await GitAsync(theirs, "rev-parse", "HEAD", "--symbolic-full-name", "HEAD", "--git-dir", "--git-common-dir"))
                .Replace(w.Theirs.Replace('\\', '/'), "<repo>"), shape);
        foreach (var file in new[] { "gitdir", "commondir", "HEAD" })
            Admin(w.Mine, name, file).Replace(Path.GetDirectoryName(mine)!.Replace('\\', '/'), "<parent>")
                .ShouldBe(Admin(w.Theirs, name, file).Replace(Path.GetDirectoryName(theirs)!.Replace('\\', '/'), "<parent>"), shape + " " + file);
        File.Exists(Path.Combine(w.Mine, ".git", "worktrees", name, "locked")).ShouldBeFalse(shape);
        Admin(w.Mine, name, "ORIG_HEAD").ShouldBe(Admin(w.Theirs, name, "ORIG_HEAD"), shape + " ORIG_HEAD");
        // The reflogs say what git's say: the new worktree's HEAD, and the branch's.
        (await GitAsync(mine, "reflog", "show", "--format=%gs %gn <%ge>", "HEAD"))
            .ShouldBe(await GitAsync(theirs, "reflog", "show", "--format=%gs %gn <%ge>", "HEAD"), shape + " HEAD reflog");
        if (args[2] == "-B")
            (await GitAsync(w.Mine, "reflog", "show", "--format=%gs", "refs/heads/" + args[3]))
                .ShouldBe(await GitAsync(w.Theirs, "reflog", "show", "--format=%gs", "refs/heads/" + args[3]), shape + " branch reflog");
        (await GitAsync(w.Mine, "for-each-ref", "--format=%(refname) %(objectname)", "refs/heads"))
            .ShouldBe(await GitAsync(w.Theirs, "for-each-ref", "--format=%(refname) %(objectname)", "refs/heads"), shape);
        // git sees the worktree the same way: listed, not prunable.
        (await GitAsync(w.Mine, "worktree", "list", "--porcelain")).Replace(w.Mine.Replace('\\', '/'), "<repo>")
            .ShouldBe((await GitAsync(w.Theirs, "worktree", "list", "--porcelain")).Replace(w.Theirs.Replace('\\', '/'), "<repo>"), shape);
        (await RunAsync(w.Mine, "fsck", "--no-dangling")).Exit.ShouldBe(0, shape);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Worktree_add_matches_git_for_a_new_branch_a_reset_branch_and_a_detached_head(bool attributes)
    {
        var (w, sha) = await WorldAsync(attributes);
        using var _ = w;
        var first = (await GitAsync(w.Mine, "rev-parse", "HEAD~1")).Trim();
        foreach (var repo in new[] { w.Mine, w.Theirs }) Directory.CreateDirectory(repo + "-wt");
        await AddBothAsync(w, repo => ["worktree", "add", "-B", "task-1", Path.Combine(repo + "-wt", "task-1"), sha]);
        // -B of a branch that exists (not checked out anywhere) resets it.
        foreach (var repo in new[] { w.Mine, w.Theirs }) await GitAsync(repo, "branch", "task-2", first);
        await AddBothAsync(w, repo => ["worktree", "add", "-B", "task-2", Path.Combine(repo + "-wt", "task-2"), sha]);
        await AddBothAsync(w, repo => ["-c", "core.longpaths=true", "worktree", "add", "--detach", Path.Combine(repo + "-wt", "slot-1"), first]);
    }

    [Test]
    public async Task What_git_would_check_out_differently_or_refuse_is_left_to_git_with_nothing_left_behind()
    {
        var (w, sha) = await WorldAsync();
        using var _ = w;
        var root = w.Mine + "-wt";
        Directory.CreateDirectory(root);
        var child = Child();
        string[] Add(string name, string? branch = "task") => branch is null
            ? ["worktree", "add", "--detach", Path.Combine(root, name), sha]
            : ["worktree", "add", "-B", branch, Path.Combine(root, name), sha];
        async Task DeclinedAsync(string why, string reason, string[] args)
        {
            var refs = await GitAsync(w.Mine, "for-each-ref", "--format=%(refname) %(objectname)");
            InProcessGitReads.TryAddWorktree(w.Mine, args, child, CancellationToken.None).ShouldBeNull(why);
            InProcessGitReads.LastFetchDecline.ShouldNotBeNull(why);
            InProcessGitReads.LastFetchDecline!.ShouldStartWith(reason, Case.Sensitive, why);
            (await GitAsync(w.Mine, "for-each-ref", "--format=%(refname) %(objectname)")).ShouldBe(refs, why);
            Directory.Exists(Path.Combine(w.Mine, ".git", "worktrees", Path.GetFileName(args[^2]))).ShouldBeFalse(why);
        }

        // Not the shapes taken.
        foreach (var args in new[]
                 {
                     new[] { "worktree", "add", "-b", "x", Path.Combine(root, "x"), sha },
                     new[] { "worktree", "add", "-B", "x", Path.Combine(root, "x"), "HEAD" },
                     new[] { "worktree", "add", "--detach", Path.Combine(root, "x") },
                     new[] { "worktree", "add", "-f", "--detach", Path.Combine(root, "x"), sha },
                 })
            InProcessGitReads.IsWorktreeAdd(args).ShouldBeFalse(string.Join(' ', args));

        // The branch checked out in the main worktree (git refuses).
        await DeclinedAsync("checked out", "branch checked out", Add("main-branch", "master"));
        // An existing path, even empty (git would accept an empty one; this leaves it to git).
        Directory.CreateDirectory(Path.Combine(root, "exists"));
        InProcessGitReads.TryAddWorktree(w.Mine, Add("exists"), child, CancellationToken.None).ShouldBeNull();
        InProcessGitReads.LastFetchDecline.ShouldBe("path");
        // A name git would sanitize.
        await DeclinedAsync("name", "worktree name", Add("odd name"));
        await DeclinedAsync("dots", "worktree name", Add("a..b"));
        if (!OperatingSystem.IsWindows()) await DeclinedAsync("trailing dot", "worktree name", Add("trail."));
        // A branch a linked worktree is rebasing (its HEAD detached meanwhile): git refuses -B of it.
        await GitAsync(w.Mine, "worktree", "add", "-q", "--detach", Path.Combine(root, "rebasing"), sha);
        var rebaseState = Path.Combine(w.Mine, ".git", "worktrees", "rebasing", "rebase-merge");
        Directory.CreateDirectory(rebaseState);
        await File.WriteAllTextAsync(Path.Combine(rebaseState, "head-name"), "refs/heads/task\n");
        await DeclinedAsync("rebase in a linked worktree", "branch checked out", Add("rebased"));
        Directory.Delete(rebaseState, recursive: true);
        // Relative registration paths (git 2.48+).
        using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Set("worktree.useRelativePaths", "true", LibGit2Sharp.ConfigurationLevel.Local);
        await DeclinedAsync("relative paths", "relative worktree paths", Add("relative"));
        using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Unset("worktree.useRelativePaths", LibGit2Sharp.ConfigurationLevel.Local);
        // Cancelled before it starts: thrown, nothing made.
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Should.Throw<OperationCanceledException>(() => InProcessGitReads.TryAddWorktree(w.Mine, Add("cancelled"), child, cancelled.Token));
            Directory.Exists(Path.Combine(root, "cancelled")).ShouldBeFalse();
            Directory.Exists(Path.Combine(w.Mine, ".git", "worktrees", "cancelled")).ShouldBeFalse();
        }
        // Abandoned by its caller: declined, everything it made removed, the branch as it was.
        var abandoned = new InProcessWriteState();
        abandoned.TryAbandon().ShouldBeTrue();
        var refsBefore = await GitAsync(w.Mine, "for-each-ref", "--format=%(refname) %(objectname)");
        InProcessGitReads.TryAddWorktree(w.Mine, Add("abandoned"), child, CancellationToken.None, abandoned).ShouldBeNull();
        InProcessGitReads.LastFetchDecline.ShouldBe("cancelled");
        Directory.Exists(Path.Combine(root, "abandoned")).ShouldBeFalse();
        Directory.Exists(Path.Combine(w.Mine, ".git", "worktrees", "abandoned")).ShouldBeFalse();
        (await GitAsync(w.Mine, "for-each-ref", "--format=%(refname) %(objectname)")).ShouldBe(refsBefore);
        // A post-checkout hook git would run.
        var hook = Path.Combine(w.Mine, ".git", "hooks", "post-checkout");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\nexit 0\n");
        await DeclinedAsync("post-checkout", "hook", Add("hooked"));
        File.Delete(hook);
        // A partial clone (git fetches missing blobs on demand), sparse checkout.
        foreach (var (key, value, reason) in new[] { ("remote.origin.promisor", "true", "partial clone"), ("core.sparseCheckout", "true", "sparse checkout") })
        {
            using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Set(key, value, LibGit2Sharp.ConfigurationLevel.Local);
            await DeclinedAsync(key, reason, Add("cfg"));
            using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Unset(key, LibGit2Sharp.ConfigurationLevel.Local);
        }
        // A filter driver named in the commit's attributes (git-lfs is one), and a submodule.
        await File.WriteAllTextAsync(Path.Combine(w.Mine, ".gitattributes"), "*.bin filter=lfs diff=lfs merge=lfs -text\n");
        await GitAsync(w.Mine, "add", ".gitattributes");
        await GitAsync(w.Mine, "commit", "-q", "-m", "lfs");
        var lfs = (await GitAsync(w.Mine, "rev-parse", "HEAD")).Trim();
        await DeclinedAsync("filter", "", ["worktree", "add", "--detach", Path.Combine(root, "lfs"), lfs]);
        await GitAsync(w.Mine, "rm", "-q", ".gitattributes");
        await GitAsync(w.Mine, "update-index", "--add", "--cacheinfo", "160000," + sha + ",vendor/sub");
        await GitAsync(w.Mine, "commit", "-q", "-m", "submodule");
        var sub = (await GitAsync(w.Mine, "rev-parse", "HEAD")).Trim();
        await DeclinedAsync("submodule", "submodule", ["worktree", "add", "--detach", Path.Combine(root, "sub"), sub]);
        // An environment the git child would see differently.
        var altered = new Dictionary<string, string?>(child) { ["GIT_DIR"] = w.Mine };
        InProcessGitReads.TryAddWorktree(w.Mine, Add("env"), altered, CancellationToken.None).ShouldBeNull();
        // Reflog settings outside the repository's own config (libgit2 and the git child read different files there).
        var global = Path.Combine(w.Root, "reflogs.gitconfig");
        await File.WriteAllTextAsync(global, "[core]\n\tlogAllRefUpdates = false\n");
        InProcessGitReads.TryAddWorktree(w.Mine, Add("reflogs"), new Dictionary<string, string?>(child) { ["GIT_CONFIG_GLOBAL"] = global },
            CancellationToken.None).ShouldBeNull();
        InProcessGitReads.LastFetchDecline.ShouldBe("child config file");
        // With all of that undone, it is taken.
        InProcessGitReads.TryAddWorktree(w.Mine, Add("fine"), child, CancellationToken.None).ShouldNotBeNull(InProcessGitReads.LastFetchDecline);
    }

    /// <summary>The handshake an in-process write and its waiting caller share: exactly one of commit and abandon wins.</summary>
    [Test]
    public void Commit_and_abandon_exclude_each_other()
    {
        var committed = new InProcessWriteState();
        committed.TryCommit().ShouldBeTrue();
        committed.TryAbandon().ShouldBeFalse();
        committed.IsAbandoned.ShouldBeFalse();
        var abandoned = new InProcessWriteState();
        abandoned.TryAbandon().ShouldBeTrue();
        abandoned.TryCommit().ShouldBeFalse();
        abandoned.IsAbandoned.ShouldBeTrue();
    }
}
