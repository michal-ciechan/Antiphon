using System.Diagnostics;
using Antiphon.SessionRunner;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

// A /proc/<pid> read that loses the process is ESRCH. Callers that already treat a missing
// proc file as gone must see that. Any other IOException keeps today's answer.
[Category("Unit")]
public sealed class LinuxProcFileTests
{
    [Test]
    public void Working_set_of_a_process_that_exits_during_the_read_is_gone()
    {
        LinuxProcessFacts.TryWorkingSet("/proc/77/statm", _ => throw Esrch(), out var bytes).ShouldBeTrue();
        bytes.ShouldBeNull();
        LinuxProcessFacts.TryWorkingSet("/proc/77/statm", _ => throw Esrch(unchecked((int)0x80070003)), out _).ShouldBeTrue();
    }

    [Test]
    public void Working_set_of_another_read_failure_is_unknown()
    {
        LinuxProcessFacts.TryWorkingSet("/proc/77/statm", _ => throw new IOException("Input/output error", 5), out _).ShouldBeFalse();
        LinuxProcessFacts.TryWorkingSet("/proc/77/statm", _ => throw new UnauthorizedAccessException("denied"), out _).ShouldBeFalse();
        LinuxProcessFacts.TryWorkingSet("/proc/77/statm", _ => throw new FileNotFoundException("gone"), out var missing).ShouldBeTrue();
        missing.ShouldBeNull();
        LinuxProcessFacts.TryWorkingSet("/proc/77/statm", _ => throw new DirectoryNotFoundException("gone"), out _).ShouldBeTrue();
    }

    [Test]
    public void Working_set_still_parses_the_resident_field()
    {
        LinuxProcessFacts.TryWorkingSet("/proc/self/statm", _ => "10 4 1 1 0 0 0\n", out var bytes).ShouldBeTrue();
        bytes.ShouldBe(4L * Environment.SystemPageSize);
        LinuxProcessFacts.TryWorkingSet("/proc/self/statm", _ => "nope", out _).ShouldBeFalse();
    }

    [Test]
    public void Slot_scan_treats_a_reaped_stat_as_exited()
    {
        ProcWorkspaceSlotProcessProbe.ProcEntryExited(() => throw Esrch()).ShouldBeTrue();
        ProcWorkspaceSlotProcessProbe.ProcEntryExited(() => throw Esrch(unchecked((int)0x80070003))).ShouldBeTrue();
    }

    [Test]
    public void Slot_scan_keeps_other_stat_answers()
    {
        ProcWorkspaceSlotProcessProbe.ProcEntryExited(() => throw new DirectoryNotFoundException("gone")).ShouldBeTrue();
        ProcWorkspaceSlotProcessProbe.ProcEntryExited(() => throw new FileNotFoundException("gone")).ShouldBeFalse();
        ProcWorkspaceSlotProcessProbe.ProcEntryExited(() => throw new IOException("Input/output error", 5)).ShouldBeFalse();
        ProcWorkspaceSlotProcessProbe.ProcEntryExited(() => throw new UnauthorizedAccessException("denied")).ShouldBeFalse();
        ProcWorkspaceSlotProcessProbe.ProcEntryExited(() => "1 (a) b) Z 0\n").ShouldBeTrue();
        ProcWorkspaceSlotProcessProbe.ProcEntryExited(() => "1 (sleep) S 0\n").ShouldBeFalse();
    }

    [Test]
    [NativeLinuxOnly("ESRCH is the kernel answer for a reaped /proc file")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Reaped_stat_read_is_an_exited_slot_process()
    {
        using var child = Process.Start(new ProcessStartInfo("/bin/sleep") { ArgumentList = { "60" }, UseShellExecute = false })
            ?? throw new InvalidOperationException("sleep");
        try
        {
            var path = "/proc/" + child.Id.ToString() + "/stat";
            Exception? thrown = null;
            try
            {
                using var stream = File.OpenRead(path);
                child.Kill();
                if (!child.WaitForExit(10_000)) throw new InvalidOperationException("sleep did not exit");
                using var reader = new StreamReader(stream);
                _ = reader.ReadToEnd();
            }
            catch (Exception ex) { thrown = ex; }
            var detail = thrown is null ? "the reaped read returned text" : thrown.GetType().Name + " hresult=" + thrown.HResult.ToString("X8") + " " + thrown.Message;
            ProcWorkspaceSlotProcessProbe.ProcEntryExited(() => { if (thrown is not null) throw thrown; return "1 (sleep) R 0\n"; })
                .ShouldBeTrue(detail);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            child.WaitForExit();
        }
    }

    private static IOException Esrch(int hresult = 3) => new("No such process", hresult);
}
