using System.Diagnostics;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// SafeDelete's tracked-path question (does <c>git ls-files -z -- &lt;path&gt;</c> at the owning checkout print
/// anything) answered in process from the index file, against the hardened git child that answers it otherwise.
/// Every probe states its route: answered in process (and then the answer must be git's, decided on git's own bytes)
/// or declined to git with a named reason. A wrong in-process answer would delete or keep a tracked file during
/// output cleanup, so the case variants, globs, other spellings and index layouts libgit2 cannot answer with
/// certainty are pinned as declines.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class SafeDeleteTrackedPathDifferentialTests : CheckpointTestBase
{
    private static readonly string[] Tracked =
        ["a.txt", "dir/b.txt", "dir/sub/c.txt", "dir.txt", "Mixed/Case.txt", "space dir/d.txt", "unicodé/e.txt"];

    private static readonly string[] Untracked = ["dir/untracked.txt", "dirx/f.txt", "bin-c/out.dll"];

    // Relative probe (forward slashes; "." segments and a trailing slash are canonicalised as SafeDelete's callers do),
    // the in-process route expected (null: answered in process) and, when answered, whether anything is tracked there.
    private static IEnumerable<(string Probe, string? Decline, bool Tracked)> Probes()
    {
        var windows = OperatingSystem.IsWindows();
        yield return ("", null, true);
        yield return ("a.txt", null, true);
        yield return ("dir", null, true);
        yield return ("dir/", null, true);
        yield return ("dir/sub", null, true);
        yield return ("dir/sub/c.txt", null, true);
        yield return ("dir/sub/../b.txt", null, true);
        yield return ("dir.txt", null, true);
        yield return ("dir/untracked.txt", null, false);
        yield return ("di", null, false);
        yield return ("dirx", null, false);
        yield return ("bin-c", null, false);
        yield return ("nope/deeper", null, false);
        yield return ("space dir", null, true);
        yield return ("unicodé", null, true);
        yield return ("Mixed", null, true);
        // Case variants: git matches a pathspec case-sensitively; on Windows the lookup sees a case-only match and
        // leaves it to git. On Linux the lookup is ordinal and answers (nothing there), as git does.
        yield return ("DIR", windows ? "case-only-match" : null, false);
        yield return ("mixed/case.txt", windows ? "case-only-match" : null, false);
        yield return ("MIXED", windows ? "case-only-match" : null, false);
        yield return ("A.TXT", windows ? "case-only-match" : null, false);
        yield return ("a*.txt", "pathspec-glob", false);
        yield return ("dir/[b].txt", "pathspec-glob", false);
        yield return ("dir/?.txt", "pathspec-glob", false);
    }

    [Test]
    public async Task in_process_tracked_answers_match_git_or_decline_with_a_reason()
    {
        var repo = Repository();
        Seed(repo, Tracked, Untracked);
        CheckpointFixtureProcess.Git(repo, new[] { "add", "--" }.Concat(Tracked).ToArray());
        var native = new CheckpointDelete(Native());
        var compared = 0;
        foreach (var (probe, decline, tracked) in Probes())
        {
            var full = Canonical(repo, probe);
            var answer = native.TrackedIndexAnswer(repo, [full], null, out var declined);
            Console.WriteLine($"probe '{probe}' in-process={Show(answer)} declined={declined ?? "-"}");
            declined.ShouldBe(decline, "route of '" + probe + "'");
            if (decline is not null)
            {
                answer.ShouldBeNull();
                continue;
            }
            answer.ShouldBe(tracked, "in-process answer for '" + probe + "'");
            GitLists(repo, full).ShouldBe(tracked, "git's answer for '" + probe + "'");
            compared++;
        }
        compared.ShouldBeGreaterThan(15);

        // The decision the caller makes is the same either way: one batch through the in-process reader, the same
        // batch through the git child (a supplied runner always asks git).
        var untrackedRoots = new[] { "dir/untracked.txt", "dirx", "bin-c", "nope" }.Select(p => Canonical(repo, p)).ToArray();
        var withTracked = untrackedRoots.Append(Canonical(repo, "dir/sub")).ToArray();
        var forced = new CheckpointDelete(ForcedGit());
        native.PreflightRoots(repo, untrackedRoots).ShouldBeNull();
        forced.PreflightRoots(repo, untrackedRoots).ShouldBeNull();
        native.PreflightRoots(repo, withTracked).ShouldBe("tracked");
        forced.PreflightRoots(repo, withTracked).ShouldBe("tracked");
        // The single-path form (rev-parse --show-toplevel, then ls-files at the toplevel on the git side).
        native.ExistingPathRefusal(Canonical(repo, "dir/sub/c.txt")).ShouldBe("tracked");
        forced.ExistingPathRefusal(Canonical(repo, "dir/sub/c.txt")).ShouldBe("tracked");
        native.ExistingPathRefusal(Canonical(repo, "bin-c")).ShouldBeNull();
        forced.ExistingPathRefusal(Canonical(repo, "bin-c")).ShouldBeNull();

        // Why case variants and pathspec variables decline: GIT_ICASE_PATHSPECS turns git's own answer around.
        GitLists(repo, Canonical(repo, "DIR")).ShouldBeFalse("git matches case-sensitively");
        GitLists(repo, Canonical(repo, "DIR"), ("GIT_ICASE_PATHSPECS", "1")).ShouldBeTrue("unless told otherwise");
        new CheckpointDelete(new CheckpointCleanupContext(new PathspecEnvironmentIo(), new CheckpointNativeGitRunner()))
            .TrackedIndexAnswer(repo, [Canonical(repo, "a.txt")], null, out var environment).ShouldBeNull();
        environment.ShouldBe("pathspec-environment");
        await Task.CompletedTask;
    }

    [Test]
    public async Task paths_outside_or_spelled_differently_and_untrusted_compositions_decline()
    {
        var repo = Repository();
        Seed(repo, ["a.txt"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        var native = new CheckpointDelete(Native());

        Route(native, repo, Path.GetDirectoryName(repo)!).ShouldBe("outside-checkout");
        Route(native, repo, Path.Combine(Path.GetDirectoryName(repo)!, "sibling")).ShouldBe("outside-checkout");
        // The checkout spelled other than its real path (case on Windows, a link elsewhere): git may resolve and compare
        // it differently, so the lookup does not guess.
        var other = OtherSpelling(repo);
        if (other is not null)
            Route(native, other, Path.Combine(other, "a.txt")).ShouldBe("owner-spelling");
        // A path that leaves the checkout by spelling (another case of the checkout's own name on Windows).
        if (OperatingSystem.IsWindows())
            Route(native, repo, SwapCase(repo) + "\\a.txt").ShouldBe("outside-checkout");

        native.TrackedIndexAnswer(repo, [Path.Combine(repo, "a.txt")], "git", out var custom).ShouldBeNull();
        custom.ShouldBe("custom-git");
        Route(new CheckpointDelete(ForcedGit()), repo, Path.Combine(repo, "a.txt")).ShouldBe("git-runner");
        Route(new CheckpointDelete(new CheckpointCleanupContext(new ForwardingNativeIo(), new CheckpointNativeGitRunner())),
            repo, Path.Combine(repo, "a.txt")).ShouldBe("io");
        Route(native, repo, Path.Combine(repo, "a.txt")).ShouldBeNull("the plain checkout is answered in process");
        await Task.CompletedTask;
    }

    [Test]
    public async Task index_layouts_libgit2_does_not_read_exactly_go_to_git()
    {
        var native = new CheckpointDelete(Native());

        // No index yet: git lists nothing, and so does the lookup.
        var empty = Repository();
        native.TrackedIndexAnswer(empty, [Path.Combine(empty, "x")], null, out var none).ShouldBe(false);
        none.ShouldBeNull();
        GitLists(empty, Path.Combine(empty, "x")).ShouldBeFalse();

        // A linked worktree (its .git is a file naming the git directory) is answered, and agrees with git.
        var main = Repository();
        Seed(main, ["a.txt", "dir/b.txt"], []);
        CheckpointFixtureProcess.Git(main, "add", "--", ".");
        Commit(main);
        var linked = Path.Combine(TempDir(), "linked");
        CheckpointFixtureProcess.Git(main, "worktree", "add", "-q", "--detach", linked, "HEAD");
        native.TrackedIndexAnswer(linked, [Path.Combine(linked, "dir")], null, out var worktree).ShouldBe(true);
        worktree.ShouldBeNull();
        GitLists(linked, Path.Combine(linked, "dir")).ShouldBeTrue();

        Declines(native, Layout(["update-index", "--index-version", "4"]), "repository");
        Declines(native, Layout(["update-index", "--skip-worktree", "a.txt"]), "repository"); // a version 3 index
        Declines(native, Layout(["update-index", "--split-index"]), "repository");
        Declines(native, Layout(["config", "core.sparseCheckout", "true"]), "repository");
        Declines(native, Conflicted(), "index-format");
        Declines(native, WithGitlink(), "index-format");
        await Task.CompletedTask;
    }

    private string Layout(string[] change)
    {
        var repo = Repository();
        Seed(repo, ["a.txt", "dir/b.txt"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        CheckpointFixtureProcess.Git(repo, change);
        return repo;
    }

    private string Conflicted()
    {
        var repo = Repository();
        Seed(repo, ["a.txt"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        Commit(repo);
        CheckpointFixtureProcess.Git(repo, "checkout", "-q", "-b", "side");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "side\n");
        Commit(repo, "-a");
        CheckpointFixtureProcess.Git(repo, "checkout", "-q", "main");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "main\n");
        Commit(repo, "-a");
        var merge = CheckpointFixtureProcess.Run(CheckpointFixtureProcess.CreateGitStartInfo(repo, null,
            "-c", "user.name=checkpoint", "-c", "user.email=checkpoint@example.invalid", "merge", "-q", "side"), 30_000);
        merge.Exit.ShouldNotBe(0, "the fixture merge must stop on a conflict");
        return repo;
    }

    private string WithGitlink()
    {
        var repo = Repository();
        Seed(repo, ["a.txt"], []);
        var nested = Path.Combine(repo, "nested");
        Directory.CreateDirectory(nested);
        CheckpointFixtureProcess.Git(nested, "init", "-q", "-b", "main");
        Seed(nested, ["inner.txt"], []);
        CheckpointFixtureProcess.Git(nested, "add", "--", ".");
        Commit(nested);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        return repo;
    }

    private static void Declines(CheckpointDelete native, string repo, string reason)
    {
        native.TrackedIndexAnswer(repo, [Path.Combine(repo, "a.txt")], null, out var declined).ShouldBeNull(repo);
        declined.ShouldBe(reason, repo);
    }

    private static string? Route(CheckpointDelete delete, string owner, string full)
    {
        delete.TrackedIndexAnswer(owner, [Path.TrimEndingDirectorySeparator(Path.GetFullPath(full))], null, out var declined);
        return declined;
    }

    private string Repository()
    {
        var repo = Path.Combine(TempDir(), "repo");
        Directory.CreateDirectory(repo);
        CheckpointFixtureProcess.Git(repo, "init", "-q", "-b", "main");
        return repo;
    }

    private static void Seed(string repo, IEnumerable<string> tracked, IEnumerable<string> untracked)
    {
        foreach (var relative in tracked.Concat(untracked))
        {
            var path = Path.Combine(repo, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, relative + "\n");
        }
    }

    private static void Commit(string repo, string? all = null)
    {
        var args = new List<string> { "-c", "user.name=checkpoint", "-c", "user.email=checkpoint@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "-q", "--no-verify", "-m", "fixture" };
        if (all is not null) args.Add(all);
        CheckpointFixtureProcess.Git(repo, args.ToArray());
    }

    // SafeDelete's callers pass GetFullPath without a trailing separator.
    private static string Canonical(string repo, string relative) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(repo, relative.Replace('/', Path.DirectorySeparatorChar))))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    // The same child SafeDelete's git path starts: hardened, at the checkout, `ls-files -z -- <full>`.
    private static bool GitLists(string repo, string full, params (string Name, string Value)[] environment)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repo };
        foreach (var argument in new[] { "-C", repo, "ls-files", "-z", "--", full }) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment) start.Environment[name] = value;
        var result = CheckpointProcessRunner.Run(start, 30_000, git: true);
        result.TimedOut.ShouldBeFalse();
        result.Exit.ShouldBe(0, result.Stderr);
        return result.Stdout.Length != 0;
    }

    private static CheckpointCleanupContext Native() => new(new CheckpointNativeIo(), new CheckpointNativeGitRunner());

    private static CheckpointCleanupContext ForcedGit() => new(new CheckpointNativeIo(),
        new CheckpointNativeGitRunner((start, timeout, git) => CheckpointProcessRunner.Run(start, timeout, git: git)));

    private static string Show(bool? answer) => answer is { } value ? value.ToString() : "declined";

    private string? OtherSpelling(string repo)
    {
        if (OperatingSystem.IsWindows()) return SwapCase(repo);
        var link = Path.Combine(TempDir(), "link");
        try { Directory.CreateSymbolicLink(link, repo); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return link;
    }

    // Every letter after the drive in the other case: the same directory on Windows, never its real spelling.
    private static string SwapCase(string path) =>
        path[..2] + string.Concat(path[2..].Select(c => char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)));

    private sealed class PathspecEnvironmentIo : ForwardingNativeIo
    {
        public override string? EnvironmentVariable(string name) =>
            name == "GIT_ICASE_PATHSPECS" ? "1" : base.EnvironmentVariable(name);
        public override bool ReadsRealFileSystem => true;
    }
}
