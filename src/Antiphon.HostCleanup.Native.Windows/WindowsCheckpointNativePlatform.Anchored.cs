using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.HostCleanup.Checkpoints;

public sealed partial class WindowsCheckpointNativePlatform
{
    public override IReadOnlyList<AnchoredChild> ListAnchored(string directory) => ListAnchoredWindows(directory);

    public override void UnlinkAnchored(string directory, string name, bool directoryEntry, ulong device, ulong inode) =>
        UnlinkAnchoredWindows(directory, name, directoryEntry, device, inode);

    public override void TruncateAnchored(string directory, string name, long length)
    {
        if (length < 0) throw new IOException("anchored-path-unsafe");
        TruncateAnchoredWindows(directory, name, length);
    }

    private static Exception AnchoredWin32(string what, int error) =>
        error == 5
            ? new UnauthorizedAccessException(what + ": win32=" + error)
            : new IOException(what + ": win32=" + error);

    private static Exception AnchoredNtStatus(int status)
    {
        var message = "anchored-entry-open-failed: status=0x" + status.ToString("X8");
        var code = unchecked((uint)status);
        // OBJECT_NAME_NOT_FOUND, OBJECT_PATH_NOT_FOUND, ACCESS_DENIED, CANNOT_DELETE.
        if (code is 0xC0000034u or 0xC000003Au) return new FileNotFoundException(message);
        if (code is 0xC0000022u or 0xC0000121u) return new UnauthorizedAccessException(message);
        return new IOException(message);
    }

