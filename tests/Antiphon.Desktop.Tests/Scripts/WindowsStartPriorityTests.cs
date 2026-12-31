using System.Diagnostics;
using Antiphon.Nightly;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2895: a child inherits the parent's CPU class, I/O priority and page priority. Borrow drops this
/// process to BelowNormal for one child, Apply raises it to Normal for the next, and disposing the borrow
/// puts this process back. The children are cmd running ping, and each is killed before the test returns.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class WindowsStartPriorityTests
{
    [Test]
    public void A_child_inherits_normal_or_below_normal_on_cpu_io_and_page_and_the_parent_returns()
    {
        NativeWindowsGate.Require("priority class, I/O priority and page priority are Windows process attributes");
        var before = WindowsStartPriority.Read(Process.GetCurrentProcess());
        Process? below = null;
        Process? normal = null;
        try
        {
            using (WindowsStartPriority.Borrow(ProcessPriorityClass.BelowNormal))
            {
                below = Start();
                var low = WindowsStartPriority.Read(below);
                low.PriorityClass.ShouldBe(ProcessPriorityClass.BelowNormal);
                low.IoPriority.ShouldBe(1);
                low.PagePriority.ShouldBe(2);

                WindowsStartPriority.Apply(ProcessPriorityClass.Normal);
                normal = Start();
                var raised = WindowsStartPriority.Read(normal);
                raised.PriorityClass.ShouldBe(ProcessPriorityClass.Normal);
                raised.IoPriority.ShouldBe(2);
                raised.PagePriority.ShouldBe(5);
            }
        }
        finally
        {
            Kill(normal);
            Kill(below);
        }

        var after = WindowsStartPriority.Read(Process.GetCurrentProcess());
        after.PriorityClass.ShouldBe(before.PriorityClass);
        after.IoPriority.ShouldBe(before.IoPriority);
        after.PagePriority.ShouldBe(before.PagePriority);
    }

    private static Process Start()
    {
        return Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = "/c ping -n 30 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("cmd did not start");
    }

    private static void Kill(Process? process)
    {
        if (process == null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception)
        {
        }
        finally
        {
            process.Dispose();
        }
    }
}
