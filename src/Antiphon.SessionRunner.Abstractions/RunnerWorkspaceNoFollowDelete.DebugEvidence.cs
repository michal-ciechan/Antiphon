using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

internal static partial class RunnerWorkspaceNoFollowDelete
{
    private const int CreateExclusive = 0x40 | 0x80;
    private const int NoFollowNonBlocking = 0x20000 | 0x80000 | 0x800;

    internal sealed class DebugEvidenceLease(SafeFileHandle file, string directory, string name,
        string directoryIdentity, string inode, uint uid) : IDisposable
    {
        internal void Verify()
        {
            var proof = ReadLinuxLeaf(directory);
            using var parent = OpenLinuxPath(directory);
            var fd = parent.DangerousGetHandle().ToInt32();
            var mount = ParentMount(fd, name, TempSweepNative.MountId);
            var current = LinuxMetadata(fd, name);
            CheckMount(fd, name, current, LinuxMetadata(fd).Device, mount, TempSweepNative.MountId);
            if (proof.Identity != directoryIdentity || LinuxMetadata(fd).Identity != directoryIdentity || current.Identity != inode
                || LinuxMetadata(file.DangerousGetHandle().ToInt32()) != current
                || !current.Regular || current.Uid != uid || current.Links != 1 || current.Permissions != 0x180
                || TempSweepNative.MountId(file.DangerousGetHandle().ToInt32(), "") != mount)
                throw new Refusal("debug_lease_unproven", directory);
        }

        internal void Exec(string path, string identity, string[] command)
        {
            using var directoryHandle = OpenLinuxPath(path);
            var directoryFd = directoryHandle.DangerousGetHandle().ToInt32();
            if (LinuxMetadata(directoryFd).Identity != identity)
                Changed(path);
            Verify();
            if (fchdir(directoryFd) != 0 || fcntl(file, 2, 0) != 0) // F_SETFD: keep the lease through exec.
                throw Failure("debug_evidence_exec_setup", path);

            var args = new IntPtr[command.Length + 1];
            var vector = Marshal.AllocHGlobal(args.Length * IntPtr.Size);
            try
            {
                for (var index = 0; index < command.Length; index++)
                    args[index] = Marshal.StringToCoTaskMemUTF8(command[index]);
                Marshal.Copy(args, 0, vector, args.Length);
                execvp(command[0], vector);
                throw Failure("debug_evidence_exec", command[0]);
            }
            finally
            {
                Marshal.FreeHGlobal(vector);
                foreach (var arg in args)
                    Marshal.FreeCoTaskMem(arg);
            }
        }

        public void Dispose() => file.Dispose();
    }