    private IReadOnlyList<AnchoredChild> ListAnchoredWindows(string directory)
    {
        using var handle = OpenNoFollowChainWindows(directory);
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity)
            throw new IOException("anchored-open-failed: win32=" + Marshal.GetLastPInvokeError());
        var final = buffer.ToString();
        if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) final = @"\\" + final[8..];
        else if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final[4..];
        var children = new List<AnchoredChild>();
        foreach (var info in new DirectoryInfo(final).EnumerateFileSystemInfos())
        {
            if (!AnchoredDelete.IncludeListedName(windows: true, info.Name)) continue;
            var attributes = info.Attributes;
            string kind;
            long size = 0;
            if ((attributes & FileAttributes.ReparsePoint) != 0) kind = "symlink";
            else if ((attributes & FileAttributes.Directory) != 0) kind = "directory";
            else
            {
                kind = "file";
                size = info is FileInfo file ? file.Length : 0;
            }
            children.Add(new AnchoredChild(info.Name, kind, size));
        }
        return children;
    }

    private void UnlinkAnchoredWindows(string directory, string name, bool directoryEntry, ulong device, ulong inode)
    {
        if (!AnchoredDelete.EntryNameSafe(windows: true, name) || name is "." or "..")
            throw new IOException("anchored-path-unsafe");
        using var parent = OpenNoFollowChainWindows(directory);
        // OPEN_REPARSE_POINT, and FILE_DIRECTORY_FILE only for a real directory.
        // A leaf omits FILE_NON_DIRECTORY_FILE so the reparse entry itself is removed.
        uint options = 0x20 | 0x00200000 | (directoryEntry ? 0x1u : 0u);
        SafeFileHandle child;
        try { child = OpenChild(parent, name, options, 0x00110080); }
        catch (FileNotFoundException) when (!directoryEntry) { return; }
        using (child)
        {
            if (!GetFileInformationByHandle(child, out var info))
                throw AnchoredWin32("anchored-entry-stat-failed", Marshal.GetLastPInvokeError());
            if (inode != 0)
            {
                var index = ((ulong)info.IndexHigh << 32) | info.IndexLow;
                if (info.Volume != device || index != inode)
                    throw new IOException("anchored-identity-changed");
            }
            var reparse = (info.Attributes & 0x400u) != 0;
            var isDirectory = (info.Attributes & 0x10u) != 0 && !reparse;
            if (directoryEntry)
            {
                if (!isDirectory) throw new IOException("anchored-not-directory");
            }
            else if (isDirectory) throw new IOException("anchored-not-leaf");
            var disposition = new FileDisposition { DeleteFile = true };
            if (!SetFileInformationByHandle(child, 4, ref disposition, Marshal.SizeOf<FileDisposition>()))
            {
                var error = Marshal.GetLastPInvokeError();
                if (!directoryEntry && error is 2 or 3) return;
                throw AnchoredWin32("anchored-unlink-failed", error);
            }
        }
    }

    private void TruncateAnchoredWindows(string directory, string name, long length)
    {
        if (!AnchoredDelete.EntryNameSafe(windows: true, name) || name is "." or "..")
            throw new IOException("anchored-path-unsafe");
        using var parent = OpenNoFollowChainWindows(directory);
        // Share 0 matches the base FileShare.None truncate open.
        // GENERIC_READ|GENERIC_WRITE|SYNCHRONIZE. Base FileAccess.Write went through
        // CreateFile, which maps SYNCHRONIZE in. GENERIC_READ stays so this handle
        // can read size and link count. FILE_SYNCHRONOUS_IO_NONALERT needs SYNCHRONIZE.
        var child = OpenChild(parent, name, 0x40 | 0x00200000 | 0x20, 0xC0000000 | 0x00100000, share: 0);
        FileStream? stream = null;
        try
        {
            if (!GetFileInformationByHandle(child, out var info))
                throw new IOException("anchored-entry-stat-failed: win32=" + Marshal.GetLastPInvokeError());
            var size = ((long)info.SizeHigh << 32) | info.SizeLow;
            if ((info.Attributes & 0x400u) != 0 || (info.Attributes & 0x10u) != 0 || length > size)
                throw new IOException("anchored-not-file");
            if (info.Links != 1)
                throw new AnchoredHardLinkException();
            stream = new FileStream(child, FileAccess.ReadWrite);
            stream.SetLength(length);
            stream.Flush(true);
        }
        finally
        {
            if (stream is null) child.Dispose();
            else stream.Dispose();
        }
    }

    private static SafeFileHandle OpenNoFollowChainWindows(string directory)
    {
        var root = Path.GetPathRoot(directory);
        if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(directory))
            throw new IOException("anchored-path-unsafe");
        const uint flags = 0x02000000 | 0x00200000;
        var handle = CreateFile(root, 0x80000000, 7, IntPtr.Zero, 3, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw AnchoredWin32("anchored-open-failed", error);
        }
        try
        {
            if (!DirectoryHandle(handle)) throw new IOException("anchored-open-failed");
            foreach (var component in directory[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (component is "." or ".." || !AnchoredDelete.EntryNameSafe(windows: true, component))
                    throw new IOException("anchored-path-unsafe");
                // GENERIC_READ | SYNCHRONIZE. Base opened this directory with CreateFile
                // GENERIC_READ, which maps SYNCHRONIZE in before NtCreateFile.
                // FILE_SYNCHRONOUS_IO_NONALERT requires that bit on the raw mask.
                var next = OpenChild(handle, component, 0x1 | 0x00200000 | 0x20, 0x80000000 | 0x00100000);
                if (!DirectoryHandle(next))
                {
                    next.Dispose();
                    throw new IOException("anchored-open-failed");
                }
                handle.Dispose();
                handle = next;
            }
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static bool DirectoryHandle(SafeFileHandle handle) =>
        GetFileInformationByHandle(handle, out var info)
        && (info.Attributes & 0x400u) == 0
        && (info.Attributes & 0x10u) != 0;

    private static SafeFileHandle OpenChild(SafeFileHandle parent, string name, uint options, uint access, uint share = 7)
    {
        var status = OpenChildStatus(parent, name, options, access, share, objectAttributes: 0x40, out var child);
        return child ?? throw AnchoredNtStatus(status);
    }

    // The handle is null exactly when the status is a failure.
    private static int OpenChildStatus(SafeFileHandle parent, string name, uint options, uint access, uint share,
        uint objectAttributes, out SafeFileHandle? child)
    {
        child = null;
        var buffer = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            Marshal.StructureToPtr(new UnicodeString
            {
                Length = (ushort)(name.Length * 2),
                MaximumLength = (ushort)((name.Length + 1) * 2),
                Buffer = buffer,
            }, unicode, false);
            var added = false;
            parent.DangerousAddRef(ref added);
            try
            {
                var attributes = new ObjectAttributes
                {
                    Length = Marshal.SizeOf<ObjectAttributes>(),
                    RootDirectory = parent.DangerousGetHandle(),
                    ObjectName = unicode,
                    Attributes = objectAttributes,
                };
                var status = NtCreateFile(out var handle, access, ref attributes, out _, IntPtr.Zero, 0, share, 1, options, IntPtr.Zero, 0);
                if (status >= 0) child = new SafeFileHandle(handle, ownsHandle: true);
                return status;
            }
            finally
            {
                if (added) parent.DangerousRelease();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(buffer);
        }
    }
}
