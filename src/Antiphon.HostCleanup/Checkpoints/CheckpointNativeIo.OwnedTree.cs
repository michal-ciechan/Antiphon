using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.HostCleanup.Checkpoints;

public sealed partial class CheckpointNativeIo
{
    internal sealed record TreeProof(string Name, FilesystemIdentity Identity, string Text, bool AllowAbsent);

    // Anchor both owned trees at an existing authority: the private checkout
    // parent or the common Git directory. A mount replacing even the first
    // child must match the retained authority's mount before it can be listed.
    internal (long Entries, long Bytes) DeleteOwnedTree(string authority, FilesystemIdentity authorityIdentity,
        string? container, string name, FilesystemIdentity expected, TreeProof? proof = null,
        Action<string>? verified = null, Func<string, ulong, ulong>? mountId = null)
    {
        if (OperatingSystem.IsLinux())
            return DeleteOwnedTreeLinux(authority, authorityIdentity, container, name, expected, proof, verified, mountId);
        if (OperatingSystem.IsWindows())
            return DeleteOwnedTreeWindows(authority, authorityIdentity, container, name, expected, proof, verified);
        throw new IOException("anchored-delete-unavailable");
    }

    private static (long Entries, long Bytes) DeleteOwnedTreeLinux(string authority, FilesystemIdentity authorityIdentity,
        string? container, string name, FilesystemIdentity expected, TreeProof? proof, Action<string>? verified,
        Func<string, ulong, ulong>? mountId)
    {
        using var root = new SafeFileHandle((IntPtr)OpenNoFollowChain(authority), ownsHandle: true);
        var rootStat = Inspect(root, authority);
        var mount = Mount(rootStat, authority);
        RequireDirectory(rootStat, authorityIdentity, mount, authority);
        using var intermediate = container is null ? null : OpenDirectory(root, container);
        var parent = intermediate ?? root;
        var parentPath = container is null ? authority : Path.Combine(authority, container);
        var parentStat = Inspect(parent, parentPath);
        RequireDirectory(parentStat, IdentityFromLinux(parentStat), mount, parentPath);
        var path = Path.Combine(parentPath, name);
        using var child = OpenDirectory(parent, name);
        RequireDirectory(Inspect(child, path), expected, mount, path);

        using var pointer = proof is null ? null : OpenProof(proof);
        verified?.Invoke(path);
        VerifyTree();
        if (pointer is not null) VerifyProof(pointer, proof!);
        var removed = proof is not null && pointer is null ? default : DeleteChildren(child, path, expected, VerifyTree, proof?.Name);
        if (pointer is not null)
        {
            var stat = VerifyProof(pointer, proof!);
            VerifyTree();
            Unlink(child, proof!.Name, Path.Combine(path, proof.Name), stat);
        }
        VerifyTree();
        DeleteDirectory(parent, name, child, path, expected);
        return removed;

        SafeFileHandle? OpenProof(TreeProof claim)
        {
            var fd = OpenAt(Descriptor(child), claim.Name, 0x20000 | 0x800 | 0x80000);
            if (fd < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (claim.AllowAbsent && error == 2) return null;
                throw AnchoredFailure("registration Git pointer open failed", error);
            }
            var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            try
            {
                VerifyProof(handle, claim);
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        LinuxStatx VerifyProof(SafeFileHandle handle, TreeProof claim)
        {
            var pointerPath = Path.Combine(path, claim.Name);
            var stat = Inspect(handle, pointerPath);
            var named = Inspect(child, pointerPath, claim.Name);
            if (KindFromMode(stat.Mode) != "file" || !claim.Identity.SameAs(IdentityFromLinux(stat))
                || Mount(stat, pointerPath) != mount || Mount(named, pointerPath) != mount
                || !claim.Identity.SameAs(IdentityFromLinux(named)))
                throw new IOException("registration Git pointer custody changed");
            RequireProof(handle, CheckedSize(stat.Size), claim.Text);
            return stat;
        }

        void VerifyTree()
        {
            RequireDirectory(Inspect(root, authority), authorityIdentity, mount, authority);
            if (container is not null)
                RequireDirectory(Inspect(root, parentPath, container), IdentityFromLinux(parentStat), mount, parentPath);
            RequireDirectory(Inspect(parent, path, name), expected, mount, path);
            RequireDirectory(Inspect(child, path), expected, mount, path);
        }

        (long Entries, long Bytes) DeleteChildren(SafeFileHandle directory, string directoryPath,
            FilesystemIdentity identity, Action verifyTree, string? skip = null, int depth = 0)
        {
            if (depth >= 128) throw new IOException("owned tree depth exceeded: " + directoryPath);
            RequireDirectory(Inspect(directory, directoryPath), identity, mount, directoryPath);
            // /proc/self/fd resolves the retained descriptor even if its old
            // pathname is now a different directory. Child opens are openat.
            var batch = new List<(string Leaf, string Full, LinuxStatx Stat)>();
            foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd/" + Descriptor(directory)))
            {
                var leaf = Path.GetFileName(entry);
                if (!AnchoredDelete.IncludeListedName(windows: false, leaf) || leaf == skip) continue;
                if (leaf.Contains('\uFFFD')) throw new IOException("unverifiable directory entry encoding");
                var full = Path.Combine(directoryPath, leaf);
                var listed = Inspect(directory, full, leaf);
                if (Mount(listed, full) != mount) throw MountCrossing(full);
                batch.Add((leaf, full, listed));
            }

            long entries = 0, bytes = 0;
            foreach (var (leaf, full, listed) in batch)
            {
                verifyTree();
                RequireDirectory(Inspect(directory, directoryPath), identity, mount, directoryPath);
                var kind = KindFromMode(listed.Mode);
                if (kind == "directory")
                {
                    var directoryIdentity = IdentityFromLinux(listed);
                    using var nested = OpenDirectory(directory, leaf);
                    VerifyNested();
                    var removed = DeleteChildren(nested, full, directoryIdentity, VerifyNested, depth: depth + 1);
                    entries += removed.Entries;
                    bytes += removed.Bytes;
                    VerifyNested();
                    DeleteDirectory(directory, leaf, nested, full, directoryIdentity);

                    void VerifyNested()
                    {
                        verifyTree();
                        RequireDirectory(Inspect(directory, full, leaf), directoryIdentity, mount, full);
                        RequireDirectory(Inspect(nested, full), directoryIdentity, mount, full);
                    }
                }
                else
                {
                    Unlink(directory, leaf, full, listed);
                    if (kind == "file") bytes += CheckedSize(listed.Size);
                }
                entries++;
            }
            return (entries, bytes);
        }

        void DeleteDirectory(SafeFileHandle directory, string leaf, SafeFileHandle retained, string full,
            FilesystemIdentity identity)
        {
            RequireDirectory(Inspect(retained, full), identity, mount, full);
            RequireDirectory(Inspect(directory, full, leaf), identity, mount, full);
            if (UnlinkAt(Descriptor(directory), leaf, 0x200) != 0)
                throw AnchoredFailure("anchored-directory-unlink-failed", Marshal.GetLastPInvokeError());
        }

        void Unlink(SafeFileHandle directory, string leaf, string full, LinuxStatx expectedLeaf)
        {
            var current = Inspect(directory, full, leaf);
            if (Mount(current, full) != mount) throw MountCrossing(full);
            if (!IdentityFromLinux(expectedLeaf).SameAs(IdentityFromLinux(current)) || current.Mode != expectedLeaf.Mode)
                throw new IOException("anchored-identity-changed: " + full);
            if (UnlinkAt(Descriptor(directory), leaf, 0) != 0)
                throw AnchoredFailure("anchored-unlink-failed", Marshal.GetLastPInvokeError());
        }

        ulong Mount(LinuxStatx stat, string path) =>
            mountId?.Invoke(path, stat.MountId) ?? stat.MountId;

        void RequireDirectory(LinuxStatx stat, FilesystemIdentity identity, ulong mount, string path)
        {
            if (Mount(stat, path) != mount) throw MountCrossing(path);
            if (KindFromMode(stat.Mode) != "directory" || !identity.SameAs(IdentityFromLinux(stat)))
                throw new IOException("anchored-identity-changed: " + path);
        }
    }

    private static IOException MountCrossing(string path) => new("anchored-mount-crossing: " + path);

    private static int Descriptor(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();

    private static SafeFileHandle OpenDirectory(SafeFileHandle parent, string name)
    {
        if (!AnchoredDelete.IncludeListedName(windows: false, name))
            throw new IOException("anchored-name-refused");
        var fd = OpenAt(Descriptor(parent), name, LinuxDirectoryNoFollow);
        return fd >= 0 ? new SafeFileHandle((IntPtr)fd, ownsHandle: true)
            : throw AnchoredFailure("anchored-open-failed", Marshal.GetLastPInvokeError());
    }

    private static LinuxStatx Inspect(SafeFileHandle directory, string path, string? name = null)
    {
        const uint identity = 0x3CF, birthTime = 0x800, mountId = 0x1000;
        const int noFollowOrAutomount = 0x100 | 0x800, emptyPath = 0x1000;
        if (Statx(Descriptor(directory), name ?? "", name is null ? emptyPath : noFollowOrAutomount,
                identity | birthTime | mountId, out var stat) != 0)
            throw AnchoredFailure("anchored-entry-stat-failed: " + path, Marshal.GetLastPInvokeError());
        if ((stat.Mask & identity) != identity)
            throw new IOException("anchored-identity-unavailable: " + path);
        if ((stat.Mask & mountId) == 0 || stat.MountId == 0)
        {
            if (name is null)
                stat.MountId = ReadMountId(directory, path);
            else
            {
                // Older kernels lack STATX_MNT_ID. Open the entry itself, including
                // a symlink, and verify that fdinfo describes the statted object.
                const int pathOnlyNoFollow = 0x200000 | 0x20000 | 0x80000;
                var fd = OpenAt(Descriptor(directory), name, pathOnlyNoFollow);
                if (fd < 0) throw AnchoredFailure("anchored-entry-open-failed", Marshal.GetLastPInvokeError());
                using var entry = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                if (Statx(fd, "", emptyPath, identity | birthTime, out var opened) != 0
                    || (opened.Mask & identity) != identity || !IdentityFromLinux(stat).SameAs(IdentityFromLinux(opened))
                    || stat.Mode != opened.Mode)
                    throw new IOException("anchored-identity-changed: " + path);
                stat.MountId = ReadMountId(entry, path);
            }
        }
        return stat;
    }

    private static ulong ReadMountId(SafeFileHandle handle, string path)
    {
        const string key = "mnt_id:";
        foreach (var line in File.ReadLines("/proc/self/fdinfo/" + Descriptor(handle)))
            if (line.StartsWith(key, StringComparison.Ordinal)
                && ulong.TryParse(line.AsSpan(key.Length).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && id != 0)
                return id;
        throw new IOException("anchored-mount-unavailable: " + path);
    }

    private static void RequireProof(SafeFileHandle handle, long size, string expected)
    {
        if (size is < 1 or > 65536) throw new IOException("registration Git pointer size changed");
        var bytes = new byte[(int)size + 1];
        var read = RandomAccess.Read(handle, bytes, 0);
        if (read != size || Encoding.UTF8.GetString(bytes, 0, read) != expected)
            throw new IOException("registration Git pointer changed");
    }

    private static (long Entries, long Bytes) DeleteOwnedTreeWindows(string authority, FilesystemIdentity authorityIdentity,
        string? container, string name, FilesystemIdentity expected, TreeProof? proof, Action<string>? verified)
    {
        using var root = OpenNoFollowChainWindows(authority);
        RequireWindows(InspectWindows(root), authorityIdentity, directory: true);
        using var intermediate = container is null ? null : OpenOwnedWindows(root, container, deletable: false);
        var parent = intermediate ?? root;
        var parentInfo = InspectWindows(parent);
        if (!parentInfo.Directory || parentInfo.Identity.Volume != authorityIdentity.Volume)
            throw MountCrossing(authority);
        using var directory = OpenOwnedWindows(parent, name);
        RequireWindows(InspectWindows(directory), expected, directory: true);
        if (expected.Volume != authorityIdentity.Volume) throw MountCrossing(authority);
        using var pointer = OpenProof();
        verified?.Invoke(container is null ? Path.Combine(authority, name) : Path.Combine(authority, container, name));
        var removed = proof is not null && pointer is null ? default : DeleteChildren(directory, expected, proof?.Name);
        if (pointer is not null)
        {
            var info = InspectWindows(pointer);
            RequireWindows(info, proof!.Identity, directory: false, regular: true);
            RequireProof(pointer, info.Size, proof.Text);
            RemoveWindows(pointer);
            pointer.Dispose();
        }
        RequireWindows(InspectWindows(directory), expected, directory: true);
        RemoveWindows(directory);
        return removed;

        SafeFileHandle? OpenProof()
        {
            if (proof is null) return null;
            SafeFileHandle? handle = null;
            try
            {
                handle = OpenOwnedWindows(directory, proof.Name, readable: true);
                var info = InspectWindows(handle);
                RequireWindows(info, proof.Identity, directory: false, regular: true);
                RequireProof(handle, info.Size, proof.Text);
                var admitted = handle;
                handle = null;
                return admitted;
            }
            catch (FileNotFoundException) when (proof.AllowAbsent) { return null; }
            finally { handle?.Dispose(); }
        }

        (long Entries, long Bytes) DeleteChildren(SafeFileHandle parentHandle, FilesystemIdentity identity,
            string? skip = null, int depth = 0)
        {
            if (depth >= 128) throw new IOException("owned tree depth exceeded");
            RequireWindows(InspectWindows(parentHandle), identity, directory: true);
            long entries = 0, bytes = 0;
            foreach (var (leaf, listedIdentity, directoryEntry) in ListWindowsOwned(parentHandle, identity.Volume))
            {
                if (string.Equals(leaf, skip, StringComparison.OrdinalIgnoreCase)) continue;
                RequireWindows(InspectWindows(parentHandle), identity, directory: true);
                using var item = OpenOwnedWindows(parentHandle, leaf);
                var current = InspectWindows(item);
                RequireWindows(current, listedIdentity, directoryEntry);
                if (current.Directory)
                {
                    var removed = DeleteChildren(item, current.Identity, depth: depth + 1);
                    entries += removed.Entries;
                    bytes += removed.Bytes;
                    RequireWindows(InspectWindows(item), current.Identity, directory: true);
                }
                RemoveWindows(item);
                entries++;
                if (!current.Directory && !current.Reparse) bytes += current.Size;
            }
            return (entries, bytes);
        }
    }

    private static SafeFileHandle OpenOwnedWindows(SafeFileHandle parent, string name, bool deletable = true,
        bool readable = false)
    {
        if (!AnchoredDelete.IncludeListedName(windows: true, name))
            throw new IOException("anchored-name-refused");
        // No delete sharing pins this name while descendants are listed and removed.
        const uint openReparse = 0x00200000, synchronous = 0x20, listOrRead = 1, readAttributes = 0x80;
        const uint synchronize = 0x00100000, delete = 0x10000;
        return OpenChild(parent, name, openReparse | synchronous,
            synchronize | readAttributes | (deletable ? delete : 0) | listOrRead,
            share: readable ? 1u : 3u);
    }

    private readonly record struct OwnedWindowsInfo(FilesystemIdentity Identity, bool Directory, bool Reparse, long Size);

    private static OwnedWindowsInfo InspectWindows(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)
            || !GetFileInformationByHandleEx(handle, FileBasicInformation, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
            throw AnchoredWin32("anchored-entry-stat-failed", Marshal.GetLastPInvokeError());
        var identity = new FilesystemIdentity(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow,
            FileTimeToUnixNs(basic.CreationTime));
        var reparse = (info.Attributes & 0x400u) != 0;
        return new(identity, (info.Attributes & 0x10u) != 0 && !reparse, reparse, ((long)info.SizeHigh << 32) | info.SizeLow);
    }

    private static void RequireWindows(OwnedWindowsInfo info, FilesystemIdentity expected, bool directory, bool regular = false)
    {
        if (!expected.SameAs(info.Identity) || info.Directory != directory || (regular && info.Reparse))
            throw new IOException("anchored-identity-changed");
    }

    private static void RemoveWindows(SafeFileHandle handle)
    {
        var disposition = new FileDisposition { DeleteFile = true };
        if (!SetFileInformationByHandle(handle, 4, ref disposition, Marshal.SizeOf<FileDisposition>()))
            throw AnchoredWin32("anchored-unlink-failed", Marshal.GetLastPInvokeError());
    }

    private static List<(string Name, FilesystemIdentity Identity, bool Directory)> ListWindowsOwned(SafeFileHandle handle, ulong volume)
    {
        const int fileIdBothDirectoryInfo = 10, noMoreFiles = 18, nameOffset = 104, bufferSize = 65536;
        var entries = new List<(string, FilesystemIdentity, bool)>();
        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            while (GetDirectoryInformation(handle, fileIdBothDirectoryInfo, buffer, bufferSize))
            {
                var offset = 0;
                while (true)
                {
                    var entry = IntPtr.Add(buffer, offset);
                    var next = Marshal.ReadInt32(entry);
                    var nameBytes = Marshal.ReadInt32(entry, 60);
                    if (nameBytes <= 0 || nameBytes % 2 != 0 || nameBytes > bufferSize - offset - nameOffset)
                        throw new IOException("unverifiable directory entry");
                    var name = Marshal.PtrToStringUni(IntPtr.Add(entry, nameOffset), nameBytes / 2)!;
                    if (AnchoredDelete.IncludeListedName(windows: true, name))
                    {
                        var attributes = Marshal.ReadInt32(entry, 56);
                        if ((attributes & 0x410) == 0x410) throw MountCrossing(name);
                        var id = unchecked((ulong)Marshal.ReadInt64(entry, 96));
                        var created = FileTimeToUnixNs(Marshal.ReadInt64(entry, 8));
                        entries.Add((name, new(volume, id, created), (attributes & 0x410) == 0x10));
                    }
                    if (next == 0) break;
                    if (next < nameOffset + nameBytes || next > bufferSize - offset - nameOffset)
                        throw new IOException("unverifiable directory entry offset");
                    offset += next;
                }
            }
            var error = Marshal.GetLastPInvokeError();
            if (error != noMoreFiles) throw AnchoredWin32("anchored-enumeration-failed", error);
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return entries;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDirectoryInformation(SafeFileHandle handle, int informationClass, IntPtr buffer, uint size);
}
