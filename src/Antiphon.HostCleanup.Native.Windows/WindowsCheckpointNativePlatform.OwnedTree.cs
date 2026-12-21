using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.HostCleanup.Checkpoints;

public sealed partial class WindowsCheckpointNativePlatform
{
    internal override (long Entries, long Bytes) DeleteOwnedTree(string authority, FilesystemIdentity authorityIdentity,
        string? container, string name, FilesystemIdentity expected, CheckpointTreeProof? proof,
        Action<string>? verified, Func<string, ulong, ulong>? mountId) =>
        DeleteOwnedTreeWindows(authority, authorityIdentity, container, name, expected, proof, verified);

    private static (long Entries, long Bytes) DeleteOwnedTreeWindows(string authority, FilesystemIdentity authorityIdentity,
        string? container, string name, FilesystemIdentity expected, CheckpointTreeProof? proof, Action<string>? verified)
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

    private static IOException MountCrossing(string path) => new("anchored-mount-crossing: " + path);

    private static void RequireProof(SafeFileHandle handle, long size, string expected)
    {
        if (size is < 1 or > 65536) throw new IOException("registration Git pointer size changed");
        var bytes = new byte[(int)size + 1];
        var read = RandomAccess.Read(handle, bytes, 0);
        if (read != size || Encoding.UTF8.GetString(bytes, 0, read) != expected)
            throw new IOException("registration Git pointer changed");
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDirectoryInformation(SafeFileHandle handle, int informationClass, IntPtr buffer, uint size);
}
