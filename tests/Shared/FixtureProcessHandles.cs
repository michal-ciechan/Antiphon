using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Antiphon.SessionRunner;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.TestSupport;

internal static class FixtureProcessHandles
{
    private const int NoSuchProcess = 3;
    private const int NotImplemented = 38;

    public static OwnedFixtureProcess? Open(int pid, Func<CancellationToken, Task> stopPeer) =>
        Open(pid, stopPeer, OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), FixtureProcessIdentity.Read);

    internal static OwnedFixtureProcess? Open(int pid, Func<CancellationToken, Task> stopPeer,
        bool isWindows, bool isLinux, Func<int, FixtureProcessIdentity?> readIdentity)
    {
        if (isWindows) return OpenWindows(pid);
        if (isLinux) return OpenLinux(pid, stopPeer, OpenPidFd, readIdentity);
        var identity = readIdentity(pid);
        return identity is { } captured ? new PortableProcess(captured, stopPeer, readIdentity) : null;
    }

    internal static OwnedFixtureProcess? OpenLinux(int pid, Func<CancellationToken, Task> stopPeer,
        Func<int, (int Fd, int Error)> pidFdOpen, Func<int, FixtureProcessIdentity?>? readIdentity = null)
    {
        readIdentity ??= FixtureProcessIdentity.Read;
        var (fd, error) = pidFdOpen(pid);
        if (fd >= 0)
        {
            var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            var identity = readIdentity(pid);
            if (identity is { } captured) return new LinuxPidFd(captured, handle);
            handle.Dispose();
            return null;
        }

        if (error == NoSuchProcess) return null;
        if (error is not (NotImplemented or 1 or 13))
            throw new Win32Exception(error, "pidfd_open failed for the fixture holder.");

        // When pidfd is unavailable (old kernel or policy), pin procfs for exit observation, and request
        // termination over the original challenged peer. Never signal a numeric PID.
        var original = readIdentity(pid);
        if (original is null) return null;
        try
        {
            var stat = File.OpenHandle($"/proc/{pid}/stat", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return new LinuxProcFile(original.Value, stat, stopPeer);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static (int Fd, int Error) OpenPidFd(int pid)
    {
        // These are the Linux x64 and arm64 syscall numbers, including on older libc.
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            return (-1, NotImplemented);
        var fd = (int)SysOpen(434, pid, 0);
        return (fd, fd < 0 ? Marshal.GetLastPInvokeError() : 0);
    }

    private static OwnedFixtureProcess? OpenWindows(int pid)
    {
        const uint access = 0x00100000 | 0x1000 | 0x0001; // synchronize, query limited information, terminate
        var handle = OpenProcess(access, false, pid);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error == 87) return null; // ERROR_INVALID_PARAMETER: process is gone.
            throw new Win32Exception(error, "OpenProcess failed for the fixture holder.");
        }

        if (GetProcessTimes(handle, out var started, out _, out _, out _))
            return new WindowsHandle(new(pid, started), handle);
        var failure = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new Win32Exception(failure, "GetProcessTimes failed for the fixture holder.");
    }

    private sealed class WindowsHandle(FixtureProcessIdentity identity, SafeProcessHandle handle)
        : OwnedFixtureProcess(identity, "windows-handle")
    {
        public override bool HasExited => WaitForSingleObject(handle, 0) switch
        {
            0 => true,
            258 => false,
            _ => throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not observe fixture holder exit."),
        };

        public override Task RequestStopAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!TerminateProcess(handle, 1))
            {
                var error = Marshal.GetLastPInvokeError();
                if (!HasExited) throw new Win32Exception(error, "TerminateProcess failed for the fixture holder.");
            }
            return Task.CompletedTask;
        }

        public override void Dispose() => handle.Dispose();
    }

    private sealed class LinuxPidFd(FixtureProcessIdentity identity, SafeFileHandle handle)
        : OwnedFixtureProcess(identity, "linux-pidfd")
    {
        public override bool HasExited
        {
            get
            {
                var descriptor = new PollDescriptor { Fd = handle.DangerousGetHandle().ToInt32(), Events = 1 };
                var result = Poll(ref descriptor, 1, 0);
                GC.KeepAlive(handle);
                if (result == 0) return false;
                if (result > 0 && (descriptor.ReturnedEvents & (1 | 16)) != 0) return true; // POLLIN or POLLHUP
                throw new IOException($"pidfd poll failed for {Identity} (poll={result}, events={descriptor.ReturnedEvents}).");
            }
        }

        public override Task RequestStopAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (SysSignal(424, handle, 9, IntPtr.Zero, 0) < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error != NoSuchProcess)
                    throw new Win32Exception(error, "pidfd_send_signal failed for the fixture holder.");
            }
            return Task.CompletedTask;
        }

        public override void Dispose() => handle.Dispose();
    }

    private sealed class LinuxProcFile(FixtureProcessIdentity identity, SafeFileHandle stat,
        Func<CancellationToken, Task> stopPeer) : OwnedFixtureProcess(identity, "linux-procfs/control")
    {
        private readonly byte[] _buffer = new byte[4096];

        public override bool HasExited
        {
            get
            {
                var read = (int)ReadAt(stat, _buffer, (nuint)_buffer.Length, 0);
                if (read < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == NoSuchProcess) return true;
                    throw new Win32Exception(error, "Could not read the original holder's procfs descriptor.");
                }

                var snapshot = Encoding.ASCII.GetString(_buffer, 0, read);
                if (!LinuxProcessIdentity.TryParseStartTicks(snapshot, out var start))
                    throw new InvalidDataException($"Could not read the fixture holder generation for {Identity}.");
                var state = snapshot[snapshot.LastIndexOf(')') + 2];
                return start != Identity.StartTime || state is 'Z' or 'X';
            }
        }

        public override Task RequestStopAsync(CancellationToken ct) => stopPeer(ct);
        public override void Dispose() => stat.Dispose();
    }

    private sealed class PortableProcess(FixtureProcessIdentity identity, Func<CancellationToken, Task> stopPeer,
        Func<int, FixtureProcessIdentity?> readIdentity)
        : OwnedFixtureProcess(identity, "process-start/control")
    {
        public override bool HasExited => readIdentity(Identity.Pid) != Identity;
        public override Task RequestStopAsync(CancellationToken ct) => stopPeer(ct);
        public override void Dispose() { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int Fd;
        public short Events;
        public short ReturnedEvents;
    }

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern nint SysOpen(nint number, int pid, uint flags);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern nint SysSignal(nint number, SafeFileHandle fd, int signal, IntPtr info, uint flags);

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollDescriptor fd, nuint count, int timeout);

    [DllImport("libc", EntryPoint = "pread", SetLastError = true)]
    private static extern nint ReadAt(SafeFileHandle fd, [Out] byte[] _buffer, nuint count, nint offset);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle handle, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}
