using System.Diagnostics;
using Antiphon.SessionRunner;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-0824 S3 CP-2 (D-7). An incomplete holder scan is lingering: the release defers.
/// <see cref="Rm_lock_defers_release"/> is the Windows Restart Manager witness and skips on Linux.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)]
public sealed class C0824WindowsSlotHolderTests
{
    [Test]
    public async Task Incomplete_scan_defers_release(CancellationToken ct)
    {
        // A probe that cannot prove the scan is complete must not look holder-free.
        using var scratch = Create();
        var procIncomplete = new ProcWorkspaceSlotProcessProbe("/proc", false);
        var armed = false;
        var pool = scratch.Pool(processes: new FixtureHolders(path =>
            armed ? procIncomplete.Scan(path) : new HolderScan(true, [])));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        armed = true;
        var response = await Release(pool, lease, TaskA);
        response.Outcome.ShouldBe("deferred");
        pool.Ledger().Slot("ws-01")!.Detail.ShouldContain("scan incomplete");

        using var windows = Create();
        var incompleteCalls = 0;
        var windowsArmed = false;
        var windowsPool = windows.Pool(processes: new WindowsWorkspaceSlotProcessProbe(_ =>
        {
            if (windowsArmed)
                incompleteCalls++;
            return new HolderScan(!windowsArmed, []);
        }));
        var second = await windowsPool.LeaseAsync(windows.RequestA(), ct);
        windowsArmed = true;
        (await Release(windowsPool, second, TaskA)).Outcome.ShouldBe("deferred");
        incompleteCalls.ShouldBeGreaterThan(0);

        if (!OperatingSystem.IsWindows())
            new WindowsWorkspaceSlotProcessProbe().Scan(second.Path).Complete.ShouldBeFalse();

        using var factoryScratch = Create();
        var factoryPool = new RunnerWorkspaceSlotPool(factoryScratch.Service(), Settings(), 1);
        if (OperatingSystem.IsWindows())
            factoryPool.SelectedProcesses.ShouldBeOfType<WindowsWorkspaceSlotProcessProbe>();
        else
            factoryPool.SelectedProcesses.ShouldBeOfType<ProcWorkspaceSlotProcessProbe>();
        var source = ProbeSource();
        source.Contains("RmShutdown", StringComparison.Ordinal).ShouldBeFalse();
        source.Contains("RmGetList", StringComparison.Ordinal).ShouldBeTrue();
        source.Contains("RmEndSession", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Cwd_census_skips_exited_process_with_retained_handle(CancellationToken ct)
    {
        NativeWindowsGate.Require("An exited Windows process can retain an open kernel handle after losing its cwd memory");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("exit 0");
        using var child = Process.Start(start)!;
        var handle = child.Handle;
        await child.WaitForExitAsync(ct);

        WindowsSlotHolderQuery.TryReadOpenProcessCwd(handle, out var cwd, out var skipped)
            .ShouldBeTrue("the census can continue once the same process handle proves exit");
        skipped.ShouldBeTrue();
        cwd.ShouldBeNull();
    }

    [Test]
    public async Task Persistent_holder_quarantines_after_linger_budget(CancellationToken ct)
    {
        using var scratch = Create();
        string? leasedPath = null;
        var pool = scratch.Pool(processes: new WindowsWorkspaceSlotProcessProbe(path => new HolderScan(true,
            path == leasedPath ? [new WorkspaceSlotHolder(4242, "fixture", "cwd")] : [])));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        leasedPath = lease.Path;
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("deferred");

        foreach (var minutes in new[] { 1, 2, 4 })
        {
            scratch.Clock.Advance(TimeSpan.FromMinutes(minutes));
            await pool.MaintainAsync(ct);
        }

        var ledger = pool.Ledger();
        var entry = ledger.QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(lease.Path);
        entry.Reason.ShouldBe("lingering");
        Directory.Exists(entry.Path).ShouldBeTrue();
        var replacement = ledger.Slot(lease.SlotId)!;
        replacement.State.ShouldBe(WorkspaceSlotStates.Free);
        replacement.Path.ShouldNotBe(lease.Path);
        replacement.ReleaseRequested.ShouldBeFalse();
    }

    private sealed class FixtureHolders(Func<string, HolderScan> scan) : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan
    {
        public HolderScan Scan(string path) => scan(path);
        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => Scan(path).Holders;
    }

    [Test]
    public async Task Rm_lock_defers_release(CancellationToken ct)
    {
        // Real RmGetList is UNOBSERVED on this Linux runner. The desktop runs this one method at S4.
        NativeWindowsGate.Require(
            "CARD-0824 Windows Restart Manager file lock; the real probe runs on the desktop at S4");
        using var scratch = Create();
        var pool = scratch.Pool(processes: new WindowsWorkspaceSlotProcessProbe());
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var held = Path.Combine(lease.Path, "held.bin");
        await File.WriteAllTextAsync(held, "held", ct);
        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = lease.Path,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("$f = [IO.File]::Open('" + held + "', 'Open', 'Read', 'None'); Start-Sleep -Seconds 120");
        using var child = Process.Start(start)!;
        try
        {
            var response = await Release(pool, lease, TaskA);
            response.Outcome.ShouldBe("deferred");
        }
        finally
        {
            try { child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }

    private static string ProbeSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        dir.ShouldNotBeNull();
        return File.ReadAllText(Path.Combine(dir!.FullName, "src/Antiphon.SessionRunner/WindowsWorkspaceSlotProcessProbe.cs"));
    }
}
