using System.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// The runner's git reads that libgit2 answers give git's answer: the same output and exit code as a forced git
/// child, and git itself wherever the child's config could change what it reads.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class RunnerInProcessGitTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    // The real starter is eligible; any other delegate (here a lambda) always starts git.
    private static Task<(int ExitCode, string Stdout, string Stderr)> Fast(string cwd, params string[] args) =>
        RunnerWorkspaceService.RunGitAsync(cwd, Process.Start, Budget, default, args);

    private static Task<(int ExitCode, string Stdout, string Stderr)> Spawned(string cwd, params string[] args) =>
        RunnerWorkspaceService.RunGitAsync(cwd, psi => Process.Start(psi), Budget, default, args);

    [Test]
    public async Task LsRemoteOfLocalPathMatchesGit()
    {
        using var scratch = new Root();
        var origin = Path.Combine(scratch.Path, "origin.git");
        C0824SlotScratch.Git(scratch.Path, "init", "--bare", "-b", "master", origin);
        C0824SlotScratch.Git(scratch.Repo, "commit", "--allow-empty", "-m", "base");
        C0824SlotScratch.Git(scratch.Repo, "push", origin, "master", "master:refs/heads/x/master");

        foreach (var reference in new[] { "refs/heads/master", "master", "refs/heads/absent" })
        {
            string[] args = ["ls-remote", "--refs", "--exit-code", "--", origin, reference];
            var fast = await Fast(scratch.Repo, args);
            fast.ShouldBe(await Spawned(scratch.Repo, args), reference);
        }

        // A rewrite rule in the repository's config: git lists the other endpoint, so git must answer.
        var other = Path.Combine(scratch.Path, "other.git");
        C0824SlotScratch.Git(scratch.Path, "init", "--bare", "-b", "master", other);
        C0824SlotScratch.Git(scratch.Repo, "config", "url." + other + ".insteadOf", origin);
        string[] rewritten = ["ls-remote", "--refs", "--exit-code", "--", origin, "refs/heads/master"];
        var answer = await Fast(scratch.Repo, rewritten);
        answer.ShouldBe(await Spawned(scratch.Repo, rewritten));
        answer.ExitCode.ShouldBe(2, "the rewritten endpoint is empty");
    }

    [Test]
    public async Task Inspection_reads_answered_in_process_match_the_isolated_git_child()
    {
        using var scratch = new Root();
        var origin = Path.Combine(scratch.Path, "origin.git");
        C0824SlotScratch.Git(scratch.Path, "init", "--bare", "-b", "master", origin);
        File.WriteAllText(Path.Combine(scratch.Repo, ".gitignore"), "*.log\n");
        File.WriteAllText(Path.Combine(scratch.Repo, "a.txt"), "a\n");
        C0824SlotScratch.Git(scratch.Repo, "add", ".");
        C0824SlotScratch.Git(scratch.Repo, "commit", "-m", "base");
        C0824SlotScratch.Git(scratch.Repo, "remote", "add", "origin", origin);
        C0824SlotScratch.Git(scratch.Repo, "push", "origin", "master");
        C0824SlotScratch.Git(scratch.Repo, "fetch", "origin");
        File.WriteAllText(Path.Combine(scratch.Repo, "a.txt"), "b\n");
        C0824SlotScratch.Git(scratch.Repo, "commit", "-am", "ahead");
        File.WriteAllText(Path.Combine(scratch.Repo, "new.txt"), "n\n");
        File.WriteAllText(Path.Combine(scratch.Repo, "x.log"), "l\n");
        var head = C0824SlotScratch.Git(scratch.Repo, "rev-parse", "HEAD").Trim();
        var published = C0824SlotScratch.Git(scratch.Repo, "rev-parse", "origin/master").Trim();

        string[][] reads =
        [
            ["symbolic-ref", "-q", "HEAD"],
            ["rev-parse", "HEAD"],
            ["rev-parse", "--show-toplevel"],
            ["rev-parse", "--path-format=absolute", "--git-common-dir"],
            ["remote", "get-url", "origin"],
            ["ls-files", "-v", "-z"],
            ["status", "--porcelain", "--untracked-files=all", "--ignore-submodules=none"],
            ["ls-files", "--others", "--ignored", "--exclude-standard", "-z"],
            ["cat-file", "-e", published + "^{commit}"],
            ["merge-base", "--is-ancestor", head, published],
            ["merge-base", "--is-ancestor", published, head],
            ["rev-list", "--count", "HEAD", "--not", "--remotes=origin"],
            ["rev-list", "--count", published, "--not", "--remotes=origin"],
            ["ls-remote", "--refs", "--", origin, "refs/heads/master"],
            ["ls-remote", "--refs", "--", origin, "refs/heads/absent"],
        ];
        var counting = new Counting();
        var declined = new List<string>();
        foreach (var read in reads)
        {
            var answeredBefore = counting.Answered;
            await RunnerWorkspaceService.RunInspectionGitAsync(scratch.Repo, counting.Start, Budget, default, read);
            if (counting.Answered == answeredBefore) declined.Add(string.Join(' ', read));
            counting.Answered = answeredBefore;
            var spawned = await RunnerWorkspaceService.RunInspectionGitAsync(scratch.Repo, psi => Process.Start(psi), Budget, default, read);
            var fast = await RunnerWorkspaceService.RunInspectionGitAsync(scratch.Repo, counting.Start, Budget, default, read);
            // Exit code and output: the isolated child's GIT_GRAFT_FILE makes git add a deprecation hint on stderr, which
            // no inspection caller reads on success.
            (fast.ExitCode, fast.Stdout).ShouldBe((spawned.ExitCode, spawned.Stdout), string.Join(' ', read));
        }
        declined.ShouldBeEmpty("every inspection read here is libgit2's");

        // A replace ref: the inspection child reads with --no-replace-objects, and libgit2 leaves the repository to git.
        C0824SlotScratch.Git(scratch.Repo, "replace", head, published);
        var before = counting.Answered;
        string[] replaced = ["rev-parse", "HEAD^{tree}"];
        var viaGit = await RunnerWorkspaceService.RunInspectionGitAsync(scratch.Repo, psi => Process.Start(psi), Budget, default, replaced);
        var viaFast = await RunnerWorkspaceService.RunInspectionGitAsync(scratch.Repo, counting.Start, Budget, default, replaced);
        (viaFast.ExitCode, viaFast.Stdout).ShouldBe((viaGit.ExitCode, viaGit.Stdout));
        counting.Answered.ShouldBe(before);
    }

    // A test starter isolating its children with an empty global file of its own (no system level): ls-remote is
    // answered in process unless the repository's own config rewrites the endpoint, and the empty file counts as the
    // null device, so every such child shares one config view.
    [Test]
    public async Task Isolated_test_children_reads_and_ls_remote_match_git()
    {
        using var scratch = new Root();
        var origin = Path.Combine(scratch.Path, "origin.git");
        C0824SlotScratch.Git(scratch.Path, "init", "--bare", "-b", "master", origin);
        File.WriteAllText(Path.Combine(scratch.Repo, "a.txt"), "a\n");
        C0824SlotScratch.Git(scratch.Repo, "add", ".");
        C0824SlotScratch.Git(scratch.Repo, "commit", "-m", "base");
        C0824SlotScratch.Git(scratch.Repo, "remote", "add", "origin", origin);
        C0824SlotScratch.Git(scratch.Repo, "push", "origin", "master");
        File.WriteAllText(Path.Combine(scratch.Repo, "new.txt"), "n\n");
        var empty = Path.Combine(scratch.Path, "empty.gitconfig");
        File.WriteAllText(empty, "");
        var isolating = new Counting(empty);
        Process? Spawn(ProcessStartInfo psi) { isolating.Isolate(psi); return Process.Start(psi); }

        string[][] reads =
        [
            ["ls-remote", "--refs", "--exit-code", "--", origin, "refs/heads/master"],
            ["ls-remote", "--refs", "--", origin, "refs/heads/absent"],
            ["remote", "get-url", "--push", "--all", "origin"],
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none"],
        ];
        foreach (var read in reads)
        {
            var before = isolating.Answered;
            var fast = await RunnerWorkspaceService.RunGitAsync(scratch.Repo, isolating.Start, Budget, default, read);
            var spawned = await RunnerWorkspaceService.RunGitAsync(scratch.Repo, Spawn, Budget, default, read);
            (fast.ExitCode, fast.Stdout).ShouldBe((spawned.ExitCode, spawned.Stdout), string.Join(' ', read));
            isolating.Answered.ShouldBe(before + 1, "answered in process: " + string.Join(' ', read));
        }

        // A rewrite in the repository's own config: ls-remote is git's.
        C0824SlotScratch.Git(scratch.Repo, "config", "url." + origin + ".insteadOf", "elsewhere:");
        var rewritten = isolating.Answered;
        await RunnerWorkspaceService.RunGitAsync(scratch.Repo, isolating.Start, Budget, default, reads[0]);
        isolating.Answered.ShouldBe(rewritten, "the repository rewrites URLs: git's to list");
    }

    private sealed class Counting(string? emptyGlobal = null) : RunnerWorkspaceService.IInProcessGitStarter
    {
        public void Isolate(ProcessStartInfo psi)
        {
            if (emptyGlobal is null) return;
            psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            psi.Environment["GIT_CONFIG_GLOBAL"] = emptyGlobal;
        }

        public int Answered;
        public Process? Start(ProcessStartInfo psi) { Isolate(psi); return Process.Start(psi); }
        public bool MayAnswerInProcess(ProcessStartInfo psi) { Isolate(psi); return true; }
        public void AnsweredInProcess(ProcessStartInfo psi) => Answered++;
    }

    private sealed class Root : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("runner-inproc-").FullName;
        public string Repo => System.IO.Path.Combine(Path, "repo");

        public Root()
        {
            C0824SlotScratch.Git(Path, "init", "-b", "master", Repo);
            C0824SlotScratch.Git(Repo, "config", "user.name", "runner test");
            C0824SlotScratch.Git(Repo, "config", "user.email", "runner@example.invalid");
            C0824SlotScratch.Git(Repo, "config", "commit.gpgsign", "false");
        }

        public void Dispose()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
