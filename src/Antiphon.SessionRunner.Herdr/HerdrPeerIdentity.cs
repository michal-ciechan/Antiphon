using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

/// <summary>Obtains the kernel-reported peer process, then binds it to its observed start time.</summary>
internal static class HerdrPeerIdentity
{
    internal static AsyncLocal<Func<Socket, int?>?> NativePidOverride { get; } = new();
    internal static AsyncLocal<bool> ForceUnavailable { get; } = new();

    internal static string? FromPipe(SafePipeHandle pipe)
    {
        if (ForceUnavailable.Value) return null;
        if (!OperatingSystem.IsWindows() || !GetNamedPipeServerProcessId(pipe, out var pid) || pid > int.MaxValue)
            return null;
        return Format((int)pid);
    }

    internal static void RequirePrivateEndpoint(string path, uint uid)
    {
        if (Path.GetDirectoryName(path) is not { } directory
            || !Owned(directory, 0x4000) || !Owned(path, 0xC000))
            throw new HerdrBackendUnavailableException(
                $"Herdr is unavailable: endpoint '{path}' needs an owned directory and socket without group or other write access.");

        bool Owned(string name, int kind)
        {
            const int sharedWrite = (int)(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
            return OwnerAndMode(name) is { } entry && entry.Uid == uid
                && (entry.Mode & (0xF000 | sharedWrite)) == kind;
        }
    }

    private static (uint Uid, ushort Mode)? OwnerAndMode(string path)
    {
        if (!OperatingSystem.IsMacOS()) return TempSweepNative.LstatOwnerAndMode(path);
        // Darwin's 64-bit inode ABI uses a suffixed symbol on Intel.
        var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? MacLstatX64(path, out var stat) : MacLstat(path, out stat);
        return result == 0 ? (stat.Uid, stat.Mode) : null;
    }

    internal static string? FromSocket(Socket socket, uint uid)
    {
        var pid = ReadNativePid(socket, uid) ?? throw new HerdrBackendUnavailableException(
            "Herdr is unavailable: the Unix peer user or process could not be verified.");
        // The disposal/profile tests can simulate missing instance metadata after peer admission.
        if (ForceUnavailable.Value) return null;
        if (NativePidOverride.Value is { } read) return read(socket) is int testPid ? Format(testPid) : null;
        var identity = OperatingSystem.IsLinux()
            ? LinuxProcessIdentity.TryRead(pid) is { StartTicks: > 0 } process
                ? $"{pid}:{process.ToJournalIdentity()}" : null
            : Format(pid);
        return identity ?? throw new HerdrBackendUnavailableException(
            "Herdr is unavailable: the Unix peer start time could not be verified.");
    }

    private static int? ReadNativePid(Socket socket, uint uid)
    {
        var handle = socket.SafeHandle;
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            var fd = handle.DangerousGetHandle().ToInt32();
            if (OperatingSystem.IsLinux())
            {
                var credentials = new LinuxUCred();
                uint length = (uint)Marshal.SizeOf<LinuxUCred>();
                return GetLinuxPeerCred(fd, 1, 17, ref credentials, ref length) == 0
                    && length == Marshal.SizeOf<LinuxUCred>() && credentials.Uid == uid && credentials.Pid > 0
                    ? credentials.Pid : null;
            }
            if (OperatingSystem.IsMacOS())
            {
                var pid = 0;
                uint length = sizeof(int);
                return GetPeerEid(fd, out var peerUid, out _) == 0 && peerUid == uid
                    && GetMacPeerPid(fd, 0, 2, ref pid, ref length) == 0
                    && length == sizeof(int) && pid > 0 ? pid : null;
            }
            return null;
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }

    private static string? Format(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return $"{pid}:{process.StartTime.ToUniversalTime().Ticks}";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxUCred { public int Pid; public uint Uid; public uint Gid; }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(16)] public uint Uid;
    }

    [DllImport("libc", EntryPoint = "lstat")]
    private static extern int MacLstat(string path, out MacStat stat);

    [DllImport("libc", EntryPoint = "lstat$INODE64")]
    private static extern int MacLstatX64(string path, out MacStat stat);

    [DllImport("libc", EntryPoint = "geteuid")]
    internal static extern uint EffectiveUid();

    [DllImport("libc", EntryPoint = "getpeereid")]
    private static extern int GetPeerEid(int socket, out uint uid, out uint gid);

    [DllImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int GetLinuxPeerCred(int socket, int level, int option, ref LinuxUCred value, ref uint length);

    [DllImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int GetMacPeerPid(int socket, int level, int option, ref int value, ref uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
