using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Antiphon.Tests.Checkpoints;
using TUnit.Core;

namespace Antiphon.Checkpoints.LifecycleHost;

public sealed class LifecycleHostTests : CheckpointTestBase
{
    [Test]
    public async Task controlled_host()
    {
        var marker = Environment.GetEnvironmentVariable("C2859_READY")
            ?? throw new InvalidOperationException("missing controller witness path");
        File.WriteAllLines(marker + ".tmp", [Environment.ProcessId.ToString(), Environment.GetEnvironmentVariable("TMPDIR") ?? ""]);
        File.Move(marker + ".tmp", marker);
        if (Environment.GetEnvironmentVariable("C2859_END") == "exit") Environment.Exit(1);
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }

    [Test]
    public void passing()
    {
        var root = TempDir();
        Publish(root);
        File.WriteAllText(Path.Combine(root, "sentinel"), "pass");
    }

    [Test]
    public void assertion_failure()
    {
        Publish(TempDir());
        throw new InvalidOperationException("deliberate assertion path");
    }

    [Test]
    public void cancellation()
    {
        Publish(TempDir());
        throw new OperationCanceledException("deliberate cancellation path");
    }

    [Test]
    public void multiple_roots()
    {
        Publish(TempDir());
        Publish(TempDir());
    }

    [Test]
    public async Task early_assertion_with_child()
    {
        Publish(TempDir());
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), ["-n", "30", "127.0.0.1"])
                { WorkingDirectory = Path.GetTempPath(), CreateNoWindow = true, RedirectStandardOutput = true }
            : new ProcessStartInfo("sleep", "30");
        psi.UseShellExecute = false;
        using var child = Process.Start(psi)!;
        RegisterCheckpointChild(child);
        var pidFile = Environment.GetEnvironmentVariable("C804_LIFECYCLE_CHILD_PID")!;
        File.WriteAllText(pidFile, child.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await Task.Delay(100);
        throw new InvalidOperationException("deliberate early failure");
    }

    // One line per root, "test<TAB>root": one host run serves several contract cases.
    internal static void Publish(string root, [CallerMemberName] string test = "")
    {
        var target = Environment.GetEnvironmentVariable("C804_LIFECYCLE_ROOTS")
            ?? throw new InvalidOperationException("missing lifecycle inventory");
        File.AppendAllText(target, test + "\t" + root + Environment.NewLine);
    }
}

public sealed class LifecycleSetupFailureTests : CheckpointTestBase
{
    [Before(Test)]
    public void FailSetup()
    {
        LifecycleHostTests.Publish(TempDir(), nameof(setup_failure));
        throw new InvalidOperationException("deliberate setup failure");
    }

    [Test]
    public void setup_failure() { }
}

public sealed class OrphanSweepHostTests : CheckpointTestBase
{
    [Test]
    public void orphan_sweep_once()
    {
        var sandbox = Environment.GetEnvironmentVariable("C804_ORPHAN_SWEEP_ROOT")
            ?? throw new InvalidOperationException("orphan sweep root missing");
        var receiptPath = Environment.GetEnvironmentVariable("C804_ORPHAN_SWEEP_RECEIPT")
            ?? throw new InvalidOperationException("orphan sweep receipt missing");
        var receipt = new CheckpointTempRootSweep(sandbox, options: new CheckpointSweepOptions
        {
            Grace = TimeSpan.Zero, Interval = TimeSpan.Zero,
        }).SweepOnce();
        File.WriteAllText(receiptPath, JsonSerializer.Serialize(receipt));
    }
}

/// <summary>Allocates no checkpoint root, so only the assembly hook can sweep while it runs.</summary>
public sealed class AssemblyHookHostTests
{
    [Test]
    public void no_allocation() { }
}
