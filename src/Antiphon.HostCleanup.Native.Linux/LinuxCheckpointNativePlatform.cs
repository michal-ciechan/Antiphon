using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.HostCleanup.Checkpoints;

// Linux: statx, openat/unlinkat nofollow walks, /proc for process, boot, holder and descriptor paths.
// Moved unchanged from the combined CheckpointNativeIo (docs/native-platforms.md).
[SupportedOSPlatform("linux")]
public sealed partial class LinuxCheckpointNativePlatform : CheckpointNativePlatform
{
    public override CheckpointPlatform Platform => CheckpointPlatform.Linux;

    public override (long Token, char State) StartToken(int pid, Process process)
    {
        // /proc starttime is a kernel generation in clock ticks since boot. Unlike
        // Process.StartTime's UTC conversion it is byte-stable across observers.
        var stat = LinuxProcFile.ReadAllText($"/proc/{pid}/stat");
        var endName = stat.LastIndexOf(')');
        if (endName < 0 || endName + 2 >= stat.Length)
            throw new IOException("invalid proc stat");
        var fields = stat[(endName + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length <= 19 || fields[0].Length != 1
            || !long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            throw new IOException("invalid proc starttime");
        return (start, fields[0][0]);
    }

    public override string BootId() => File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();

    public override string PidNamespace() => new FileInfo("/proc/self/ns/pid").LinkTarget ?? "unknown";

    public override uint Owner() => GetEuid();

    public override int CreateExclusiveDirectory(string path)
    {
        var unix = MakeUnix(path, 448);
        return unix == 0 ? 0 : Marshal.GetLastPInvokeError();
    }

    public override void DeleteAnchored(string path, FilesystemIdentity expectedEntry, bool directory)
    {
        var parent = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(parent) || !AnchoredDelete.EntryNameSafe(windows: false, name))
            throw new IOException("anchored-path-unsafe");
        // O_DIRECTORY|O_NOFOLLOW|O_CLOEXEC. A swapped symlink fails here and is not deleted.
        var fd = OpenNative(parent, 0x10000 | 0x20000 | 0x80000);
        if (fd < 0) throw new IOException("anchored-open-failed: errno=" + Marshal.GetLastPInvokeError());
        try
        {
            if (Statx(fd, "", 0x1000, 0x3CF, out var parentStat) != 0 || (parentStat.Mask & 0x3CF) != 0x3CF)
                throw new IOException("anchored-parent-stat-failed: errno=" + Marshal.GetLastPInvokeError());
            if (Statx(fd, name, 0x100, 0x3CF | 0x800, out var entry) != 0 || (entry.Mask & 0x3CF) != 0x3CF)
                throw new IOException("anchored-entry-stat-failed: errno=" + Marshal.GetLastPInvokeError());
            var entryIdentity = IdentityFromLinux(entry);
            var entryKind = entry.Mode & 0xF000;
            if (!AnchoredDelete.Allowed(true, (parentStat.Mode & 0xF000) == 0x4000, false, expectedEntry, entryIdentity, entryKind == 0xA000))
                throw new IOException("anchored-identity-mismatch");
            if (UnlinkAt(fd, name, directory ? 0x200 : 0) != 0)
                throw new IOException("anchored-unlink-failed: errno=" + Marshal.GetLastPInvokeError());
        }
        finally { _ = CloseNative(fd); }
    }

    private static FilesystemIdentity IdentityFromLinux(LinuxStatx stat)
    {
        var created = (stat.Mask & 0x800) != 0 ? stat.BtimeSec * 1_000_000_000 + stat.BtimeNsec : 0;
        return new FilesystemIdentity(((ulong)stat.DevMajor << 32) | stat.DevMinor, stat.Inode, created);
    }

    public override CheckpointStat Stat(string path, bool portable = false)
    {
        if (!portable)
        {
            try
            {
                // TYPE MODE NLINK UID MTIME CTIME INO SIZE, with no followed symlinks.
                const uint mask = 0x3CF;
                if (Statx(-100, path, 0x100, mask | 0x800, out var stat) != 0)
                    return new(Marshal.GetLastPInvokeError() is 2 or 20 ? "absent" : "unknown", 0, 0, 0, 0, 0);
                if ((stat.Mask & mask) != mask) return new("unknown", 0, 0, 0, 0, 0);
                var kind = (stat.Mode & 0xF000) switch { 0x8000 => "file", 0x4000 => "directory", 0xA000 => "symlink", _ => "other" };
                var created = (stat.Mask & 0x800) != 0 ? stat.BtimeSec * 1_000_000_000 + stat.BtimeNsec : 0;
                return new(kind, ((ulong)stat.DevMajor << 32) | stat.DevMinor, stat.Inode, (long)stat.Size,
                    stat.MtimeSec * 1_000_000_000 + stat.MtimeNsec, stat.CtimeSec * 1_000_000_000 + stat.CtimeNsec,
                    stat.Mode, stat.Links, stat.Uid, created);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }
        return PortableStat(path);
    }

    // A miss leaves the stall text unchanged. The scan is synchronous and bounded so the
    // refusal path does not queue thread-pool work, and it skips this process: the reader
    // itself has the file open.
    public override string? Holder(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var self = Environment.ProcessId;
            var seen = 0;
            foreach (var entry in Directory.EnumerateDirectories("/proc"))
            {
                var name = Path.GetFileName(entry);
                if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == self) continue;
                if (++seen > 32) break;
                var fds = 0;
                IEnumerable<string> links;
                try { links = Directory.EnumerateFiles(Path.Combine(entry, "fd")); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var link in links)
                {
                    if (++fds > 64) break;
                    var buffer = new byte[4096];
                    var count = ReadLink(link, buffer, (nuint)buffer.Length);
                    if (count <= 0 || count >= buffer.Length) continue;
                    if (!string.Equals(Encoding.UTF8.GetString(buffer, 0, (int)count), full, StringComparison.Ordinal)) continue;
                    try
                    {
                        var comm = File.ReadAllText(Path.Combine(entry, "comm")).Trim();
                        if (comm.Length > 0) return comm;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    return name;
                }
            }
        }
        catch (Exception)
        { }
        return null;
    }

    public override ICheckpointReadHandle OpenRead(string path, CheckpointReadOpen request)
    {
        var fd = OpenNative(path, request.UnixFlags);
        if (fd < 0) throw NativeFailure();
        return new NativeHandle(new SafeFileHandle((IntPtr)fd, ownsHandle: true));
    }

    // Linux FileStream.ReadAsync on a non-overlapped fd queues blocking I/O on the pool.
    // The reader already owns a dedicated thread, so execute that syscall inline instead.
    private sealed class LinuxReadStream(SafeFileHandle handle) : FileStream(handle, FileAccess.Read)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
    }