    internal static DebugEvidenceLease AcquireDebugEvidenceLease(string directory, string name, uint uid, bool exclusive, bool create)
    {
        if (create)
            TryCreateEvidenceDirectory(directory);
        var proof = ReadLinuxLeaf(directory);
        using var parent = OpenLinuxPath(directory);
        var fd = parent.DangerousGetHandle().ToInt32();
        var metadata = LinuxMetadata(fd);
        if (metadata.Identity != proof.Identity || metadata.Uid != uid || metadata.Permissions != 0x1c0)
            throw new Refusal("debug_lease_unproven", directory);

        var flags = NoFollowNonBlocking | (create ? 2 : 0); // Create with O_RDWR, otherwise inspect with O_RDONLY.
        var raw = create ? openatCreate(fd, name, flags | CreateExclusive, 0x180) : -1;
        if (!create || raw < 0 && Marshal.GetLastPInvokeError() == 17) // EEXIST
            raw = openat(fd, name, flags);
        if (raw < 0)
            throw new Refusal("debug_lease_unproven", directory);

        using var temporary = new SafeFileHandle((IntPtr)raw, true);
        var listed = LinuxMetadata(fd, name);
        if (!listed.Regular || listed.Links != 1 || listed.Uid != uid || listed.Permissions != 0x180
            || listed != LinuxMetadata(raw) || TempSweepNative.MountId(raw, "") != proof.Mount)
            throw new Refusal("debug_lease_unproven", directory);
        if (flock(temporary, (exclusive ? 2 : 1) | 4) != 0) // LOCK_NB
            throw new Refusal(Marshal.GetLastPInvokeError() == 11 ? "debug_lease_busy" : "debug_lease_unproven", directory);

        var lease = new DebugEvidenceLease(new SafeFileHandle((IntPtr)raw, true), directory, name, proof.Identity, listed.Identity, uid);
        temporary.SetHandleAsInvalid();
        try
        {
            lease.Verify();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static bool TryCreateEvidenceDirectory(string path)
    {
        using var parent = OpenLinuxPath(Path.GetDirectoryName(path)!);
        if (mkdirat(parent, Path.GetFileName(path), 0x1c0) == 0) // 0700
            return true;
        var error = Marshal.GetLastPInvokeError();
        return error == 17 ? false : throw Failure("mkdir", path, error);
    }

    internal static byte[] ReadOwnedRegularFile(string path, LinuxLeaf leaf, string name, uint uid, int limit)
    {
        using var parent = OpenLinuxPath(path);
        var fd = parent.DangerousGetHandle().ToInt32();
        var directory = LinuxMetadata(fd);
        if (directory.Identity != leaf.Identity || directory.Uid != uid || TempSweepNative.MountId(fd, "") != leaf.Mount)
            Changed(path);
        var listed = LinuxMetadata(fd, name);
        CheckMount(fd, name, listed, directory.Device, leaf.Mount, TempSweepNative.MountId);
        if (!listed.Regular || listed.Links != 1 || listed.Uid != uid || listed.Size < 1 || listed.Size > limit)
            throw new Refusal("debug_marker_unproven", path);
        using var file = OpenLinuxEntry(fd, name);
        var raw = file.DangerousGetHandle().ToInt32();
        if (LinuxMetadata(raw) != listed || TempSweepNative.MountId(raw, "") != leaf.Mount)
            Changed(path);
        using var stream = new FileStream(file, FileAccess.Read);
        var bytes = new byte[(int)listed.Size + 1];
        var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (length != listed.Size || LinuxMetadata(raw) != listed || LinuxMetadata(fd, name) != listed
            || ReadLinuxLeaf(path) != leaf)
            Changed(path);
        return bytes[..length];
    }

    internal static void WriteDebugMarker(string path, LinuxLeaf leaf, string name, uint uid, byte[] contents)
    {
        using var parent = OpenLinuxPath(path);
        var fd = parent.DangerousGetHandle().ToInt32();
        var directory = LinuxMetadata(fd);
        if (directory.Identity != leaf.Identity || directory.Uid != uid || TempSweepNative.MountId(fd, "") != leaf.Mount)
            Changed(path);
        var raw = openatCreate(fd, name, 1 | NoFollowNonBlocking | CreateExclusive, 0x180);
        if (raw < 0)
            throw Failure("create_marker", path);
        using var handle = new SafeFileHandle((IntPtr)raw, true);
        using var stream = new FileStream(handle, FileAccess.Write);
        stream.Write(contents);
        stream.Flush(flushToDisk: true);
    }

    internal static IReadOnlyList<string> ListDebugEvidenceNames(string path, LinuxLeaf proof, string? after,
        int limit, CancellationToken ct)
    {
        using var directory = OpenLinuxPath(path);
        var fd = directory.DangerousGetHandle().ToInt32();
        if (LinuxMetadata(fd).Identity != proof.Identity || TempSweepNative.MountId(fd, "") != proof.Mount)
            Changed(path);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd/" + fd, "*", ListOnly))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            if (name.Contains('\ufffd', StringComparison.Ordinal))
                throw new Refusal("debug_name_encoding_unproven", path);
            if (after is not null && string.CompareOrdinal(name, after) <= 0)
                continue;

            names.Add(name);
            if (names.Count > limit)
                names.Remove(names.Max!);
        }
        return names.ToArray();
    }

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int openatCreate(int fd, string path, int flags, uint mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int mkdirat(SafeFileHandle fd, string path, uint mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(SafeFileHandle fd, int operation);

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(SafeFileHandle fd, int operation, int value);

    [DllImport("libc", SetLastError = true)]
    private static extern int fchdir(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int execvp(string program, IntPtr argv);
}
