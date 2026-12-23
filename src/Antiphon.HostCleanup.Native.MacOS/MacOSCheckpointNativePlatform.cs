using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using static Antiphon.HostCleanup.Checkpoints.Darwin;

namespace Antiphon.HostCleanup.Checkpoints;

// macOS (Darwin), arm64 and x86_64. The same POSIX guarantees as the Linux project, from Darwin calls:
// - fstatat/fstat instead of statx (every field is always present; birth time is APFS/HFS+ creation time);
// - fcntl(F_GETPATH) instead of /proc/self/fd for an open descriptor's path;
// - fdopendir/readdir on a duplicate descriptor instead of listing /proc/self/fd/N;
// - kern.bootsessionuuid instead of /proc/sys/kernel/random/boot_id.
// No /proc: Holder is unknown (null), and the start token is Process.StartTime (the base default).
// The root-owned system links /var, /tmp and /etc (to /private/...) are the only symlinks a nofollow walk resolves:
// they live on the sealed system volume, and every temporary path on macOS is under /var.
[SupportedOSPlatform("macos")]
public sealed partial class MacOSCheckpointNativePlatform : CheckpointNativePlatform
{
    public override CheckpointPlatform Platform => CheckpointPlatform.MacOS;

    public override string BootId() =>
        BootSessionId() ?? throw new InvalidOperationException("boot session id unavailable: errno=" + Marshal.GetLastPInvokeError());

    // macOS has no PID namespaces: every process on the host shares one PID space.
    public override string PidNamespace() => "macos-local";

    // The kernel's own start time (proc_bsdinfo, microseconds) as UTC ticks: byte-stable across observers, like Linux
    // /proc starttime, and readable for a zombie, which Process.StartTime is not. A pid that no longer exists throws
    // FileNotFoundException, the exception the callers already treat as "exited" on Linux (/proc/<pid> gone).
    public override (long Token, char State) StartToken(int pid, System.Diagnostics.Process process)
    {
        if (!ProcessBsdInfo(pid, out var info))
        {
            var errno = Marshal.GetLastPInvokeError();
            throw errno == ESrch
                ? new FileNotFoundException("process exited: pid " + pid)
                : new IOException("process start read failed: errno=" + errno);
        }
        var token = DateTime.UnixEpoch.Ticks + (long)info.StartSeconds * TimeSpan.TicksPerSecond + (long)info.StartMicroseconds * 10;
        // <sys/proc.h>: SIDL 1, SRUN 2, SSLEEP 3, SSTOP 4, SZOMB 5.
        var state = info.Status switch { 3 => 'S', 4 => 'T', 5 => 'Z', _ => 'R' };
        return (token, state);
    }

    public override uint Owner() => GetEuid();

    public override int CreateExclusiveDirectory(string path) =>
        MakeDirectory(path, 448) == 0 ? 0 : Marshal.GetLastPInvokeError();

    public override CheckpointStat Stat(string path, bool portable = false)
    {
        if (portable) return PortableStat(path);
        if (FStatAt(AtFdCwd, path, out var stat, AtSymlinkNoFollow) != 0)
            return new(Marshal.GetLastPInvokeError() is ENoEnt or ENotDir ? "absent" : "unknown", 0, 0, 0, 0, 0);
        var kind = stat.Kind switch { SIfReg => "file", SIfDir => "directory", SIfLnk => "symlink", _ => "other" };
        return new(kind, stat.Device, stat.Inode, stat.Size, stat.Modified, stat.Changed, stat.Mode, stat.Links, stat.Uid,
            stat.Created);
    }

    public override ICheckpointReadHandle OpenRead(string path, CheckpointReadOpen request)
    {
        var fd = Open(path, TranslateLinuxOpenFlags(request.UnixFlags));
        if (fd < 0) throw NativeFailure();
        return new NativeHandle(new SafeFileHandle((IntPtr)fd, ownsHandle: true), path);
    }