    private sealed class NativeHandle(SafeFileHandle handle) : ICheckpointReadHandle
    {
        public Stream OpenStream() => new LinuxReadStream(handle);
        public void Dispose() => handle.Dispose();
        public CheckpointHandleStat Inspect()
        {
            var fd = handle.DangerousGetHandle().ToInt32();
            if (Statx(fd, "", 0x1000, 0x205, out var stat) != 0 || (stat.Mask & 0x205) != 0x205) throw NativeFailure();
            var buffer = new byte[32768];
            var count = ReadLink("/proc/self/fd/" + fd, buffer, (nuint)buffer.Length);
            if (count <= 0 || count >= buffer.Length) throw NativeFailure();
            return new((stat.Mode & 0xF000) == 0x8000, stat.Links, stat.Size, Encoding.UTF8.GetString(buffer, 0, (int)count));
        }
    }

    private static IOException NativeFailure() => new("opened-handle verification failed: errno=" + Marshal.GetLastPInvokeError());

    // fstat of a handle the caller already opened. Never disposes that handle and never replaces the path.
    public override string? Untrusted(SafeFileHandle handle, out FilesystemIdentity identity)
    {
        identity = default;
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            const uint mask = 0x010F; // STATX_TYPE | STATX_MODE | STATX_NLINK | STATX_UID | STATX_INO
            const uint birthTime = 0x0800;
            if (Statx(handle.DangerousGetHandle().ToInt32(), "", 0x1000, mask | birthTime, out var stat) != 0
                || (stat.Mask & mask) != mask)
                return "unreadable-link-count";
            if ((stat.Mode & 0xF000) != 0x8000)
                return "not-regular";
            if (stat.Links != 1)
                return "multiple-links";
            if (stat.Uid != GetEuid())
                return "foreign-owner";
            identity = IdentityFromLinux(stat);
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
        if (RenameFile(source, destination) == 0)
            return;
        throw new IOException("atomic cache replacement failed: " + Marshal.GetLastPInvokeError());
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(80)] public long BtimeSec;
        [FieldOffset(88)] public uint BtimeNsec;
        [FieldOffset(96)] public long CtimeSec;
        [FieldOffset(104)] public uint CtimeNsec;
        [FieldOffset(112)] public long MtimeSec;
        [FieldOffset(120)] public uint MtimeNsec;
        [FieldOffset(136)] public uint DevMajor;
        [FieldOffset(140)] public uint DevMinor;
        [FieldOffset(144)] public ulong MountId;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)] private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStatx stat);
    [DllImport("libc", EntryPoint = "geteuid")] private static extern uint GetEuid();
    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)] private static extern int MakeUnix(string path, uint mode);
    [DllImport("libc", EntryPoint = "open", SetLastError = true)] private static extern int OpenNative(string path, int flags);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)] private static extern int CloseNative(int fd);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)] private static extern int UnlinkAt(int dirfd, string pathname, int flags);
    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)] private static extern nint ReadLink(string path, byte[] buffer, nuint size);
    [DllImport("libc", EntryPoint = "rename", SetLastError = true)] private static extern int RenameFile(string source, string destination);
}
