using System.Diagnostics;
using System.Security.Cryptography;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointRecoveryWindowsTests : CheckpointTestBase
{
    [Test]
    public Task teardown_waits_for_a_brief_dll_holder() => HeldPathAsync(releaseOnRetry: true);

    [Test]
    public Task teardown_names_a_persistent_dll_holder() => HeldPathAsync(releaseOnRetry: false);

    [Test]
    public Task teardown_names_a_working_directory_holder() => HeldPathAsync(releaseOnRetry: false, holdDirectory: true);

    [Test]
    public async Task teardown_names_a_running_program_as_access_denied()
    {
        RequireWindows();
        // The child runs an image inside the folder. Its working directory is outside, so the mapped image
        // is the only lock. Windows refuses to delete a running image with access denied. A working
        // directory inside the folder is a sharing violation: teardown_names_a_working_directory_holder.
        var root = Directory.CreateTempSubdirectory("c327-image-").FullName;
        var image = Path.Combine(root, "cmd.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), image);
        using var child = Process.Start(new ProcessStartInfo(image, "/d /q /c \"echo ready& set /p hold=\"")
        {
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        })!;
        RegisterCheckpointChild(child);
        try
        {
            // The first line proves the image runs before the delete starts.
            (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe("ready");
            var error = Should.Throw<IOException>(() => ReadOnlyDirectory.Delete(root));
            error.Message.ShouldContain("0x80070005");
            error.Message.ShouldNotContain("0x80070020");
            error.Message.ShouldContain($"pid={child.Id}");
            error.Message.ShouldContain(child.ProcessName, Case.Insensitive);
            child.HasExited.ShouldBeFalse();
            File.Exists(image).ShouldBeTrue();
        }
        finally
        {
            await Stop(child);
            if (Directory.Exists(root)) ReadOnlyDirectory.Delete(root);
        }
    }

    private async Task HeldPathAsync(bool releaseOnRetry, bool holdDirectory = false)
    {
        RequireWindows();
        // The holder models an outside reader. It must outlive the inner scope's child joins.
        using var child = new Process();
        var attempts = 0;
        await using var scope = new CheckpointTestScope(beforeDelete: _ =>
        {
            // Make the first real Windows delete encounter the open handle, independent of host speed.
            if (++attempts == 2 && releaseOnRetry) child.StandardInput.WriteLine("release");
        });
        var root = scope.TempDir();
        var staging = holdDirectory ? TempDir() : Directory.CreateDirectory(Path.Combine(root, "staged")).FullName;
        var dll = Path.Combine(staging, "held.dll");
        var host = TestHelperOutput.PathOf("Antiphon.ScriptHarnessHost");
        File.Copy(host, dll);
        child.StartInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = holdDirectory ? root : Path.GetTempPath(), UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { host, "checkpoint-hold-dll", dll },
        };
        child.Start().ShouldBeTrue();
        try
        {
            (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(child.Id.ToString());
            if (releaseOnRetry)
            {
                await scope.DisposeAsync();
                attempts.ShouldBeGreaterThan(1);
                Directory.Exists(root).ShouldBeFalse();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                child.ExitCode.ShouldBe(0);
            }
            else
            {
                var error = await Should.ThrowAsync<IOException>(async () => await scope.DisposeAsync());
                error.Message.ShouldContain(holdDirectory ? root : "held.dll");
                error.Message.ShouldContain("0x80070020");
                error.Message.ShouldContain($"pid={child.Id}");
                error.Message.ShouldContain(child.ProcessName, Case.Insensitive);
                File.Exists(dll).ShouldBeTrue();
                child.HasExited.ShouldBeFalse();
            }
        }
        finally
        {
            releaseOnRetry = false;
            await Stop(child);
        }
    }

    [Test]
    public async Task native_identity_keeps_live_then_removes_dead()
    {
        RequireWindows();
        var run = Run("sentinel", "live");
        using var child = Hold();
        try
        {
            Own(run, child, "launched");
            var sentinel = Path.Combine(run, "tool", "sentinel");
            var deletes = 0;
            var cleanup = new ToolCopyCleanup(beforeDelete: _ => deletes++);
            Remove(run, cleanup).Outcome.ShouldBe("Retained");
            deletes.ShouldBe(0);
            File.ReadAllText(sentinel).ShouldBe("live");
            var reused = new ProcessIdentityProbe().Capture(child.Id) with { StartUtcTicks = 1 };
            new ProcessIdentityProbe().Observe(reused).Verdict.ShouldBe(ProcessVerdict.ReusedPid);
            await Stop(child);
            Remove(run, cleanup).Outcome.ShouldBe("Removed");
        }
        finally { await Stop(child); }
    }

    [Test]
    public async Task detached_staged_copy_survives_starter_exit()
    {
        RequireWindows();
        var sandbox = TempDir();
        var source = CheckpointFixtures.ToolOutputForStaging("bin-c804-windows");
        var staged = Path.Combine(sandbox, "staged");
        try { ShadowCopy.CopyToolOutput(source, staged); }
        catch (Exception ex)
        {
            FixtureFileDiagnostics.Write(source, ex);
            FixtureFileDiagnostics.Write(Path.Combine(source, "Antiphon.Tests.dll"));
            FixtureFileDiagnostics.Write(Path.Combine(staged, "Antiphon.Tests.dll"));
            throw;
        }
        var pid = new DetachedLauncher(new FakePlatform { IsWindows = true }).Start(new LaunchRequest(
            "dotnet", [Path.Combine(staged, "Antiphon.Checkpoints.dll"), "hold"], Path.GetTempPath()));
        using var child = Process.GetProcessById(pid);
        _ = child.SafeHandle;
        RegisterCheckpointChild(child);
        try
        {
            await Task.Delay(200);
            new ProcessIdentityProbe().Observe(new ProcessIdentityProbe().Capture(pid)).Verdict
                .ShouldBe(ProcessVerdict.AliveSame);
            File.Exists(Path.Combine(staged, "Antiphon.Checkpoints.deps.json")).ShouldBeTrue();
        }
        finally { await Stop(child); }
    }

    [Test]
    public async Task done_live_executor_retains_image()
    {
        RequireWindows();
        var run = Run();
        using var child = Hold();
        try
        {
            Own(run, child, "launched");
            ExecutorOwnershipStore.Write(run, new ProcessIdentityProbe().Capture(child.Id));
            WriteCompletion(run, child.Id);
            (await WaitAsync(run, TimeSpan.FromMilliseconds(25))).ShouldBe(ExitCodes.StillRunning);
            Directory.Exists(Path.Combine(run, "tool")).ShouldBeTrue();
            await Stop(child);
            (await WaitAsync(run, TimeSpan.FromSeconds(30))).ShouldBe(0);
            Directory.Exists(Path.Combine(run, "tool")).ShouldBeFalse();
        }
        finally { await Stop(child); }
    }

    [Test]
    public async Task starter_death_before_launch_reclaims_partial_copy()
    {
        RequireWindows();
        var run = Run("partial", "copy began");
        using var starter = Hold();
        try
        {
            Own(run, starter, "preparing");
            Remove(run).Outcome.ShouldBe("Retained");
            await Stop(starter);
            Remove(run).Outcome.ShouldBe("Removed");
        }
        finally { await Stop(starter); }
    }

    [Test]
    public async Task executor_death_after_ack_before_progress_recovers()
    {
        RequireWindows();
        var run = Run();
        using var child = Hold();
        try
        {
            Own(run, child, "launch-attempted");
            ExecutorOwnershipStore.Write(run, new ProcessIdentityProbe().Capture(child.Id));
            var report = Path.Combine(run, "report.md");
            File.WriteAllText(report, "crash evidence");
            File.WriteAllText(Path.Combine(run, "executor.log"), "native crash marker");
            await Stop(child);
            var output = new StringWriter();
            (await new WaitCommand().WaitAsync(run, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1),
                output, CancellationToken.None)).ShouldBe(ExitCodes.ExecutorCrashed);
            output.ToString().ShouldContain("native crash marker");
            File.ReadAllText(report).ShouldBe("crash evidence");
        }
        finally { await Stop(child); }
    }

    [Test]
    public async Task dead_test_host_live_nested_executor_retains_root()
    {
        RequireWindows();
        var sandbox = TempDir();
        var root = Root(sandbox, alive: false);
        var run = Path.Combine(root, "nested", "run");
        Directory.CreateDirectory(Path.Combine(run, "tool"));
        using var child = Hold();
        try
        {
            Own(run, child, "launched");
            ExecutorOwnershipStore.Write(run, new ProcessIdentityProbe().Capture(child.Id));
            var sentinel = Path.Combine(run, "tool", "sentinel");
            File.WriteAllText(sentinel, "keep");
            Sweep(sandbox).SweepOnce().CompletedRoots.ShouldBe(0);
            File.ReadAllText(sentinel).ShouldBe("keep");
            await Stop(child);
            Sweep(sandbox).SweepOnce().CompletedRoots.ShouldBe(1);
        }
        finally { await Stop(child); }
    }

    [Test]
    public async Task other_worktree_live_owner_survives_sweep()
    {
        RequireWindows();
        var sandbox = TempDir();
        var root = Root(sandbox, alive: true);
        using var child = Hold();
        try
        {
            var run = Path.Combine(root, "other-worktree", "run");
            Directory.CreateDirectory(Path.Combine(run, "tool"));
            Own(run, child, "launched");
            var sentinel = Path.Combine(run, "tool", "sentinel");
            File.WriteAllText(sentinel, "live");
            Sweep(sandbox).SweepOnce().CompletedRoots.ShouldBe(0);
            File.ReadAllText(sentinel).ShouldBe("live");
        }
        finally { await Stop(child); }
    }

    [Test]
    public async Task concurrent_sweepers_cannot_delete_new_registration()
    {
        RequireWindows();
        var sandbox = TempDir();
        var dead = Root(sandbox, alive: false);
        var live = Root(sandbox, alive: true);
        var sentinel = Path.Combine(live, "sentinel");
        File.WriteAllText(sentinel, "live");
        var a = Task.Run(() => Sweep(sandbox).SweepOnce());
        var b = Task.Run(() => Sweep(sandbox).SweepOnce());
        RegisterCheckpointWork(a);
        RegisterCheckpointWork(b);
        await Task.WhenAll(a, b);
        Directory.Exists(dead).ShouldBeFalse();
        File.ReadAllText(sentinel).ShouldBe("live");
        (a.Result.CompletedRoots + b.Result.CompletedRoots).ShouldBe(1);
    }

    [Test]
    public void native_links_keep_targets_unchanged()
    {
        RequireWindows();
        var sandbox = TempDir();
        var target = Path.Combine(sandbox, "target");
        Directory.CreateDirectory(target);
        var data = Path.Combine(target, "sentinel");
        File.WriteAllBytes(data, RandomNumberGenerator.GetBytes(1024));
        var hash = SHA256.HashData(File.ReadAllBytes(data));
        var root = Root(sandbox, alive: false);
        var link = Path.Combine(root, "linked");
        DirectoryLinkHelper.Create(link, target);
        Sweep(sandbox).SweepOnce().CompletedRoots.ShouldBe(0);
        SHA256.HashData(File.ReadAllBytes(data)).ShouldBe(hash);
        Directory.Delete(link);
    }

    [Test]
    public async Task launch_unknown_survives_until_late_ack()
    {
        RequireWindows();
        var run = Run("sentinel", "unknown");
        using var child = Hold();
        try
        {
            Own(run, child, "launch-attempted", includeLaunch: false);
            var sentinel = Path.Combine(run, "tool", "sentinel");
            Remove(run).Outcome.ShouldBe("Retained");
            File.ReadAllText(sentinel).ShouldBe("unknown");
            ExecutorOwnershipStore.Write(run, new ProcessIdentityProbe().Capture(child.Id));
            Remove(run).Outcome.ShouldBe("Retained");
            await Stop(child);
            Remove(run).Outcome.ShouldBe("Removed");
        }
        finally { await Stop(child); }
    }

    [Test]
    public void locked_tool_delete_is_reported_then_retried()
    {
        RequireWindows();
        var run = Run("locked.bin", "lock");
        CheckpointFixtures.MarkRun(run, alive: false);
        var path = Path.Combine(run, "tool", "locked.bin");
        using (var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Remove(run).Outcome.ShouldBe("Failed");
            Directory.Exists(Path.Combine(run, "tool")).ShouldBeTrue();
        }
        Remove(run).Outcome.ShouldBe("Removed");
    }

    [Test]
    public async Task drifted_boot_reading_is_still_the_local_boot()
    {
        RequireWindows();
        var probe = new ProcessIdentityProbe();
        var current = probe.Current();
        // The recorded boot is the kernel's boot time (CIM LastBootUpTime), not now minus uptime.
        var cim = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "(Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString('yyyyMMddHHmm')" })
            cim.ArgumentList.Add(arg);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var (exit, output, error) = await CheckpointFixtureProcess.RunAsync(cim, deadline.Token);
        exit.ShouldBe(0, error);
        current.Boot.ShouldBe(output.Trim());
        var boot = DateTime.ParseExact(current.Boot, "yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        var dead = current with { Pid = int.MaxValue, StartUtcTicks = 1 };
        foreach (var drift in new[] { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(4) })
        {
            // A marker written before a clock correction must still read as this boot's.
            var drifted = dead with { Boot = boot.Add(drift).ToString("yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture) };
            probe.Observe(drifted).Reason.ShouldBe("identity-dead", $"drift {drift}");
        }
        var otherBoot = dead with { Boot = boot.AddDays(-1).ToString("yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture) };
        probe.Observe(otherBoot).Reason.ShouldBe("identity-foreign");
    }

    private static void RequireWindows() => NativeWindowsGate.Require("native Windows custody proof requires Windows");

    private Process Hold()
    {
        // A single process, so Stop joins the complete holder without a cmd.exe intermediary.
        var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"),
            ["-n", "30", "127.0.0.1"])
        { WorkingDirectory = Path.GetTempPath(), UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        RegisterCheckpointChild(child);
        return child;
    }

    private static async Task Stop(Process child)
    {
        if (!child.HasExited) child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private string Run(string? name = null, string content = "") => CreateRun(TempDir(), name, content);

    internal static string CreateRun(string root, string? name = null, string content = "")
    {
        var run = Path.Combine(root, "run-" + Guid.NewGuid().ToString("N"));
        var tool = Path.Combine(run, "tool");
        Directory.CreateDirectory(run);
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(tool, SafeWrite.Under(run)));
        if (name is not null)
            SafeWrite.Require(SafeWrite.Text(Path.Combine(tool, name), content, SafeWrite.Under(tool)));
        SafeWrite.Require(OwnedOutputLedger.Seal(tool));
        return run;
    }

    private static CleanupReceipt Remove(string run, ToolCopyCleanup? cleanup = null)
    {
        var result = (cleanup ?? new ToolCopyCleanup()).Remove(run);
        Console.WriteLine(result);
        if (result.Outcome is "Failed" or "Refused") FixtureFileDiagnostics.Write(result.Path);
        return result;
    }

    internal static void WriteCompletion(string run, int executorPid)
    {
        var source = new SourceEvidence();
        SafeWrite.Require(new RunStateStore().Write(Path.Combine(run, "state.json"), new RunState
        { Source = source, RunId = Path.GetFileName(run), Phase = "done", ExecutorPid = executorPid, ExitCode = 0 }));
        ReportWriter.WriteFiles(run, new ReportModel
        { Source = source, RunId = Path.GetFileName(run), ExitCode = 0, Verdict = "GREEN" });
    }

    internal static async Task<int> WaitAsync(string run, TimeSpan timeout)
    {
        var output = new StringWriter();
        var exit = await new WaitCommand().WaitAsync(run, timeout, TimeSpan.FromSeconds(1), output, CancellationToken.None);
        Console.WriteLine($"WINDOWS_RECOVERY_WAIT exit={exit} output={output}");
        return exit;
    }

    private static void Own(string run, Process child, string phase, bool includeLaunch = true)
    {
        var probe = new ProcessIdentityProbe();
        RunOwnershipStore.Write(run, new RunOwnership
        {
            RunId = Path.GetFileName(run), RunDirectory = Path.GetFullPath(run),
            Phase = phase, Starter = phase == "preparing" ? probe.Capture(child.Id) : probe.Current(),
            Launched = includeLaunch ? probe.Capture(child.Id) : null,
        });
    }

    private static CheckpointTempRootSweep Sweep(string sandbox) => new(sandbox,
        options: new CheckpointSweepOptions { Grace = TimeSpan.Zero, Interval = TimeSpan.Zero });

    private static string Root(string sandbox, bool alive)
    {
        var root = Path.Combine(sandbox, "c723-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var owner = new ProcessIdentityProbe().Current();
        TestRootGuard.Write(root, new CheckpointRootMarker
        {
            RootId = Path.GetFileName(root)[5..], RootPath = root,
            AttemptId = Guid.NewGuid().ToString("N"), AssemblyInvocationId = "native-windows",
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Owner = alive ? owner : owner with { Pid = int.MaxValue, StartUtcTicks = 1 },
        });
        Sweep(sandbox).Register(root);
        return root;
    }
}

// Portable setup witnesses must not inherit the native Windows class skip roster.
[Category("Integration")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointRecoveryFixtureTests : CheckpointTestBase
{
    [Test]
    public void recovery_fixture_records_tool_custody_before_cleanup()
    {
        // Portable witness for the setup used by the native death/cleanup rows.
        var run = CheckpointRecoveryWindowsTests.CreateRun(TempDir(), "sentinel", "live");
        File.ReadAllText(Path.Combine(run, "tool", "sentinel")).ShouldBe("live");
        CheckpointFixtures.MarkRun(run, alive: false);
        var result = new ToolCopyCleanup().Remove(run);
        result.Outcome.ShouldBe("Removed", result.ToString());
        Directory.Exists(Path.Combine(run, "tool")).ShouldBeFalse();
    }

    [Test]
    public async Task completed_recovery_fixture_has_a_valid_receipt()
    {
        var run = CheckpointRecoveryWindowsTests.CreateRun(TempDir());
        CheckpointFixtures.MarkRun(run, alive: false);
        CheckpointRecoveryWindowsTests.WriteCompletion(run, int.MaxValue);
        (await CheckpointRecoveryWindowsTests.WaitAsync(run, TimeSpan.FromSeconds(30))).ShouldBe(0);
        Directory.Exists(Path.Combine(run, "tool")).ShouldBeFalse();
    }

}
