using System.Diagnostics;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// A /proc/<pid> file opened and then reaped fails the read with ESRCH (IOException),
// not FileNotFoundException. That read is the same fact as a missing proc file.
// Any other IOException stays an error.
[Category("Unit")]
public sealed class ProcStatVanishedReadTests
{
    [Test]
    public void Esrch_during_the_read_is_the_missing_file()
    {
        ExpectMissing(() => LinuxProcFile.ReadAllText("/proc/77/stat", _ => throw Esrch()));
        ExpectMissing(() => LinuxProcFile.ReadAllText("/proc/77/stat", _ => throw Esrch(unchecked((int)0x80070003))));
    }

    [Test]
    public void Another_read_failure_stays_an_error()
    {
        var io = Should.Throw<IOException>(() => LinuxProcFile.ReadAllText("/proc/77/stat", _ => throw new IOException("No such process", 5)));
        io.ShouldNotBeOfType<FileNotFoundException>();
        var facility = Should.Throw<IOException>(() =>
            LinuxProcFile.ReadAllText("/proc/77/stat", _ => throw new IOException("No such process") { HResult = unchecked((int)0x80070005) }));
        facility.ShouldNotBeOfType<FileNotFoundException>();
        Should.Throw<UnauthorizedAccessException>(() =>
            LinuxProcFile.ReadAllText("/proc/77/stat", _ => throw new UnauthorizedAccessException("No such process")));
        Should.Throw<FileNotFoundException>(() =>
            LinuxProcFile.ReadAllText("/proc/77/stat", _ => throw new FileNotFoundException("gone")));
        Should.Throw<DirectoryNotFoundException>(() =>
            LinuxProcFile.ReadAllText("/proc/77/stat", _ => throw new DirectoryNotFoundException("gone")));
    }

    [Test]
    public void Ended_during_read_is_only_esrch()
    {
        LinuxProcFile.EndedDuringRead(Esrch()).ShouldBeTrue();
        LinuxProcFile.EndedDuringRead(Esrch(unchecked((int)0x80070003))).ShouldBeTrue();
        LinuxProcFile.EndedDuringRead(new IOException("No such process", 5)).ShouldBeFalse();
        LinuxProcFile.EndedDuringRead(new UnauthorizedAccessException("No such process")).ShouldBeFalse();
        var missing = new FileNotFoundException("gone") { HResult = 3 };
        LinuxProcFile.EndedDuringRead(missing).ShouldBeFalse();
        var directory = new DirectoryNotFoundException("gone") { HResult = 3 };
        LinuxProcFile.EndedDuringRead(directory).ShouldBeFalse();
    }

    [Test]
    [NativeLinuxOnly("ESRCH is the kernel answer for a reaped /proc file")]
    [ParallelLimiter<CheckpointToolSpawnLimit>]
    public void Reaped_between_open_and_read_is_the_missing_file()
    {
        using var child = Process.Start(new ProcessStartInfo("/bin/sleep") { ArgumentList = { "60" }, UseShellExecute = false })
            ?? throw new InvalidOperationException("sleep");
        try
        {
            var path = "/proc/" + child.Id.ToString() + "/stat";
            ExpectMissing(() => LinuxProcFile.ReadAllText(path, p =>
            {
                using var stream = File.OpenRead(p);
                child.Kill();
                if (!child.WaitForExit(10_000)) throw new InvalidOperationException("sleep did not exit");
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }));
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            child.WaitForExit();
        }
    }

    [Test]
    [NativeLinuxOnly("The start token is the Linux /proc starttime field")]
    public void Live_start_token_still_reads()
    {
        using var self = Process.GetCurrentProcess();
        var (token, state) = new LinuxCheckpointNativePlatform().StartToken(self.Id, self);
        token.ShouldBeGreaterThan(0);
        state.ShouldNotBe('\0');
    }

    private static void ExpectMissing(Action read)
    {
        Exception? thrown = null;
        try { read(); }
        catch (Exception ex) { thrown = ex; }
        var detail = thrown is null
            ? "no exception"
            : thrown.GetType().Name + " hresult=" + thrown.HResult.ToString("X8") + " " + thrown.Message;
        thrown.ShouldBeOfType<FileNotFoundException>(detail);
    }

    private static IOException Esrch(int hresult = 3) => new("No such process", hresult);
}
