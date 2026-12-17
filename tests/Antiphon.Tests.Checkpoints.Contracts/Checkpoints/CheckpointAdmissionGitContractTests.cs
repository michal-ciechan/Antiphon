using System.Net;
using System.Reflection;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Real-git contract half of CheckpointAdmissionContractTests (group-110 round 16): the hardened git child, the
// filter/textconv driver lookup and its lifetimes, and repository discovery from the files, each checked against a
// real git on repositories the test owns. It runs in the checkpoint contracts suite, selected when the git adapter
// (CheckpointProcessRunner, tools/Antiphon.Checkpoints.GitOperations) changes, and in rc Full.
[Category("Unit")]
[ParallelLimiter<CheckpointGitSpawnLimit>]
public sealed class CheckpointAdmissionGitContractTests : CheckpointTestBase
{
    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public void Direct_ledger_refuses_a_nested_repository_and_keeps_its_staged_file(bool preview, bool separateGitDir)
    {
        var root = TempDir();
        CheckpointFixtureProcess.Git(root, "init", "-q");
        var context = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner());
        var write = new CheckpointWrite(context);
        var ledger = new CheckpointOutputLedger(context);
        var output = Path.Combine(root, "bin-owned");
        write.CreateFreshDirectory(output, write.Under(root)).ShouldBeNull();
        var nested = Directory.CreateDirectory(Path.Combine(output, "child", "repo")).FullName;
        if (separateGitDir)
            CheckpointFixtureProcess.Git(nested, "init", "-q", "--separate-git-dir", Path.Combine(root, "admin"));
        else
            CheckpointFixtureProcess.Git(nested, "init", "-q");
        var kept = Path.Combine(nested, "kept.txt");
        File.WriteAllText(kept, "keep");
        CheckpointFixtureProcess.Git(nested, "add", "--", "kept.txt");
        CheckpointFixtureProcess.Git(root, "ls-files", "--", "bin-owned").ShouldBeEmpty();
        ledger.Seal(output, CheckpointFixtures.AfterFileClock(kept)).ShouldBeNull();
        write.MatchesCreation(kept).ShouldBeTrue();

        var refusal = preview ? ledger.Check(output) : ledger.Remove(output);

