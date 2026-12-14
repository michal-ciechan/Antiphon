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
/// certainty are pinned as declines. Every child (git, and cmd.exe making a junction) runs on repositories and
/// paths this fixture owns, so the class needs neither the strict lane nor the checkpoint-tool lane.
/// </summary>
[Category("Integration")]
// Git lane (group-110 round 7): its children are git and cmd.exe on repositories it owns; no build, no tool process and no test host, so it runs beside the checkpoint-tool lane.
[ParallelLimiter<CheckpointGitSpawnLimit>]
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
        // Case variants: on Windows NTFS opens them as the tracked file, so they are tracked (a refusal), as the git
        // query with --icase-pathspecs says too; plain git (case-sensitive) would not. On Linux both are ordinal.
        yield return ("DIR", null, windows);
        yield return ("mixed/case.txt", null, windows);
        yield return ("MIXED", null, windows);
        yield return ("A.TXT", null, windows);
        yield return ("DIR/SUB/C.TXT", null, windows);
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

        // Plain git matches case-sensitively: why the git query adds --icase-pathspecs on Windows, and why a pathspec
        // variable (which changes git's matching) declines.
        GitLists(repo, Canonical(repo, "DIR"), icase: false).ShouldBeFalse("git matches case-sensitively");
        GitLists(repo, Canonical(repo, "DIR"), icase: false, ("GIT_ICASE_PATHSPECS", "1")).ShouldBeTrue("unless told otherwise");
        new CheckpointDelete(new CheckpointCleanupContext(new PathspecEnvironmentIo(), new CheckpointNativeGitRunner()))
            .TrackedIndexAnswer(repo, [Canonical(repo, "a.txt")], null, out var environment).ShouldBeNull();
        environment.ShouldBe("pathspec-environment");
        // The same through the process environment the git child inherits. "0" is git's false: a concurrent git child
        // elsewhere in this process matches exactly as without it, while the lookup still declines on any value.
        Environment.SetEnvironmentVariable("GIT_ICASE_PATHSPECS", "0");
        try
        {
            native.TrackedIndexAnswer(repo, [Canonical(repo, "a.txt")], null, out var inherited).ShouldBeNull();
            inherited.ShouldBe("pathspec-environment");
        }
        finally { Environment.SetEnvironmentVariable("GIT_ICASE_PATHSPECS", null); }
        await Task.CompletedTask;
    }

    [Test]
    public async Task case_variants_of_tracked_paths_are_refused_on_windows_in_process_and_through_git()
    {
        if (!OperatingSystem.IsWindows()) return; // NTFS case folding; Linux paths are distinct files.
        var repo = Repository();
        Seed(repo, ["src/x.cs", "dir/b.txt"], ["bin-c/out.dll"]);
        CheckpointFixtureProcess.Git(repo, "add", "--", "src/x.cs", "dir/b.txt");
        var native = new CheckpointDelete(Native());
        var forced = new CheckpointDelete(ForcedGit());
        // A case variant of a tracked file and of a tracked directory: the caller's decision is a refusal, both ways.
        foreach (var variant in new[] { "SRC/x.cs", "src/X.CS", "DIR", "Dir/B.txt" })
        {
            var full = Canonical(repo, variant);
            native.PreflightRoots(repo, [full]).ShouldBe("tracked", "in-process preflight of " + variant);
            forced.PreflightRoots(repo, [full]).ShouldBe("tracked", "git preflight of " + variant);
            native.ExistingPathRefusal(full).ShouldBe("tracked", "in-process existing " + variant);
            forced.ExistingPathRefusal(full).ShouldBe("tracked", "git existing " + variant);
        }
        // An untracked sibling stays deletable both ways.
        native.PreflightRoots(repo, [Canonical(repo, "BIN-C")]).ShouldBeNull();
        forced.PreflightRoots(repo, [Canonical(repo, "BIN-C")]).ShouldBeNull();
        // The checkout itself spelled in another case: never "untracked" (git's answer or its refusal).
        native.PreflightRoots(repo, [SwapCase(repo) + "\\src\\x.cs"]).ShouldNotBeNull();
        await Task.CompletedTask;
    }

    [Test]
    public async Task non_ascii_case_variants_are_refused_on_windows_through_every_route()
    {
        if (!OperatingSystem.IsWindows()) return; // NTFS folds non-ASCII letters too; Linux paths are distinct files.
        // A checkout whose in-process read declines for an unrelated reason (a gitlink), so git answers there.
        var repo = Repository();
        Seed(repo, ["ÄDir/É.txt", "a.txt"], ["Öut/x.txt"]);
        var nested = Path.Combine(repo, "nested");
        Directory.CreateDirectory(nested);
        CheckpointFixtureProcess.Git(nested, "init", "-q", "-b", "main");
        Seed(nested, ["inner.txt"], []);
        CheckpointFixtureProcess.Git(nested, "add", "--", ".");
        Commit(nested);
        CheckpointFixtureProcess.Git(repo, "add", "--", "ÄDir/É.txt", "a.txt", "nested");
        var native = new CheckpointDelete(Native());
        native.TrackedIndexAnswer(repo, [Path.Combine(repo, "a.txt")], null, out var declined).ShouldBeNull();
        declined.ShouldBe("index-format", "the gitlink sends every question to git");
        var plain = Repository();
        Seed(plain, ["ÄDir/É.txt"], ["Öut/x.txt"]);
        CheckpointFixtureProcess.Git(plain, "add", "--", "ÄDir/É.txt");

        foreach (var root in new[] { repo, plain })
        {
            var deleteRoutes = new (string Name, CheckpointDelete Delete)[]
                { ("native", native), ("forced-git", new CheckpointDelete(ForcedGit())) };
            foreach (var variant in new[] { "ädir/é.txt", "ädir", "ÄDIR/é.TXT" })
            {
                var full = Canonical(root, variant);
                File.Exists(full).ShouldBe(variant.Contains('.'), "NTFS opens " + variant + " as the tracked path");
                // git alone, even with --icase-pathspecs, folds ASCII only: it lists nothing for these.
                GitLists(root, full).ShouldBeFalse("git's icase query for " + variant);
                foreach (var (name, delete) in deleteRoutes)
                {
                    delete.PreflightRoots(root, [full]).ShouldBe("tracked", name + " preflight " + variant + " at " + root);
                    delete.ExistingPathRefusal(full).ShouldBe("tracked", name + " existing " + variant + " at " + root);
                }
            }
            // An untracked non-ASCII path stays deletable on every route.
            foreach (var (name, delete) in deleteRoutes)
                delete.PreflightRoots(root, [Canonical(root, "öut")]).ShouldBeNull(name + " untracked at " + root);
        }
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
        Declines(native, Layout(["config", "core.worktree", "."]), "repository");
        // Any safe.directory entry libgit2 can see declines. The suite isolates libgit2 from the machine's global and
        // system files, so the entry here is repository-local (honoured by neither reader); the check sees every level.
        Declines(native, Layout(["config", "safe.directory", "*"]), "repository");
        await Task.CompletedTask;
    }

    [Test]
    public async Task links_errors_and_parse_reuse_take_the_right_route()
    {
        var native = new CheckpointDelete(Native());

        // A link part-way down the path: git refuses a pathspec beyond a symbolic link, so git answers.
        var linked = Repository();
        Seed(linked, ["real/x.txt"], []);
        CheckpointFixtureProcess.Git(linked, "add", "--", ".");
        var link = Path.Combine(linked, "jlink");
        if (CreateDirectoryLink(link, Path.Combine(linked, "real")))
        {
            // The fixture teardown refuses a temp root holding a link: remove the link itself (not its target) here.
            try { Route(native, linked, Path.Combine(link, "x.txt")).ShouldBe("link-parent"); }
            finally { Directory.Delete(link); }
        }
        else
            Console.WriteLine("link-parent: no directory link could be created here; route not exercised");

        // An exception from the context's I/O (not only IOException) is a decline, never an answer.
        var repo = Repository();
        Seed(repo, ["dir/b.txt"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        new CheckpointDelete(new CheckpointCleanupContext(new ThrowingIo(), new CheckpointNativeGitRunner()))
            .TrackedIndexAnswer(repo, [Path.Combine(repo, "dir", "b.txt")], null, out var thrown).ShouldBeNull();
        thrown.ShouldBe("error InvalidOperationException");
        // An exception inside the index read is labelled an error too, not a repository layout.
        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(Path.Combine(repo, ".git", "index"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                native.TrackedIndexAnswer(repo, [Path.Combine(repo, "dir")], null, out var locked).ShouldBeNull();
                locked.ShouldBe("error IOException");
            }
        }
        native.TrackedIndexAnswer(repo, [Path.Combine(repo, "dir")], null, out var unlocked).ShouldBe(true);
        unlocked.ShouldBeNull();

        // One context's parse is reused only for identical index bytes, and the bytes alone decide ls-files: two
        // checkouts sharing an index byte for byte give the same answers, and a change to one is seen at once.
        var first = Repository();
        Seed(first, ["a.txt", "dir/b.txt"], []);
        CheckpointFixtureProcess.Git(first, "add", "--", ".");
        var second = Repository();
        File.Copy(Path.Combine(first, ".git", "index"), Path.Combine(second, ".git", "index"), overwrite: true);
        foreach (var (root, probe, expected) in new[] { (first, "dir", true), (second, "dir", true), (second, "only-b.txt", false) })
        {
            native.TrackedIndexAnswer(root, [Path.Combine(root, probe)], null, out var reused).ShouldBe(expected, root + " " + probe);
            reused.ShouldBeNull();
            GitLists(root, Path.Combine(root, probe)).ShouldBe(expected, "git at " + root + " " + probe);
        }
        Seed(second, ["only-b.txt"], []);
        CheckpointFixtureProcess.Git(second, "add", "--", "only-b.txt");
        foreach (var (root, expected) in new[] { (second, true), (first, false) })
        {
            native.TrackedIndexAnswer(root, [Path.Combine(root, "only-b.txt")], null, out var fresh).ShouldBe(expected, root);
            fresh.ShouldBeNull();
            GitLists(root, Path.Combine(root, "only-b.txt")).ShouldBe(expected, "git at " + root);
        }
        native.TrackedIndexAnswer(first, [Path.Combine(first, "dir")], null, out _).ShouldBe(true);
        await Task.CompletedTask;
    }

    // A Windows junction (no privilege needed) or a Unix symbolic link; false when neither can be made here.
    private static bool CreateDirectoryLink(string link, string target)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(link, target);
                return true;
            }
            var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
            var made = CheckpointFixtureProcess.Run(start, 30_000);
            return made.Exit == 0 && Directory.Exists(link);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private sealed class ThrowingIo : ForwardingNativeIo
    {
        public override bool DirectoryExists(string path) => throw new InvalidOperationException("injected");
        public override bool ReadsRealFileSystem => true;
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

    // The same child SafeDelete's git path starts (CheckpointDelete.LsFiles): hardened, at the checkout,
    // `ls-files -z -- <full>`, with --icase-pathspecs on Windows unless icase is false (plain git).
    private static bool GitLists(string repo, string full, bool? icase = null, params (string Name, string Value)[] environment)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repo };
        string[] query = icase ?? OperatingSystem.IsWindows()
            ? ["-C", repo, "--icase-pathspecs", "ls-files", "-z", "--", full]
            : ["-C", repo, "ls-files", "-z", "--", full];
        if (icase is null) new CheckpointDelete(Native()).LsFiles(repo).Append(full).ShouldBe(query, "SafeDelete's own query");
        foreach (var argument in query) start.ArgumentList.Add(argument);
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
