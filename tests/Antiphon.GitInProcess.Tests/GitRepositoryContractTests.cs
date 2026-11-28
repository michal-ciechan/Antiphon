using System.Diagnostics;
using Antiphon.GitApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// The <see cref="IGitRepository"/> contract: one set of expectations per question, run against each implementation
/// (R10, docs/test-performance-standards.md). <see cref="InProcessGitRepositoryContractTests"/> runs it through the
/// server's runner, which answers in process where it can; <see cref="RealGitRepositoryContractTests"/> through a runner
/// that only starts git. Both must pass the same assertions.
/// </summary>
public abstract class GitRepositoryContractTests
{
    protected abstract IGitRepository Open(string path);

    private static async Task<string> GitAsync(string cwd, params string[] args)
    {
        var (output, exit) = await RealGitRunner.RunRawAsync(cwd, args);
        exit.ShouldBe(0, "git " + string.Join(' ', args));
        return output;
    }

    private sealed class Repo : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("contract-").FullName;

        public void Dispose()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static async Task<Repo> CreateAsync()
        {
            var repo = new Repo();
            await GitAsync(repo.Path, "init", "-q", "-b", "master");
            await repo.CommitAsync("base.txt", "base\n", "base");
            return repo;
        }

        public async Task<string> CommitAsync(string file, string content, string message)
        {
            await File.WriteAllTextAsync(System.IO.Path.Combine(Path, file), content);
            await GitAsync(Path, "add", "--", file);
            await GitAsync(Path, "commit", "-q", "-m", message);
            return (await GitAsync(Path, "rev-parse", "HEAD")).Trim();
        }
    }

    [Test]
    public async Task Resolves_commits_and_reports_absent_ones()
    {
        using var repo = await Repo.CreateAsync();
        var head = (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim();
        await GitAsync(repo.Path, "tag", "-a", "-m", "annotated", "v1");
        var git = Open(repo.Path);
        (await git.ResolveCommitAsync("HEAD", default)).ShouldBe(head);
        (await git.ResolveCommitAsync("master", default)).ShouldBe(head);
        (await git.ResolveCommitAsync("refs/heads/master", default)).ShouldBe(head);
        (await git.ResolveCommitAsync("v1", default)).ShouldBe(head, "an annotated tag peels to its commit");
        (await git.ResolveCommitAsync(head, default)).ShouldBe(head);
        (await git.ResolveCommitAsync("missing-branch", default)).ShouldBeNull();
        (await git.ResolveCommitAsync(new string('a', 40), default)).ShouldBeNull();
        (await git.ResolveCommitAsync("HEAD^{tree}", default)).ShouldBeNull("a tree is not a commit");
    }

    [Test]
    public async Task Answers_ancestry_and_the_common_directory()
    {
        using var repo = await Repo.CreateAsync();
        var first = (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim();
        var second = await repo.CommitAsync("b.txt", "b\n", "b");
        var git = Open(repo.Path);
        (await git.IsAncestorAsync(first, second, default)).ShouldBeTrue();
        (await git.IsAncestorAsync(second, first, default)).ShouldBeFalse();
        (await git.IsAncestorAsync(second, second, default)).ShouldBeTrue();
        await Should.ThrowAsync<GitCommandException>(() => git.IsAncestorAsync(new string('a', 40), second, default));
        var common = await git.CommonDirectoryAsync(default);
        Path.GetFullPath(common).TrimEnd('/', '\\').ShouldBe(Path.GetFullPath(Path.Combine(repo.Path, ".git")), StringCompareShould.IgnoreCase);
    }

    [Test]
    public async Task Lists_ref_tips_exactly_and_filters_by_merged()
    {
        using var repo = await Repo.CreateAsync();
        var master = (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim();
        await GitAsync(repo.Path, "branch", "at-base");
        // Only group/nested exists: for-each-ref refs/heads/group lists it, and the intent must leave it out.
        await GitAsync(repo.Path, "branch", "group/nested");
        await GitAsync(repo.Path, "checkout", "-q", "-b", "ahead");
        var ahead = await repo.CommitAsync("a.txt", "a\n", "a");
        var git = Open(repo.Path);
        string[] refs = ["refs/heads/ahead", "refs/heads/at-base", "refs/heads/group", "refs/heads/master", "refs/heads/missing"];
        var tips = await git.RefTipsAsync(refs, null, default);
        tips.Count.ShouldBe(3, "absent refs and refs below a name are left out");
        tips.ContainsKey("refs/heads/group").ShouldBeFalse();
        tips["refs/heads/ahead"].ShouldBe(ahead);
        tips["refs/heads/at-base"].ShouldBe(master);
        var merged = await git.RefTipsAsync(refs, master, default);
        merged.Keys.Order().ShouldBe(["refs/heads/at-base", "refs/heads/master"]);
        (await git.RefTipsAsync([], null, default)).ShouldBeEmpty();
    }

    [Test]
    public async Task Reports_clean_and_dirty_checkouts()
    {
        using var repo = await Repo.CreateAsync();
        var git = Open(repo.Path);
        (await git.IsCleanAsync(default)).ShouldBeTrue();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "untracked.txt"), "u\n");
        (await git.IsCleanAsync(default)).ShouldBeFalse("untracked files count");
        File.Delete(Path.Combine(repo.Path, "untracked.txt"));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "base.txt"), "changed\n");
        (await git.IsCleanAsync(default)).ShouldBeFalse("unstaged changes count");
        await GitAsync(repo.Path, "add", "base.txt");
        (await git.IsCleanAsync(default)).ShouldBeFalse("staged changes count");
    }

    [Test]
    public async Task Lists_worktrees_main_first()
    {
        using var repo = await Repo.CreateAsync();
        var head = (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim();
        var linked = repo.Path + "-linked";
        var detached = repo.Path + "-detached";
        try
        {
            await GitAsync(repo.Path, "worktree", "add", "-q", "-b", "linked", linked);
            await GitAsync(repo.Path, "worktree", "add", "-q", "--detach", detached);
            await GitAsync(repo.Path, "worktree", "lock", detached);
            var worktrees = await Open(repo.Path).WorktreesAsync(default);
            worktrees.Count.ShouldBe(3);
            static string Norm(string p) => Path.GetFullPath(p).TrimEnd('/', '\\');
            Norm(worktrees[0].Path).ShouldBe(Norm(repo.Path), StringCompareShould.IgnoreCase);
            worktrees[0].Branch.ShouldBe("refs/heads/master");
            worktrees[0].Head.ShouldBe(head);
            var byPath = worktrees.ToDictionary(w => Norm(w.Path), StringComparer.OrdinalIgnoreCase);
            byPath[Norm(linked)].Branch.ShouldBe("refs/heads/linked");
            byPath[Norm(detached)].IsDetached.ShouldBeTrue();
            byPath[Norm(detached)].IsLocked.ShouldBeTrue();
            byPath[Norm(detached)].Branch.ShouldBeNull();
        }
        finally
        {
            await RealGitRunner.RunRawAsync(repo.Path, "worktree", "unlock", detached);
            await RealGitRunner.RunRawAsync(repo.Path, "worktree", "remove", "--force", detached);
            await RealGitRunner.RunRawAsync(repo.Path, "worktree", "remove", "--force", linked);
            foreach (var dir in new[] { linked, detached })
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Sees_a_merge_in_progress()
    {
        using var repo = await Repo.CreateAsync();
        await GitAsync(repo.Path, "checkout", "-q", "-b", "left");
        await repo.CommitAsync("base.txt", "left\n", "left");
        await GitAsync(repo.Path, "checkout", "-q", "master");
        await repo.CommitAsync("base.txt", "right\n", "right");
        var git = Open(repo.Path);
        (await git.OperationInProgressAsync(default)).ShouldBeFalse();
        (await RealGitRunner.RunRawAsync(repo.Path, "merge", "left")).Exit.ShouldNotBe(0, "the merge conflicts");
        (await git.OperationInProgressAsync(default)).ShouldBeTrue();
    }
}

/// <summary>The contract through the server's runner: libgit2 in process where it can answer.</summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
[InheritsTests]
public sealed class InProcessGitRepositoryContractTests : GitRepositoryContractTests
{
    protected override IGitRepository Open(string path)
    {
        var repository = new LandingGit().Open(path);
        // With in-process reads on (the default), the server's runner must hand out the libgit2 repository;
        // otherwise this class would silently repeat the git-only run.
        if (Antiphon.GitInProcess.InProcessGitReads.Enabled)
            repository.ShouldBeOfType<GitRepository>("the server's runner reads this repository in process");
        return repository;
    }
}

/// <summary>The contract through a runner that only ever starts git.</summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
[InheritsTests]
public sealed class RealGitRepositoryContractTests : GitRepositoryContractTests
{
    protected override IGitRepository Open(string path) => new GitCommandRepository(new RealGitRunner(), path);
}

/// <summary>Starts git for every command (no in-process answers): no system config, no prompts, killed after 60 s.</summary>
internal sealed class RealGitRunner : IGitCommandRunner
{
    public async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var (output, exit) = await RunRawAsync(repository, arguments.ToArray());
        return new LandingGitResult(exit, output, exit == 0 ? "" : $"git_exit_{exit}");
    }

    internal static async Task<(string Output, int Exit)> RunRawAsync(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        foreach (var (key, value) in new[] { ("GIT_AUTHOR_NAME", "t"), ("GIT_AUTHOR_EMAIL", "t@example.invalid"),
                     ("GIT_COMMITTER_NAME", "t"), ("GIT_COMMITTER_EMAIL", "t@example.invalid") })
            start.Environment[key] = value;
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException("git " + string.Join(' ', args) + " did not exit within 60 s");
        }
        _ = await error;
        return (await output, p.ExitCode);
    }
}
