using System.Diagnostics;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class EvidenceFolderTests : CheckpointTestBase
{
    [Test]
    public void tool_copy_removal_retries_while_a_file_is_still_held_open()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Native file-sharing retry proof requires Windows.");
            return;
        }

        var dir = TempDir();
        CheckpointFixtures.MarkRun(dir, alive: false);
        var tool = Path.Combine(dir, "tool");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(tool, SafeWrite.Under(dir)));
        var locked = Path.Combine(tool, "YamlDotNet.dll");
        SafeWrite.Require(SafeWrite.Text(locked, "x", SafeWrite.Under(tool)));
        SafeWrite.Require(OwnedOutputLedger.Seal(tool));
        using var stream = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var attempts = 0;
        var receipt = new ToolCopyCleanup(beforeDelete: _ =>
        {
            attempts++;
            Console.WriteLine($"held-file run={dir} attempt={attempts} elapsedMs={clock.Elapsed.TotalMilliseconds:F1}");
            // The first native delete must encounter the held handle. Its retry
            // enters this callback again, so release needs no background worker.
            if (attempts == 2) stream.Dispose();
        }).Remove(dir);
        Console.WriteLine($"held-file outcome={receipt.Outcome} attempts={attempts} elapsedMs={clock.Elapsed.TotalMilliseconds:F1}");
        Console.WriteLine(receipt);
        receipt.Outcome.ShouldBe("Removed", "held-file-removed: the native sharing failure must be retried");
        attempts.ShouldBe(2, "held-file-two-attempts: removal must follow exactly one native sharing failure");
        Directory.Exists(tool).ShouldBeFalse("held-file-tool-absent: the removal receipt must match the filesystem");
    }

    [Test]
    public void red_run_writes_failures_with_message_stack_stdout_and_commands()
    {
        var dir = TempDir();
        Directory.CreateDirectory(Path.Combine(dir, "rows", "CP-2"));
        Directory.CreateDirectory(Path.Combine(dir, "tool"));
        File.WriteAllText(Path.Combine(dir, "tool", "Antiphon.Checkpoints.dll"), "x");
        var model = Model(dir, exit: 1);
        EvidenceFolder.Write(dir, model, removeToolCopy: false);
        var text = File.ReadAllText(Path.Combine(dir, "failures.md"));
        text.ShouldContain("Expected 1 but was 2");
        text.ShouldContain("Sample.cs:line 4");
        text.ShouldContain("stdout line");
        text.ShouldContain("INHERITED");
        text.ShouldContain("dotnet run --project tools/Antiphon.Checkpoints -- row");
        text.ShouldContain("--treenode-filter");
        text.ShouldContain("--property:OutputPath=bin-a/");
        text.ShouldContain("--project tests/Antiphon.Tests");
        text.ShouldNotContain("--project bin-a");
        var rowFailures = File.ReadAllText(Path.Combine(dir, "rows", "CP-2", "failures.md"));
        rowFailures.ShouldContain("Expected 1 but was 2");
        File.Exists(Path.Combine(dir, "rows", "CP-2", "rerun.txt")).ShouldBeTrue();
        Directory.Exists(Path.Combine(dir, "tool")).ShouldBeTrue();
    }

    [Test]
    [ParallelLimiter<CheckpointToolSpawnLimit>]
    public void generated_replay_preserves_native_property_arguments()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip.Test("Native Linux shell argument witness.");
            return;
        }

        var dir = TempDir();
        var recorder = Path.Combine(dir, "dotnet");
        File.WriteAllText(recorder, "#!/bin/sh\nprintf '%s\\0' \"$@\"\n");
        File.SetUnixFileMode(recorder, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        const string label = "O'Brien's \"quoted value\" with $HOME and `ticks`";
        var model = Model(dir, exit: 1);
        EvidenceFolder.Write(dir, model, removeToolCopy: false,
            replayProperties: new Dictionary<string, string> { ["Label"] = label, ["UseAppHost"] = "false" },
            warmBuilds: new HashSet<string> { "bin-a" });
        var lines = File.ReadAllLines(Path.Combine(dir, "rows", "CP-2", "rerun.txt"));
        foreach (var (shell, heading, shellArgs) in new[]
        {
            ("/bin/sh", "# POSIX sh", new[] { "-c" }),
            ("pwsh", "# PowerShell 7.3+", new[] { "-NoProfile", "-NonInteractive", "-Command" }),
        })
        {
            var headingIndex = Array.IndexOf(lines, heading);
            // The original single command has no shell label, so exercise it as well.
            var command = lines[headingIndex + 1];
            var start = new ProcessStartInfo(shell) { WorkingDirectory = dir };
            start.Environment["PATH"] = dir + Path.PathSeparator + start.Environment["PATH"];
            foreach (var arg in shellArgs)
                start.ArgumentList.Add(arg);
            start.ArgumentList.Add(command);
            var result = CheckpointFixtureProcess.Run(start, 15_000);
            result.Exit.ShouldBe(0, result.Stderr);
            result.Stdout.Split('\0').ShouldBe(new[]
            {
                "run", "--project", "tools/Antiphon.Checkpoints", "--", "row", "--name", "CP-2",
                "--project", "tests/Antiphon.Tests", "--output-path", "bin-a/", "--filter", "/*/*/Sample/alpha",
                "--no-build", "--msbuild-property", "Label=" + label, "--msbuild-property", "UseAppHost=false", "",
            }, $"{shell} must pass each producing property as a single literal native argument");
        }
        lines.ShouldContain("# POSIX sh");
        lines.ShouldContain("# PowerShell 7.3+");
    }

    [Test]
    public void rerun_text_is_reset_for_each_row()
    {
        var dir = TempDir();
        var model = Model(dir, exit: 1);
        model.Rows.Add(new ReportRow
        {
            Id = "CP-3",
            Build = "bin-a",
            Failures = [new ReportFailure { Name = "Antiphon.Tests.Other.beta", Message = "other" }],
        });
        EvidenceFolder.Write(dir, model, removeToolCopy: false);
        var first = File.ReadAllText(Path.Combine(dir, "rows", "CP-2", "rerun.txt"));
        var second = File.ReadAllText(Path.Combine(dir, "rows", "CP-3", "rerun.txt"));
        first.ShouldContain("CP-2");
        first.ShouldNotContain("CP-3");
        second.ShouldContain("CP-3");
        second.ShouldNotContain("--name CP-2");
        File.Exists(Path.Combine(dir, "rows", "CP-3", "failures.md")).ShouldBeTrue();
    }

    [Test]
    public void green_run_leaves_the_executor_image()
    {
        var dir = TempDir();
        var tool = Path.Combine(dir, "tool");
        Directory.CreateDirectory(tool);
        File.WriteAllText(Path.Combine(tool, "Antiphon.Checkpoints.dll"), "x");
        var model = Model(dir, exit: 0);
        model.Rows[0].Failures.Clear();
        EvidenceFolder.Write(dir, model, removeToolCopy: true, imageDirectory: tool);
        Directory.Exists(tool).ShouldBeTrue();
        File.Exists(Path.Combine(tool, "Antiphon.Checkpoints.dll")).ShouldBeTrue();
    }

    [Test]
    public void non_image_remove_drops_the_tool_copy()
    {
        var dir = TempDir();
        CheckpointFixtures.MarkRun(dir, alive: false);
        var tool = Path.Combine(dir, "tool");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(tool, SafeWrite.Under(dir)));
        SafeWrite.Require(SafeWrite.Text(Path.Combine(tool, "Antiphon.Checkpoints.dll"), "x", SafeWrite.Under(tool)));
        SafeWrite.Require(OwnedOutputLedger.Seal(tool));
        var model = Model(dir, exit: 0);
        model.Rows[0].Failures.Clear();
        EvidenceFolder.Write(dir, model, removeToolCopy: true);
        File.Exists(Path.Combine(dir, "failures.md")).ShouldBeFalse();
        Directory.Exists(Path.Combine(dir, "tool")).ShouldBeFalse();
    }

    [Test]
    public void host_and_git_snapshots_present()
    {
        var dir = TempDir();
        var host = HostSnapshot.Capture("http://127.0.0.1:9/build-slots");
        var git = GitSnapshot.Capture(CheckpointFixtures.RepoRoot);
        File.WriteAllText(Path.Combine(dir, "host.txt"), host);
        File.WriteAllText(Path.Combine(dir, "git.txt"), git);
        host.ShouldContain("cores=");
        host.ShouldContain("memAvailableMb=");
        git.ShouldContain("HEAD=");
        git.ShouldContain("branch=");
    }

    // Round 8a: `dotnet --version` is probed once per set of inputs that can change it; a failed probe is retried.
    [Test]
    public void dotnet_version_is_probed_once_per_key_and_failures_are_not_kept()
    {
        var key = "test-key-" + Guid.NewGuid().ToString("N");
        var probes = 0;
        HostSnapshot.CachedDotnetVersion(key, () => { probes++; return "unknown"; }).ShouldBe("unknown");
        HostSnapshot.CachedDotnetVersion(key, () => { probes++; return "9.0.100"; }).ShouldBe("9.0.100");
        HostSnapshot.CachedDotnetVersion(key, () => { probes++; return "9.0.200"; }).ShouldBe("9.0.100");
        probes.ShouldBe(2);
        HostSnapshot.CachedDotnetVersion(key + "-other", () => { probes++; return "9.0.200"; }).ShouldBe("9.0.200");
        probes.ShouldBe(3);
    }

    [Test]
    public void dotnet_version_key_follows_global_json_path_and_dotnet_variables()
    {
        var root = TempDir();
        var inner = Directory.CreateDirectory(Path.Combine(root, "a", "b")).FullName;
        var env = new System.Collections.Hashtable { ["PATH"] = @"C:\one", ["DOTNET_ROOT"] = @"C:\dotnet", ["OTHER"] = "x" };
        var plain = HostSnapshot.DotnetVersionKey(inner, env);
        HostSnapshot.DotnetVersionKey(inner, env).ShouldBe(plain);
        HostSnapshot.DotnetVersionKey(inner, new System.Collections.Hashtable(env) { ["OTHER"] = "y" }).ShouldBe(plain);
        HostSnapshot.DotnetVersionKey(inner, new System.Collections.Hashtable(env) { ["DOTNET_ROOT"] = @"C:\other" }).ShouldNotBe(plain);
        HostSnapshot.DotnetVersionKey(inner, new System.Collections.Hashtable(env) { ["PATH"] = @"C:\two" }).ShouldNotBe(plain);
        HostSnapshot.DotnetVersionKey(Path.Combine(root, "a"), env).ShouldNotBe(plain);

        var global = Path.Combine(root, "a", "global.json");
        File.WriteAllText(global, "{ \"sdk\": { \"version\": \"9.0.100\" } }");
        var pinned = HostSnapshot.DotnetVersionKey(inner, env);
        pinned.ShouldNotBe(plain);
        pinned.ShouldContain(global);
        File.WriteAllText(global, "{ \"sdk\": { \"version\": \"9.0.100\", \"rollForward\": \"latestFeature\" } }");
        HostSnapshot.DotnetVersionKey(inner, env).ShouldNotBe(pinned, "an edited global.json is a new key");
    }

    [Test]
    public void git_snapshot_read_in_process_agrees_with_git()
    {
        var root = Directory.CreateDirectory(Path.Combine(TempDir(), "repo")).FullName;
        CheckpointFixtureProcess.Git(root, "init", "-q", "-b", "snap");
        File.WriteAllText(Path.Combine(root, "tracked.txt"), "one\n");
        CheckpointFixtureProcess.Git(root, "add", "tracked.txt");
        CheckpointFixtureProcess.Git(root, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "first subject");
        File.WriteAllText(Path.Combine(root, "tracked.txt"), "two\n");
        File.WriteAllText(Path.Combine(root, "loose.txt"), "new\n");
        var head = CheckpointFixtureProcess.Git(root, "rev-parse", "HEAD").Trim();

        // Where libgit2 loads (ANTIPHON_GIT_INPROCESS not off), this checkout is read in process.
        var inProcess = ToolLibGit2.Available;
        if (inProcess) GitSnapshot.CaptureInProcess(root).ShouldNotBeNull("this checkout is read in process");
        var text = GitSnapshot.Capture(root);
        text.ShouldContain("HEAD=" + head);
        text.ShouldContain("branch=snap");
        text.ShouldContain(" M tracked.txt");
        text.ShouldContain("?? loose.txt");
        text.ShouldContain(head[..7] + " first subject");
        GitSnapshot.Head(root).ShouldBe(head);
        GitSnapshot.Branch(root).ShouldBe(CheckpointFixtureProcess.Git(root, "rev-parse", "--abbrev-ref", "HEAD").Trim());

        // A branch name a tag also carries: git prints heads/<name>, and so does the snapshot (git answers it).
        CheckpointFixtureProcess.Git(root, "tag", "snap");
        GitSnapshot.Branch(root).ShouldBe(CheckpointFixtureProcess.Git(root, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        GitSnapshot.Capture(root).ShouldContain("branch=" + CheckpointFixtureProcess.Git(root, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        CheckpointFixtureProcess.Git(root, "tag", "-d", "snap");
        // A file of the branch's name in the git dir (as ORIG_HEAD is): git prints heads/<name> too.
        File.WriteAllText(Path.Combine(root, ".git", "snap"), head + "\n");
        GitSnapshot.Branch(root).ShouldBe(CheckpointFixtureProcess.Git(root, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        File.Delete(Path.Combine(root, ".git", "snap"));
        GitSnapshot.Branch(root).ShouldBe("snap");

        // Detached: git prints HEAD for the branch.
        CheckpointFixtureProcess.Git(root, "checkout", "-q", "--detach");
        GitSnapshot.Branch(root).ShouldBe("HEAD");
        GitSnapshot.Branch(root).ShouldBe(CheckpointFixtureProcess.Git(root, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        GitSnapshot.Capture(root).ShouldContain("branch=HEAD");
        if (inProcess) GitSnapshot.CaptureInProcess(root).ShouldNotBeNull("a detached checkout is read in process too");
    }

    // Round 8a: a folder with no repository anywhere above it gets the snapshot git's exit-128 answers would write,
    // without starting git. The text is pinned against the git children themselves.
    [Test]
    public void git_snapshot_without_a_repository_writes_the_text_git_would()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TempDir(), "plain")).FullName;
        if (!GitSnapshot.NoRepository(dir))
        {
            Skip.Test("The temp folder sits inside a repository or under a git variable here; git answers it.");
            return;
        }

        foreach (var trackedOnly in new[] { false, true })
        {
            var spawned = GitSnapshot.CaptureWithGit(dir, trackedOnly, args => GitSnapshot.Run(dir, args));
            var nl = Environment.NewLine;
            spawned.ShouldBe("HEAD=git-failed 128" + nl + "branch=git-failed 128" + nl + "status:" + nl + "git-failed 128" + nl
                + "log:" + nl + "git-failed 128" + nl);
            GitSnapshot.Capture(dir, trackedOnly).ShouldBe(spawned);
        }

        GitSnapshot.Run(dir, "rev-parse", "HEAD").ShouldBe(GitSnapshot.NotARepositoryResult);
        GitSnapshot.Head(dir).ShouldBe(GitSnapshot.NotARepositoryResult);
        GitSnapshot.Run(dir, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe(GitSnapshot.NotARepositoryResult);
        GitSnapshot.Branch(dir).ShouldBe(GitSnapshot.NotARepositoryResult);
    }

    [Test]
    public void git_snapshot_no_repository_check_leaves_anything_uncertain_to_git()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TempDir(), "outer", "inner")).FullName;
        var path = Environment.GetEnvironmentVariable("PATH");
        Func<string, string?> plain = name => name == "PATH" ? path : null;
        if (!GitSnapshot.NoRepository(dir, plain))
        {
            Skip.Test("The temp folder sits inside a repository here; git answers it.");
            return;
        }

        foreach (var name in GitSnapshot.RepositoryRedirectVariables)
            GitSnapshot.NoRepository(dir, n => n == name ? "x" : plain(n)).ShouldBeFalse(name);
        GitSnapshot.NoRepository(dir, _ => null).ShouldBeFalse("no git on PATH: Run reports the start failure");
        GitSnapshot.NoRepository(Path.Combine(dir, "missing"), plain).ShouldBeFalse("a missing folder: Run reports it");
        GitSnapshot.NoRepository(" ", plain).ShouldBeFalse();

        var outer = Path.GetDirectoryName(dir)!;
        File.WriteAllText(Path.Combine(outer, ".git"), "gitdir: elsewhere\n");
        GitSnapshot.NoRepository(dir, plain).ShouldBeFalse("a .git file in a parent");
        File.Delete(Path.Combine(outer, ".git"));
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        GitSnapshot.NoRepository(dir, plain).ShouldBeFalse("a .git folder in the folder itself");
        Directory.Delete(Path.Combine(dir, ".git"));
        File.WriteAllText(Path.Combine(outer, "HEAD"), "ref: refs/heads/main\n");
        GitSnapshot.NoRepository(dir, plain).ShouldBeFalse("a parent that may be a bare repository");
        File.Delete(Path.Combine(outer, "HEAD"));
        GitSnapshot.NoRepository(dir, plain).ShouldBeTrue();
    }

    private static ReportModel Model(string dir, int exit) => new()
    {
        RunId = "r",
        ExitCode = exit,
        Evidence = Path.Combine(dir, "report.md"),
        Builds = [new ReportBuild { Id = "bin-a", Project = "tests/Antiphon.Tests" }],
        Rows =
        [
            new ReportRow
            {
                Id = "CP-2",
                Build = "bin-a",
                Filter = "/*/*/Sample/*",
                Failures =
                [
                    new ReportFailure
                    {
                        Name = "Antiphon.Tests.Sample.alpha",
                        Message = "Expected 1 but was 2",
                        StackTrace = "at Sample.cs:line 4",
                        StdOut = "stdout line",
                        Baseline = "INHERITED",
                    },
                ],
            },
        ],
    };
}