        refusal.ShouldBe("nested_repository");
        File.ReadAllText(kept).ShouldBe("keep");
        var metadata = Path.Combine(nested, ".git");
        (separateGitDir ? File.Exists(metadata) : Directory.Exists(metadata)).ShouldBeTrue();
        CheckpointFixtureProcess.Git(nested, "show", ":kept.txt").ShouldBe("keep");
    }

    [Test]
    [Timeout(60_000)]
    public void C1616_cleanup_does_not_spawn_driver_discovery_for_index_queries(CancellationToken cancellationToken)
    {
        var root = TempDir();
        CheckpointFixtureProcess.Git(root, "init", "-q");
        CheckpointFixtureProcess.Git(root, "config", "filter.c1616.clean", "c1616-driver-must-not-run");
        CheckpointFixtureProcess.Git(root, "config", "diff.c1616.textconv", "c1616-driver-must-not-run");
        var starts = new List<string[]>();
        var hardened = true;
        var runner = new CheckpointNativeGitRunner((start, timeout, git) =>
            CheckpointProcessRunner.RunObserved(start, timeout, git, child =>
            {
                var arguments = child.ArgumentList.ToArray();
                starts.Add(arguments);
                hardened &= arguments.Contains("core.fsmonitor=false")
                    && arguments.Contains("diff.external=")
                    && arguments.Any(arg => arg.StartsWith("core.hooksPath=", StringComparison.Ordinal))
                    && child.Environment["GIT_OPTIONAL_LOCKS"] == "0"
                    && child.Environment["GIT_CONFIG_NOSYSTEM"] == "1";
            }, cancellationToken));
        var context = new CheckpointCleanupContext(new CheckpointNativeIo(), runner);
        var write = new CheckpointWrite(context);
        var ledger = new CheckpointOutputLedger(context);
        var output = Path.Combine(root, "bin-c1616");
        write.CreateFreshDirectory(output, write.Under(root)).ShouldBeNull();
        for (var i = 0; i < 8; i++)
            write.Text(Path.Combine(output, "payload-" + i), "owned", write.Under(output)).ShouldBeNull();
        ledger.Seal(output).ShouldBeNull();
        starts.Clear();
        ledger.Remove(output).ShouldBeNull();
        Directory.Exists(output).ShouldBeFalse();
        var queries = starts.Count(args => args.Contains("ls-files"));
        var discoveries = starts.Count(args => args.Contains("--get-regexp"));
        var total = starts.Count;
        Console.WriteLine($"C1616 cleanup payloads=8 indexQueries={queries} driverDiscoveryProcesses={discoveries} totalProcesses={total}");
        // One tracked-path query per removal (group-110 round 36, owner decision 2026-12-17): the root's, which covers
        // every entry under it; the per-entry preflights keep their link and containment checks without a query.
        queries.ShouldBe(1, "one tracked-path query per removal");
        hardened.ShouldBeTrue("all index queries retain Git hardening");

        // A later index update must still veto removal; there is no cached Git verdict.
        var tracked = Path.Combine(root, "bin-c1616-tracked");
        write.CreateFreshDirectory(tracked, write.Under(root)).ShouldBeNull();
        var keep = Path.Combine(tracked, "keep.txt");
        write.Text(keep, "keep", write.Under(tracked)).ShouldBeNull();
        ledger.Seal(tracked).ShouldBeNull();
        ledger.Check(tracked).ShouldBeNull();
        CheckpointFixtureProcess.Git(root, "add", "--", keep);
        ledger.Remove(tracked).ShouldBe("tracked");
        File.ReadAllText(keep).ShouldBe("keep");

        var changed = Path.Combine(root, "bin-c1616-changed");
        write.CreateFreshDirectory(changed, write.Under(root)).ShouldBeNull();
        var tampered = Path.Combine(changed, "keep.txt");
        write.Text(tampered, "owned", write.Under(changed)).ShouldBeNull();
        ledger.Seal(changed).ShouldBeNull();
        File.WriteAllText(tampered, "changed");
        ledger.Remove(changed).ShouldContain("output-ledger-mismatch");
        File.ReadAllText(tampered).ShouldBe("changed");
        discoveries.ShouldBe(0, "an index-only query cannot invoke named filter/textconv drivers");
        total.ShouldBe(queries, "one hardened child per index query");

        // Unrecognized option shapes still take the original driver-discovery path.
        starts.Clear();
        var optioned = runner.Run(new("git", root,
            ["-C", root, "ls-files", "--stage", "-z", "--", keep], 10_000));
        optioned.Exit.ShouldBe(0);
        optioned.Stdout.ShouldContain("keep.txt");
        starts.Count(args => args.Contains("--get-regexp")).ShouldBe(1);
        starts.Count.ShouldBe(2);
    }

    [Test]
    [Timeout(60_000)]
    public void Driver_settings_answer_is_reused_only_within_its_lifetime(CancellationToken cancellationToken)
    {
        var root = TempDir();
        CheckpointFixtureProcess.Git(root, "init", "-q");
        CheckpointFixtureProcess.Git(root, "config", "filter.cache.clean", "cache-driver-must-not-run");
        var starts = new List<string[]>();
        CheckpointProcessRunner.Result Status(int lifetime)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = root };
            foreach (var argument in new[] { "-C", root, "status", "--porcelain" }) start.ArgumentList.Add(argument);
            return CheckpointProcessRunner.RunObserved(start, 30_000, true,
                child => starts.Add(child.ArgumentList.ToArray()), lifetime, cancellationToken);
        }

        // Default (0): every call asks git again.
        Status(0).Exit.ShouldBe(0);
        Status(0).Exit.ShouldBe(0);
        starts.Count(args => args.Contains("--get-regexp")).ShouldBe(2);

        // Within a lifetime the answer is reused, and the driver is still disabled on the reused call.
        starts.Clear();
        Status(60_000).Exit.ShouldBe(0);
        Status(60_000).Exit.ShouldBe(0);
        starts.Count(args => args.Contains("--get-regexp")).ShouldBe(1);
        starts.Count(args => args.Contains("status") && args.Contains("filter.cache.clean=")).ShouldBe(2);

        // A different directory is a different answer.
        starts.Clear();
        var other = TempDir();
        CheckpointFixtureProcess.Git(other, "init", "-q");
        CheckpointFixtureProcess.Git(other, "config", "filter.other.clean", "other-driver-must-not-run");
        var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = other };
        foreach (var argument in new[] { "-C", other, "status", "--porcelain" }) start.ArgumentList.Add(argument);
        CheckpointProcessRunner.RunObserved(start, 30_000, true,
            child => starts.Add(child.ArgumentList.ToArray()), 60_000, cancellationToken).Exit.ShouldBe(0);
        starts.Count(args => args.Contains("--get-regexp")).ShouldBe(1);
    }

    [Test]
    [Timeout(60_000)]
    public void Repository_found_from_its_files_names_what_rev_parse_names(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A temp path through a link is declined by design (git climbs the real path): nothing to compare there.
        for (var up = new DirectoryInfo(TempDir()); up != null; up = up.Parent)
            if ((up.Attributes & FileAttributes.ReparsePoint) != 0)
                Skip.Test("the temp directory's path holds a link");
        // The same directory, whatever its spelling (git prints the long, real path; a short 8.3 name or another
        // spelling of the same folder still agrees): a marker written through one is seen through the other.
        static void SameDirectory(string mine, string git, string label)
        {
            var marker = ".same-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(mine, marker), "");
            try { File.Exists(Path.Combine(git, marker)).ShouldBeTrue(label + ": " + mine + " vs " + git); }
            finally { File.Delete(Path.Combine(mine, marker)); }
        }
        void Agrees(string directory, string label)
        {
            var found = CheckpointProcessRunner.FindRepository(directory);
            found.ShouldNotBeNull(label);
            var lines = CheckpointFixtureProcess.Git(directory, "rev-parse", "--show-toplevel", "--absolute-git-dir")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            SameDirectory(found[0], lines[0], label + " top level");
            SameDirectory(found[1], lines[1], label + " git dir");
        }

        var root = Directory.CreateDirectory(Path.Combine(TempDir(), "repo")).FullName;
        CheckpointFixtureProcess.Git(root, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(root, "a.txt"), "a\n");
        CheckpointFixtureProcess.Git(root, "add", "a.txt");
        CheckpointFixtureProcess.Git(root, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "seed");
        Agrees(root, "checkout root");
        var sub = Directory.CreateDirectory(Path.Combine(root, "sub", "deeper")).FullName;
        if (OperatingSystem.IsWindows()) Agrees(sub, "subdirectory");
        else CheckpointProcessRunner.FindRepository(sub).ShouldBeNull("off Windows git stops at filesystem boundaries the files cannot show");

        // A linked worktree: a .git file naming its git dir under the main repository's worktrees/.
        var linked = Path.Combine(TempDir(), "linked");
        CheckpointFixtureProcess.Git(root, "worktree", "add", "-q", linked);
        Agrees(linked, "linked worktree");

        // What the files cannot settle as git does is git's to answer.
        CheckpointProcessRunner.FindRepository(Path.Combine(root, ".git")).ShouldBeNull("a git dir has no top level");
        CheckpointProcessRunner.FindRepository(Path.Combine(sub, "..")).ShouldBeNull("a .. segment");
        CheckpointProcessRunner.FindRepository(TempDir()).ShouldBeNull("no repository");
        var bare = Directory.CreateDirectory(Path.Combine(TempDir(), "bare.git")).FullName;
        CheckpointFixtureProcess.Git(bare, "init", "-q", "--bare");
        CheckpointProcessRunner.FindRepository(bare).ShouldBeNull("a bare repository");
        var gitConfig = Path.Combine(root, ".git", "config");
        var beforeWorktree = File.ReadAllText(gitConfig);
        CheckpointFixtureProcess.Git(root, "config", "core.worktree", sub);
        try { CheckpointProcessRunner.FindRepository(root).ShouldBeNull("core.worktree moves the top level"); }
        finally { File.WriteAllText(gitConfig, beforeWorktree); }
        Agrees(root, "after core.worktree is unset");

        // A bare setting in any form git reads as true (valueless, on its section header's line): no work tree.
        var config = Path.Combine(root, ".git", "config");
        var original = File.ReadAllText(config);
        foreach (var (extra, label) in new[] { ("[core]\n\tbare\n", "a valueless bare line"), ("[core] bare = true\n", "bare on the header line") })
        {
            try
            {
                File.WriteAllText(config, original + extra);
                CheckpointProcessRunner.FindRepository(root).ShouldBeNull(label);
            }
            finally { File.WriteAllText(config, original); }
        }
        Agrees(root, "after the bare lines are gone");

        // A .git file git's read_gitfile would reject ("gitdir:" with no space) is git's to report.
        var odd = Directory.CreateDirectory(Path.Combine(TempDir(), "odd")).FullName;
        File.WriteAllText(Path.Combine(odd, ".git"), "gitdir:" + Path.Combine(root, ".git") + "\n");
        CheckpointProcessRunner.FindRepository(odd).ShouldBeNull("gitdir: without its space");
    }

    [Test]
    [Timeout(60_000)]
    public void Driver_lookup_answers_a_driverless_config_from_its_files(CancellationToken cancellationToken)
    {
        var root = TempDir();
        CheckpointFixtureProcess.Git(root, "init", "-q");
        var sub = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
        var starts = new List<string[]>();
        int Lookups(string directory, string[]? leading = null, string executable = "git")
        {
            starts.Clear();
            var start = new System.Diagnostics.ProcessStartInfo(executable) { WorkingDirectory = directory };
            foreach (var argument in (leading ?? []).Concat(["status", "--porcelain"])) start.ArgumentList.Add(argument);
            CheckpointProcessRunner.RunObserved(start, 30_000, true,
                child => starts.Add(child.ArgumentList.ToArray()), 0, cancellationToken).Exit.ShouldBe(0);
            return starts.Count(args => args.Contains("--get-regexp"));
        }

        // Hardened git reads only the repository's own config: with no driver word in it, git would print nothing.
        Lookups(root).ShouldBe(0, "a driverless config is read from its file");
        starts.Count.ShouldBe(1, "only the read itself starts");
        Lookups(sub).ShouldBe(0, "found from a subdirectory too");
        Lookups(sub, ["-C", root]).ShouldBe(0, "a plain -C into a driverless repository");

        // What the files cannot settle the way git would is git's to answer.
        var gitPath = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(directory => Path.Combine(directory, OperatingSystem.IsWindows() ? "git.exe" : "git"))
            .First(File.Exists);
        Lookups(root, executable: gitPath).ShouldBe(1, "a path to an executable is not plain git");
        Lookups(sub, ["--no-pager"]).ShouldBe(1, "another global option before the subcommand");
        Lookups(sub, ["-C", ".."]).ShouldBe(1, "a .. segment, which git resolves after links");
        var callerDrivers = Path.Combine(TempDir(), "caller.gitconfig");
        File.WriteAllText(callerDrivers, "[filter \"cli\"]\n\tclean = cli-driver-must-not-run\n");
        Lookups(root, ["-c", "include.path=" + callerDrivers]).ShouldBe(1, "a caller's -c include");
        var read = starts.Single(args => args.Contains("status"));
        Array.IndexOf(read, "filter.cli.clean=").ShouldBeGreaterThan(Array.IndexOf(read, "include.path=" + callerDrivers),
            "the disabling pair comes after the caller's include, so the include cannot switch the driver back on");
        var junk = Directory.CreateDirectory(Path.Combine(sub, "junk", ".git")).FullName;
        Directory.CreateDirectory(Path.Combine(junk, "objects"));
        Directory.CreateDirectory(Path.Combine(junk, "refs"));
        File.WriteAllText(Path.Combine(junk, "HEAD"), "not a head\n");
        File.WriteAllText(Path.Combine(junk, "config"), "[core]\n\tbare = false\n");
        Lookups(Path.Combine(sub, "junk")).ShouldBe(1, "a .git with an invalid HEAD, which git skips");
        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(TempDir(), "linked");
            Directory.CreateSymbolicLink(link, root);
            // The fixture teardown refuses a temp root holding a link, so the link goes before it runs.
            try { Lookups(link).ShouldBe(1, "a link on the path, which git climbs by its real path"); }
            finally { Directory.Delete(link); }
        }

        // Any mention of a driver word or an include asks git, even where git would still find no driver.
        CheckpointFixtureProcess.Git(root, "config", "remote.origin.url", "https://example.invalid/diff-tools.git");
        Lookups(root).ShouldBe(1, "a URL naming diff is a doubt git settles");
        CheckpointFixtureProcess.Git(root, "config", "--unset", "remote.origin.url");
        Lookups(root).ShouldBe(0);
        var included = Path.Combine(TempDir(), "drivers.gitconfig");
        File.WriteAllText(included, "[filter \"inc\"]\n\tclean = included-driver-must-not-run\n");
        CheckpointFixtureProcess.Git(root, "config", "include.path", included);
        Lookups(root).ShouldBe(1, "an include can name drivers the file does not show");
        starts.Count(args => args.Contains("status") && args.Contains("filter.inc.clean=")).ShouldBe(1,
            "git's answer disables the included driver");

        // A stub .git git would skip (no HEAD, objects or refs) is not taken as the repository: git decides.
        var clean = TempDir();
        CheckpointFixtureProcess.Git(clean, "init", "-q");
        var stub = Directory.CreateDirectory(Path.Combine(clean, "stub", ".git")).FullName;
        File.WriteAllText(Path.Combine(stub, "config"), "[core]\n\tbare = false\n");
        Lookups(Path.Combine(clean, "stub")).ShouldBe(1, "a stub .git leaves the answer to git");

        // The lookup reads the repository the read names with -C, not the working directory's.
        starts.Clear();
        var target = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = clean };
        foreach (var argument in new[] { "-C", root, "status", "--porcelain" }) target.ArgumentList.Add(argument);
        CheckpointProcessRunner.RunObserved(target, 30_000, true,
            child => starts.Add(child.ArgumentList.ToArray()), 0, cancellationToken).Exit.ShouldBe(0);
        starts.Count(args => args.Contains("--get-regexp")).ShouldBe(1, "-C names a repository with an include");
        starts.Count(args => args.Contains("status") && args.Contains("filter.inc.clean=")).ShouldBe(1,
            "the -C repository's driver is disabled even from a driverless working directory");
    }

    [Test]
    [Timeout(60_000)]
    public void Driver_settings_scope_asks_once_per_snapshot_and_again_in_the_next(CancellationToken cancellationToken)
    {
        var root = TempDir();
        CheckpointFixtureProcess.Git(root, "init", "-q");
        CheckpointFixtureProcess.Git(root, "config", "filter.scope.clean", "scope-driver-must-not-run");
        var starts = new List<string[]>();
        void Status()
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = root };
            foreach (var argument in new[] { "-C", root, "status", "--porcelain" }) start.ArgumentList.Add(argument);
            CheckpointProcessRunner.RunObserved(start, 30_000, true,
                child => starts.Add(child.ArgumentList.ToArray()), 0, cancellationToken).Exit.ShouldBe(0);
        }
        int Lookups() => starts.Count(args => args.Contains("--get-regexp"));

        // One snapshot: the answer is reused, and the driver is still disabled on every read.
        using (CheckpointProcessRunner.DriverSettingsScope()) { Status(); Status(); Status(); }
        Lookups().ShouldBe(1);
        starts.Count(args => args.Contains("status") && args.Contains("filter.scope.clean=")).ShouldBe(3);

        // The next snapshot (after a build that may have changed config) asks again and sees the change.
        starts.Clear();
        CheckpointFixtureProcess.Git(root, "config", "diff.scope.textconv", "scope-textconv-must-not-run");
        using (CheckpointProcessRunner.DriverSettingsScope()) { Status(); Status(); }
        Lookups().ShouldBe(1);
        starts.Count(args => args.Contains("status") && args.Contains("diff.scope.textconv=")).ShouldBe(2);

        // A scope opened inside an active one joins it: one lookup, and closing the inner one keeps the outer.
        starts.Clear();
        using (CheckpointProcessRunner.DriverSettingsScope())
        {
            Status();
            using (CheckpointProcessRunner.DriverSettingsScope()) Status();
            Status();
        }
        Lookups().ShouldBe(1);

        // The same checkout spelled with the other separator is the same answer.
        starts.Clear();
        using (CheckpointProcessRunner.DriverSettingsScope())
        {
            Status();
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = root.Replace('\\', '/') + "/" };
            foreach (var argument in new[] { "-C", root, "status", "--porcelain" }) start.ArgumentList.Add(argument);
            CheckpointProcessRunner.RunObserved(start, 30_000, true,
                child => starts.Add(child.ArgumentList.ToArray()), 0, cancellationToken).Exit.ShouldBe(0);
        }
        Lookups().ShouldBe(1);

        // Outside any scope every read asks again (the default).
        starts.Clear();
        Status(); Status();
        Lookups().ShouldBe(2);
    }
}