    // CheckpointReadOpen.UnixFlags carry Linux values. Each known bit maps to Darwin's; any other bit is refused, so a
    // flag added on the Linux side cannot silently lose its meaning here.
    internal static int TranslateLinuxOpenFlags(int linux)
    {
        var darwin = (linux & 0x3) switch { 0 => ORdOnly, 1 => OWrOnly, 2 => ORdWr, _ => throw UnsupportedFlags(linux) };
        var rest = linux & ~0x3;
        (int Linux, int Darwin)[] map = [(0x800, ONonBlock), (0x20000, ONoFollow), (0x80000, OCloExec), (0x10000, ODirectory)];
        foreach (var (from, to) in map)
        {
            if ((rest & from) == 0) continue;
            darwin |= to;
            rest &= ~from;
        }
        return rest == 0 ? darwin : throw UnsupportedFlags(linux);
    }

    private static InvalidDataException UnsupportedFlags(int linux) =>
        new("opened-handle open flags unsupported on macOS: 0x" + linux.ToString("X"));

    // As the Linux reader: a synchronous read on the reader's own thread instead of the pool's blocking queue.
    private sealed class DarwinReadStream(SafeFileHandle handle) : FileStream(handle, FileAccess.Read)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
    }

    private sealed class NativeHandle(SafeFileHandle handle, string requested) : ICheckpointReadHandle
    {
        public Stream OpenStream() => new DarwinReadStream(handle);
        public void Dispose() => handle.Dispose();
        public CheckpointHandleStat Inspect()
        {
            var fd = handle.DangerousGetHandle().ToInt32();
            if (FStat(fd, out var stat) != 0) throw NativeFailure();
            var opened = DescriptorPath(fd) ?? throw NativeFailure();
            return new(stat.Kind == SIfReg, stat.Links, (ulong)stat.Size, AsRequested(opened, requested));
        }
    }

    // F_GETPATH answers the canonical path: /private/var/... for /var/..., and the on-disk name. When that is exactly the
    // requested path with only the system links resolved, answer the requested spelling, so a root named the same way
    // compares as on Linux. Anything else (a swapped component, a different case) is answered as the kernel gave it.
    internal static string AsRequested(string opened, string requested)
    {
        string full;
        try { full = Path.GetFullPath(requested); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return opened; }
        return string.Equals(opened, SystemLinksResolved(full), StringComparison.Ordinal) ? full : opened;
    }

    // Exactly /var, /tmp or /etc, still the link macOS installs: a symlink owned by root, flagged SF_RESTRICTED (System
    // Integrity Protection: not even root may retarget it), whose target is private/<name>.
    public override bool IsTrustedSystemLink(string path)
    {
        if (path is not ("/var" or "/tmp" or "/etc")) return false;
        if (FStatAt(AtFdCwd, path, out var stat, AtSymlinkNoFollow) != 0) return false;
        if (stat.Kind != SIfLnk || stat.Uid != 0 || (stat.Flags & SfRestricted) == 0) return false;
        try { return new FileInfo(path).LinkTarget == "private" + path; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // /var, /tmp and /etc are root-owned symlinks to /private/var, /private/tmp and /private/etc.
    internal static string SystemLinksResolved(string path)
    {
        foreach (var link in (ReadOnlySpan<string>)["/var", "/tmp", "/etc"])
        {
            if (path == link || path.StartsWith(link + "/", StringComparison.Ordinal))
                return "/private" + path;
        }
        return path;
    }

    private static IOException NativeFailure() => new("opened-handle verification failed: errno=" + Marshal.GetLastPInvokeError());

    // fstat of a handle the caller already opened. Never disposes that handle and never replaces the path.
    public override string? Untrusted(SafeFileHandle handle, out FilesystemIdentity identity)
    {
        identity = default;
        if (handle.IsClosed || handle.IsInvalid)
            return "unreadable-link-count";
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            if (FStat(handle.DangerousGetHandle().ToInt32(), out var stat) != 0)
                return "unreadable-link-count";
            if (stat.Kind != SIfReg)
                return "not-regular";
            if (stat.Links != 1)
                return "multiple-links";
            if (stat.Uid != GetEuid())
                return "foreign-owner";
            identity = stat.Identity;
            return identity.IsBound ? null : "unbound-identity";
        }
        finally
        {
            if (added)
                handle.DangerousRelease();
        }
    }

    public override void ReplaceSameVolumeFile(string source, string destination)
    {
        if (Rename(source, destination) == 0)
            return;
        throw new IOException("atomic cache replacement failed: " + Marshal.GetLastPInvokeError());
    }
}
