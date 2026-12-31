using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.HostCleanup.Checkpoints;

// Windows: CreateFile/NtCreateFile handles, NTFS file ids, owner-only DACLs, overlapped reads.
// Moved unchanged from the combined CheckpointNativeIo (docs/native-platforms.md).
// holder: names another process holding a path open (Restart Manager, in Antiphon.HostCleanup.Diagnostics).
[SupportedOSPlatform("windows")]
public sealed partial class WindowsCheckpointNativePlatform(Func<string, string?>? holder = null) : CheckpointNativePlatform
{
    public override CheckpointPlatform Platform => CheckpointPlatform.Windows;

    private const string BootFormat = "yyyyMMddHHmm";

    public override string BootId()
    {
        // The kernel's recorded boot time (CIM's LastBootUpTime). Now minus uptime drifted
        // with every clock slew (29 s after 20 days), so earlier markers read as foreign.
        var info = new byte[48];
        var status = NtQuerySystemInformation(SystemTimeOfDayInformation, info, info.Length, out _);
        if (status != 0)
            throw new InvalidOperationException($"boot time query failed: 0x{status:X8}");
        return DateTime.FromFileTimeUtc(BitConverter.ToInt64(info, 0))
            .ToString(BootFormat, CultureInfo.InvariantCulture);
    }

    private const int SystemTimeOfDayInformation = 3;

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, byte[] info, int length, out int returned);

    public override string PidNamespace() => "windows-local";
    public override uint Owner() => WindowsOwner();

    public override string? Holder(string path)
    {
        try { return holder?.Invoke(path); }
        catch (Exception) { return null; }
    }

    // Windows: one direct attribute read (GetFileAttributesExW, which does not follow the entry). Success means the
    // name exists as a file or a directory, which is what the pair answers; not-found (2, 3) means both say absent.
    // Any other failure, a trailing separator, or a relative, UNC, device (\\?\, \\.\, \??\) or long path takes the
    // pair itself, so the BCL keeps its FindFirstFile fallback and long-path handling. SafeDelete asks this for
    // `.git` at every ancestor of a write (FindOwner): the pair made two failing opens per level (group-110 round 27).
    public override bool Exists(string path)
    {
        if (path.Length is > 0 and < 248 && Path.IsPathFullyQualified(path)
            && path[0] != '\\' && !path.Contains('\0')
            && !Path.EndsInDirectorySeparator(path))
        {
            if (GetFileAttributesExW(path, 0, out _))
                return true;
            if (Marshal.GetLastPInvokeError() is 2 or 3)
                return false;
        }
        return Directory.Exists(path) || File.Exists(path);
    }
    public override string? LinkTarget(string path)
    {
        // Only a reparse point has a link target. On Windows one attribute read (GetFileAttributesExW, which does not
        // follow the entry) answers every other entry without the two reparse-point opens below. It is called
        // directly: File.GetAttributes falls back to the parent directory's FindFirstFile entry on access denied or a
        // sharing violation (a delete-pending file, a share-none holder), where the two opens below throw. Any
        // failure of the direct read, or a trailing separator that could resolve through a junction, takes the full
        // path as before.
        if (!Path.EndsInDirectorySeparator(path)
            && GetFileAttributesExW(path, 0, out var data) && (data.Attributes & (uint)FileAttributes.ReparsePoint) == 0)
            return null;
        return new DirectoryInfo(path).LinkTarget ?? new FileInfo(path).LinkTarget;
    }

    // Windows, one direct no-follow read (GetFileAttributesExW) where PlainlyNotReparsePoint would read, and two more
    // answers from it (group-110 round 29; a write check walks every ancestor of a new file):
    // - not found (2, 3): nothing is at the name, so LinkTarget's opens and Attributes fail too, which a link check
    //   catches as "not a link". Only names Exists reads directly take it (fully qualified, no leading backslash, no
    //   trailing separator, short); any other failure is no answer.
    // - a drive root (`C:\`), which PlainlyNotReparsePoint declines for its separator: the root is the whole path, so
    //   nothing past the separator can be followed, and File.GetAttributes (the Attributes answer) makes this same
    //   read for it. Every ancestor walk ends there, where the declined read cost two opens and an Attributes read.
    // A reparse point, any other failure or any other name is false: the caller takes its full link checks.
    public override bool PlainlyNotLinkOrAbsent(string path)
    {
        var driveRoot = path.Length == 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
        if (Path.EndsInDirectorySeparator(path) && !driveRoot)
            return false;
        if (GetFileAttributesExW(path, 0, out var data))
            return (data.Attributes & (uint)FileAttributes.ReparsePoint) == 0;
        return Marshal.GetLastPInvokeError() is 2 or 3
            && path.Length is > 0 and < 248 && Path.IsPathFullyQualified(path)
            && path[0] != '\\' && !path.Contains('\0');
    }

    // Every guarded write asks whether its path runs through a link. Reading each ancestor costs one call a level (0.5 ms
    // of processor time for nine levels); with OBJ_DONT_REPARSE the kernel makes the same check while it parses the name,
    // in one open and at one moment. Three answers clear the path:
    // - success: every component is there and none of them, the last one included, is a reparse point;
    // - name not found and path not found: parsing got to a missing name without meeting one, so nothing at or below that
    //   name is a link either.
    // A reparse point, and any other failure (access denied, a file used as a folder), is no answer. OBJ_DONT_REPARSE also
    // refuses the drive letter's own symbolic link, so the name is opened relative to the drive root. Only a path
    // GetFullPath leaves as it is qualifies: the kernel does not apply Win32's name rules ("..", "/", trailing dots).
    // A reparse point that redirects nothing (a cloud files placeholder: OneDrive's folders) opens like any other entry,
    // and the walk calls it a link. So the entry's own attributes are read from the handle, and each folder's once a
    // process (PlainFolders): a folder that turns into a link later is still the kernel's to refuse.
    public override bool PlainlyNoLinkInPath(string path, out bool exists)
    {
        exists = false;
        if (path.Length is < 4 or > 32_000 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || path[^1] == '\\' || path.Contains('\0') || path.IndexOf(':', 2) >= 0
            || !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal))
            return false;
        // Only the system drive's root stays open: a handle kept on another drive would block its removal.
        var shared = char.ToUpperInvariant(path[0]) == SystemDriveLetter;
        var root = shared ? SystemDriveRoot.Value : OpenDriveRoot(path[0]);
        try
        {
            if (root.IsInvalid) return false;
            const uint readAttributes = 0x80;
            const uint caseInsensitiveDontReparse = 0x40 | 0x1000;
            var status = OpenChildStatus(root, path[3..], options: 0, readAttributes, share: 7, caseInsensitiveDontReparse, out var entry);
            using (entry)
            {
                if (entry is null && status is not (unchecked((int)0xC0000034) or unchecked((int)0xC000003A))) return false;
                if (entry is not null && (!GetFileInformationByHandle(entry, out var info)
                        || (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)) return false;
            }
            if (!FoldersPlain(Path.GetDirectoryName(path))) return false;
            exists = status >= 0;
            return true;
        }
        finally
        {
            if (!shared) root.Dispose();
        }
    }

    // Folders read once and found to be no reparse point. A folder is added only after every folder above it.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> PlainFolders = new(StringComparer.OrdinalIgnoreCase);
    private const int PlainFolderLimit = 16_384;

    private static bool FoldersPlain(string? folder)
    {
        if (folder is null || folder.Length <= 3 || PlainFolders.ContainsKey(folder)) return true;
        if (!FoldersPlain(Path.GetDirectoryName(folder))) return false;
        if (!GetFileAttributesExW(folder, 0, out var data))
            return Marshal.GetLastPInvokeError() is 2 or 3; // Missing: nothing to call a link, and nothing to remember.
        if ((data.Attributes & (uint)FileAttributes.ReparsePoint) != 0) return false;
        if (PlainFolders.Count >= PlainFolderLimit) PlainFolders.Clear();
        PlainFolders[folder] = 0;
        return true;
    }

    private static readonly char SystemDriveLetter = char.ToUpperInvariant((Environment.SystemDirectory + "?")[0]);
    private static readonly Lazy<SafeFileHandle> SystemDriveRoot = new(() => OpenDriveRoot(SystemDriveLetter));

    private static SafeFileHandle OpenDriveRoot(char letter) =>
        CreateFile(letter + @":\", 0x80 /* FILE_READ_ATTRIBUTES */, 7, IntPtr.Zero, 3, 0x02000000 /* BACKUP_SEMANTICS */, IntPtr.Zero);

    /// <summary>
    /// The entry's own attributes from the one direct read LinkTarget starts with (GetFileAttributesExW, which does
    /// not follow the entry and has no FindFirstFile fallback), when that read succeeds and shows no reparse point.
    /// Null for a trailing separator, on any failure and for a reparse point: the caller then takes its
    /// full link checks. A non-null answer is what LinkTarget (null) and Attributes would have said.
    /// </summary>
    public override FileAttributes? PlainAttributes(string path) =>
        !Path.EndsInDirectorySeparator(path)
        && GetFileAttributesExW(path, 0, out var data) && (data.Attributes & (uint)FileAttributes.ReparsePoint) == 0
            ? (FileAttributes)data.Attributes
            : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileAttributeData
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, SizeHigh, SizeLow;
    }

    // GetFileExInfoStandard (0); no FindFirstFile fallback (see LinkTarget).
    [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileAttributesExW(string name, int infoLevel, out Win32FileAttributeData data);

    // Windows: create the entry (CreateNew never follows or replaces an existing name, link or not) and read its custody
    // from the handle that wrote it, before closing; FileShare.Read keeps the name from being renamed or deleted
    // meanwhile. The separate custody open after the write was the first read of new content and cost ~15 ms per
    // temporary under real-time scanning (measured, group-110 round 24). Any failure to create a new entry takes the
    // interface default (WriteBytes, then a read of the path), as before.
    public override FilesystemIdentity WriteBytesAndIdentity(ICheckpointCleanupIo io, string path, ReadOnlySpan<byte> bytes) =>
        WriteBytesStamped(io, path, bytes).Identity;

    public override WrittenFile WriteBytesStamped(ICheckpointCleanupIo io, string path, ReadOnlySpan<byte> bytes)
    {
        FileStream? stream = null;
        try { stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (stream is null)
        {
            io.WriteBytes(path, bytes);
            return new(FilesystemIdentityReader.Read(io, path), bytes.Length, 0);
        }

        CheckpointStat stat;
        using (stream)
        {
            stream.Write(bytes);
            stream.Flush();
            stat = WindowsCustodyOf(stream.SafeFileHandle);
        }
        // An unreadable handle answer takes the old read of the path, with its sharing-violation retries.
        return stat.Kind == "file" && stat.Inode != 0
            ? new(new FilesystemIdentity(stat.Device, stat.Inode, stat.Created), stat.Size, stat.Modified)
            : new(FilesystemIdentityReader.Read(io, path), bytes.Length, 0);
    }

    // FILE_READ_ATTRIBUTES on the entry itself. The creation time is not compared: ReplaceFile gives the new file the
    // replaced one's, while the file id stays the new file's own.
    public override bool HoldsWritten(string path, WrittenFile file, out FilesystemIdentity identity)
    {
        identity = default;
        if (file.Written == 0 || !file.Identity.IsBound) return false;
        using var opened = CreateFile(path, 0x80u, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (opened.IsInvalid || !GetFileInformationByHandle(opened, out var info)
            || !GetFileInformationByHandleEx(opened, FileBasicInformation, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
            return false;
        var id = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        if (info.Volume != file.Identity.Volume || id != file.Identity.FileId || info.Links != 1
            || (long)(((ulong)info.SizeHigh << 32) | info.SizeLow) != file.Size || FileTimeToUnixNs(info.Write) != file.Written)
            return false;
        try
        {
            var seen = new NativeHandle(opened).Inspect();
            if (!seen.Regular || !string.Equals(seen.Path, path, StringComparison.OrdinalIgnoreCase)) return false;
        }
        catch (IOException) { return false; }
        identity = new FilesystemIdentity(info.Volume, id, FileTimeToUnixNs(basic.CreationTime));
        return true;
    }

    public override void Move(string source, string destination, bool overwrite)
    {
        // MoveFileEx replacement can deny a destination even when readers share deletion.
        // ReplaceFile publishes the complete temporary while existing readers retain the old
        // file. Keep first publication on Move, and let the caller retry sharing violations.
        // ReplaceFileW with a backup keeps the previous generation when error 1176 or 1177
        // would otherwise drop the destination. Linux rename stays a single Move.
        if (overwrite && File.Exists(destination))
        {
            var backup = destination + "." + Guid.NewGuid().ToString("N") + ".bak";
            try
            {
                File.Replace(source, destination, backup);
                if (!File.Exists(destination))
                    throw new IOException("replacement-unverified", unchecked((int)0x80070498));
            }
            catch (IOException)
            {
                if (!File.Exists(destination) && File.Exists(backup))
                {
                    try { File.Move(backup, destination, overwrite: false); }
                    catch (IOException) { }
                }
                else if (File.Exists(backup))
                {
                    try { File.Delete(backup); }
                    catch (IOException) { }
                }
                throw;
            }
            if (File.Exists(backup))
            {
                try { File.Delete(backup); }
                catch (IOException) { }
            }
            return;
        }
        File.Move(source, destination, overwrite);
    }

    // ReplaceFileW renames the previous file to the backup name, so nothing is copied, and the caller restores it when
    // error 1176 or 1177 dropped the destination. Copying first as well would keep the previous generation twice.
    public override void ReplaceKeeping(string source, string destination, string backup) =>
        File.Replace(source, destination, backup);

    public override void DeleteAnchored(string path, FilesystemIdentity expectedEntry, bool directory) =>
        DeleteAnchoredWindows(path, expectedEntry, directory);

    private void DeleteAnchoredWindows(string path, FilesystemIdentity expectedEntry, bool directory)
    {
        var parent = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(parent) || !AnchoredDelete.EntryNameSafe(windows: true, name))
            throw new IOException("anchored-path-unsafe");
        const uint flags = 0x02000000 | 0x00200000;
        var parentHandle = CreateFile(parent, 0x80000000, 7, IntPtr.Zero, 3, flags, IntPtr.Zero);
        if (parentHandle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            parentHandle.Dispose();
            throw new IOException("anchored-open-failed: win32=" + error);
        }
        using (parentHandle)
        {
            if (!GetFileInformationByHandle(parentHandle, out var parentInfo))
                throw new IOException("anchored-parent-stat-failed");
            using var child = OpenRelative(parentHandle, name, directory);
            if (!GetFileInformationByHandle(child, out var info)
                || !GetFileInformationByHandleEx(child, FileBasicInformation, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
                throw new IOException("anchored-entry-stat-failed");
            var entry = new FilesystemIdentity(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow, FileTimeToUnixNs(basic.CreationTime));
            if (!AnchoredDelete.Allowed(true, (parentInfo.Attributes & 0x10u) != 0, (parentInfo.Attributes & 0x400u) != 0,
                    expectedEntry, entry, (info.Attributes & 0x400u) != 0))
                throw new IOException("anchored-identity-mismatch");
            var disposition = new FileDisposition { DeleteFile = true };
            if (!SetFileInformationByHandle(child, 4, ref disposition, Marshal.SizeOf<FileDisposition>()))
                throw new IOException("anchored-unlink-failed: win32=" + Marshal.GetLastPInvokeError());
        }
    }

    private static SafeFileHandle OpenRelative(SafeFileHandle parent, string name, bool directory)
    {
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
                    Attributes = 0x40,
                };
                uint options = 0x20 | 0x00200000 | (directory ? 0x1u : 0x40u);
                // DELETE | SYNCHRONIZE | FILE_READ_ATTRIBUTES: synchronous opens require
                // SYNCHRONIZE, and identity verification reads attributes through this handle.
                const uint access = 0x00110080;
                var status = NtCreateFile(out var handle, access, ref attributes, out _, IntPtr.Zero, 0, 7, 1, options, IntPtr.Zero, 0);
                if (status < 0) throw new IOException("anchored-entry-open-failed: status=0x" + status.ToString("X8"));
                return new SafeFileHandle(handle, ownsHandle: true);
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

    public override int CreateExclusiveDirectory(string path)
    {
        // Owner-only DACL first. A null descriptor inherits ACEs, the mode check then fails,
        // and RecordFreshRoot never runs, so every Windows seal comes back cleanup_refused.
        var bytes = OwnerOnlySecurity();
        if (bytes is null)
            return Marshal.GetLastPInvokeError() is 0 ? 1 : Marshal.GetLastPInvokeError();
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var attributes = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityAttributes>());
        try
        {
            Marshal.StructureToPtr(new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = pinned.AddrOfPinnedObject(),
                InheritHandle = false,
            }, attributes, false);
            return MakeWindows(path, attributes) ? 0 : Marshal.GetLastPInvokeError();
        }
        finally
        {
            Marshal.FreeHGlobal(attributes);
            pinned.Free();
        }
    }

    // Sharing-violation retry bound and test seam: CheckpointCustodyRetry (Antiphon.HostCleanup.Native).
    private const int ErrorSharingViolation = 32;

    public override CheckpointStat CustodyStat(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            var stat = ReadWindowsCustody(path, out var sharingViolation);
            if (!sharingViolation || attempt >= CheckpointCustodyRetry.Attempts)
                return stat;
            CheckpointCustodyRetry.Observer.Value?.Invoke(path, attempt);
            Thread.Sleep(CheckpointCustodyRetry.DelayMilliseconds);
        }
    }

    private CheckpointStat ReadWindowsCustody(string path, out bool sharingViolation)
    {
        sharingViolation = false;
        try
        {
            // BACKUP_SEMANTICS opens a directory. OPEN_REPARSE_POINT keeps a junction from looking like its target.
            const uint flags = 0x02000000 | 0x00200000;
            var handle = CreateFile(path, 0x80000000, 7, IntPtr.Zero, 3, flags, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                if (error == ErrorSharingViolation)
                {
                    sharingViolation = true;
                    return new("unknown", 0, 0, 0, 0, 0);
                }

                return new(File.Exists(path) || Directory.Exists(path) ? "unknown" : "absent", 0, 0, 0, 0, 0);
            }

            using (handle)
                return WindowsCustodyOf(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new("unknown", 0, 0, 0, 0, 0);
        }
    }

    // The custody of an open handle: what ReadWindowsCustody answers for the entry that handle names.
    private static CheckpointStat WindowsCustodyOf(SafeFileHandle handle)
    {
        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                return new("unknown", 0, 0, 0, 0, 0);
            if (!GetFileInformationByHandleEx(handle, FileBasicInformation, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
                return new("unknown", 0, 0, 0, 0, 0);
            var reparse = (info.Attributes & 0x400u) != 0;
            var directory = (info.Attributes & 0x10u) != 0;
            var (kind, mode) = reparse ? ("symlink", (ushort)0xA000)
                : directory ? ("directory", (ushort)0x4000)
                : GetFileType(handle) == 1 ? ("file", (ushort)0x8000)
                : ("other", (ushort)0);
            var inode = ((ulong)info.IndexHigh << 32) | info.IndexLow;
            // NTFS change time moves when creation or last-write is stamped back. CopyFile keeps it.
            var changed = FileTimeToUnixNs(basic.ChangeTime);
            if (inode == 0 || changed == 0 || !TryWindowsOwner(handle, out var owner, out var ownerOnly))
                return new("unknown", 0, 0, 0, 0, 0);
            if (!ownerOnly)
                mode = (ushort)(mode | 0x3F);
            var size = (long)(((ulong)info.SizeHigh << 32) | info.SizeLow);
            return new(kind, info.Volume, inode, kind == "file" ? size : 0, FileTimeToUnixNs(info.Write), changed, mode, info.Links, owner,
                FileTimeToUnixNs(basic.CreationTime));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new("unknown", 0, 0, 0, 0, 0);
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[]? OwnerOnlySecurity()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var user = identity.User;
        if (user is null)
            return null;
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user, FileSystemRights.FullControl, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
        return security.GetSecurityDescriptorBinaryForm();
    }

    private static readonly object OwnerLock = new();
    private static uint _windowsOwner;
    private static int _windowsOwnerReady;

    [SupportedOSPlatform("windows")]
    private static uint WindowsOwner()
    {
        if (Volatile.Read(ref _windowsOwnerReady) == 1)
            return _windowsOwner;
        lock (OwnerLock)
        {
            if (_windowsOwnerReady == 1)
                return _windowsOwner;
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            var user = identity.User ?? throw new InvalidOperationException("windows owner sid unavailable");
            _windowsOwner = SidHash(user);
            Volatile.Write(ref _windowsOwnerReady, 1);
            return _windowsOwner;
        }
    }

    [SupportedOSPlatform("windows")]
    private static uint SidHash(SecurityIdentifier sid)
    {
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        return SidHash(bytes);
    }

    private static uint SidHash(IntPtr sid)
    {
        var length = GetLengthSid(sid);
        if (length <= 0)
            return 0;
        var bytes = new byte[length];
        Marshal.Copy(sid, bytes, 0, length);
        return SidHash(bytes);
    }

    private static uint SidHash(ReadOnlySpan<byte> sid)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(sid, hash);
        return BitConverter.ToUInt32(hash);
    }

    private static bool TryWindowsOwner(SafeFileHandle handle, out uint owner, out bool ownerOnly)
    {
        owner = 0;
        ownerOnly = false;
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            var error = GetSecurityInfo(handle.DangerousGetHandle(), SeFileObject,
                OwnerSecurityInformation | DaclSecurityInformation,
                out var ownerSid, out _, out var dacl, out _, out var descriptor);
            if (error != 0 || ownerSid == IntPtr.Zero)
                return false;
            try
            {
                var length = GetLengthSid(ownerSid);
                if (length <= 0)
                    return false;
                owner = SidHash(ownerSid);
                ownerOnly = AllowsOnlyOwner(dacl, ownerSid);
                return true;
            }
            finally
            {
                if (descriptor != IntPtr.Zero)
                    LocalFree(descriptor);
            }
        }
        finally
        {
            if (added)
                handle.DangerousRelease();
        }
    }

    // A NULL or unreadable DACL, or any allow ACE for a SID other than the owner, is not owner-only.
    private static bool AllowsOnlyOwner(IntPtr dacl, IntPtr owner)
    {
        if (dacl == IntPtr.Zero)
            return false;
        var info = new AclSizeInformation();
        if (!GetAclInformation(dacl, ref info, Marshal.SizeOf<AclSizeInformation>(), AclSizeInformationClass))
            return false;
        if (info.AceCount == 0)
            return false;
        for (var i = 0; i < info.AceCount; i++)
        {
            if (!GetAce(dacl, i, out var ace))
                return false;
            var type = Marshal.ReadByte(ace);
            if (type == AccessDeniedAceType)
                continue;
            if (type != AccessAllowedAceType)
                return false;
            if (!EqualSid(IntPtr.Add(ace, 8), owner))
                return false;
        }

        return true;
    }

    private static long FileTimeToUnixNs(System.Runtime.InteropServices.ComTypes.FILETIME time) =>
        FileTimeToUnixNs(((long)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime);

    private static long FileTimeToUnixNs(long fileTime)
    {
        if (fileTime <= 0)
            return 0;
        var utc = DateTime.FromFileTimeUtc(fileTime);
        return (utc.Ticks - DateTime.UnixEpoch.Ticks) * 100;
    }

    public override ICheckpointReadHandle OpenRead(string path, CheckpointReadOpen request)
    {
        // MetadataOnly: FILE_READ_ATTRIBUTES | SYNCHRONIZE answers Inspect (GetFileInformationByHandle, GetFileType,
        // GetFinalPathNameByHandle) without a data open, which would wait for a scan of content just written.
        var access = request.MetadataOnly ? 0x80u | 0x00100000u : 0x80000000u;
        var handle = CreateFile(path, access, 7, IntPtr.Zero, 3, request.WindowsFlags, IntPtr.Zero);
        if (handle.IsInvalid) { handle.Dispose(); throw NativeFailure(); }
        return new NativeHandle(handle);
    }

    // A stack OVERLAPPED must not be posted to the thread-pool completion port. This type
    // therefore derives from Stream: the FileStream constructor would bind the handle.
    // The NativeHandle owns the SafeFileHandle and closes it after the size re-check.
    [SupportedOSPlatform("windows")]
    private sealed class WindowsReadStream : Stream
    {
        private readonly SafeFileHandle _handle;
        private readonly IWindowsOverlappedOps _ops;
        private long _offset;

        public WindowsReadStream(SafeFileHandle handle) : this(handle, RealWindowsOverlappedOps.Instance) {}

        internal WindowsReadStream(SafeFileHandle handle, IWindowsOverlappedOps ops)
        {
            _handle = handle;
            _ops = ops;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                var read = WindowsOverlappedRead.Read(_ops, _handle, ref _offset, rented, buffer.Length, CancellationToken.None);
                if (read > 0) rented.AsSpan(0, read).CopyTo(buffer);
                return read;
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(rented); }
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                var read = WindowsOverlappedRead.Read(_ops, _handle, ref _offset, rented, buffer.Length, cancellationToken);
                if (read > 0) rented.AsSpan(0, read).CopyTo(buffer.Span);
                return ValueTask.FromResult(read);
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(rented); }
        }

        protected override void Dispose(bool disposing) { }
    }

    private sealed class RealWindowsOverlappedOps : IWindowsOverlappedOps
    {
        internal static readonly RealWindowsOverlappedOps Instance = new();
        [ThreadStatic] private static int _lastError;

        public IntPtr CreateEvent()
        {
            var ev = WindowsCheckpointNativePlatform.CreateEvent(IntPtr.Zero, true, false, null);
            _lastError = Marshal.GetLastWin32Error();
            return ev;
        }

        public bool ReadFile(SafeFileHandle handle, byte[] buffer, int count, out int read, ref System.Threading.NativeOverlapped overlapped)
        {
            var ok = WindowsCheckpointNativePlatform.ReadFile(handle, buffer, count, out read, ref overlapped);
            _lastError = Marshal.GetLastWin32Error();
            return ok;
        }

        public bool GetOverlappedResult(SafeFileHandle handle, ref System.Threading.NativeOverlapped overlapped, out int read, bool wait)
        {
            var ok = WindowsCheckpointNativePlatform.GetOverlappedResult(handle, ref overlapped, out read, wait);
            _lastError = Marshal.GetLastWin32Error();
            return ok;
        }

        public bool CancelIoEx(SafeFileHandle handle, ref System.Threading.NativeOverlapped overlapped)
        {
            var ok = WindowsCheckpointNativePlatform.CancelIoEx(handle, ref overlapped);
            _lastError = Marshal.GetLastWin32Error();
            return ok;
        }

        public uint WaitForSingleObject(IntPtr handle, uint milliseconds)
        {
            var wait = WindowsCheckpointNativePlatform.WaitForSingleObject(handle, milliseconds);
            _lastError = Marshal.GetLastWin32Error();
            return wait;
        }

        public void CloseHandle(IntPtr handle)
        {
            WindowsCheckpointNativePlatform.CloseHandle(handle);
            _lastError = Marshal.GetLastWin32Error();
        }

        public void Unpin() { }
        public int LastError() => _lastError;
    }

    private sealed class NativeHandle(SafeFileHandle handle) : ICheckpointReadHandle
    {
        public Stream OpenStream() => new WindowsReadStream(handle);
        public void Dispose() => handle.Dispose();
        public CheckpointHandleStat Inspect()
        {
            if (!GetFileInformationByHandle(handle, out var info)) throw NativeFailure();
            // The longest path needs 32768 characters; nearly every one fits the small buffer, and one that does not
            // is answered with the length it needs.
            Span<char> path = stackalloc char[512];
            var length = GetFinalPathNameByHandle(handle, ref MemoryMarshal.GetReference(path), (uint)path.Length, 0);
            if (length >= path.Length)
            {
                path = new char[32768];
                length = GetFinalPathNameByHandle(handle, ref MemoryMarshal.GetReference(path), (uint)path.Length, 0);
            }
            if (length == 0 || length >= path.Length) throw NativeFailure();
            var final = path[..(int)length].ToString();
            if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) final = @"\\" + final[8..];
            else if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final[4..];
            return new(GetFileType(handle) == 1 && (info.Attributes & (0x10u | 0x400u)) == 0, info.Links,
                ((ulong)info.SizeHigh << 32) | info.SizeLow, final);
        }
        public ulong Size()
        {
            if (!GetFileInformationByHandle(handle, out var info)) throw NativeFailure();
            return ((ulong)info.SizeHigh << 32) | info.SizeLow;
        }
    }

    private static IOException NativeFailure() => new("opened-handle verification failed: errno=" + Marshal.GetLastPInvokeError());
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileDisposition
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool DeleteFile;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        // Native IO_STATUS_BLOCK begins with an NTSTATUS/PVOID union, followed by
        // ULONG_PTR Information: two pointer-sized fields on both x86 and x64.
        public IntPtr StatusOrPointer;
        public UIntPtr Information;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct AclSizeInformation
    {
        public uint AceCount, AclBytesInUse, AclBytesFree;
    }
    [DllImport("ntdll.dll")] private static extern int NtCreateFile(out IntPtr handle, uint access, ref ObjectAttributes attributes, out IoStatusBlock ioStatus, IntPtr allocation, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaLength);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int fileInformationClass, ref FileDisposition information, int size);
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool MakeWindows(string path, IntPtr security);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsInfo info);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, ref char path, uint length, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateEvent(IntPtr attributes, bool manualReset, bool initialState, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle handle, byte[] buffer, int count, out int read, ref System.Threading.NativeOverlapped overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(SafeFileHandle handle, ref System.Threading.NativeOverlapped overlapped, out int read, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelIoEx(SafeFileHandle handle, ref System.Threading.NativeOverlapped overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int fileInformationClass, out FileBasicInfo info, uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityInfo(IntPtr handle, int objectType, uint securityInfo, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")] private static extern int GetLengthSid(IntPtr sid);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetAclInformation(IntPtr acl, ref AclSizeInformation info, int length, int infoClass);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetAce(IntPtr acl, int index, out IntPtr ace);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EqualSid(IntPtr left, IntPtr right);
    // fstat of a handle the caller already opened. Never disposes that handle and never replaces the path.
    public override string? Untrusted(SafeFileHandle handle, out FilesystemIdentity identity)
    {
        identity = default;
        if (handle.IsClosed || handle.IsInvalid)
            return "unreadable-link-count";
        if (GetFileType(handle) != 1)
            return "not-regular";
        if (!GetFileInformationByHandle(handle, out var info))
            return "unreadable-link-count";
        if ((info.Attributes & (0x10u | 0x400u)) != 0)
            return "not-regular";
        if (info.Links != 1)
            return "multiple-links";
        try
        {
            if (!TryWindowsOwner(handle, out var owner, out _))
                return "unreadable-link-count";
            if (owner != WindowsOwner())
                return "foreign-owner";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return "unreadable-link-count";
        }

        if (!GetFileInformationByHandleEx(handle, FileBasicInformation, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
            return "unbound-identity";
        identity = new FilesystemIdentity(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow, FileTimeToUnixNs(basic.CreationTime));
        return identity.IsBound ? null : "unbound-identity";
    }

    // Both paths are confined siblings. Neither syscall requests a copy on cross-volume failure.
    public override void ReplaceSameVolumeFile(string source, string destination)
    {
        const uint replaceExisting = 1;
        if (MoveFileEx(source, destination, replaceExisting))
            return;
        throw new IOException("atomic cache replacement failed: " + Marshal.GetLastPInvokeError());
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);

    private const int FileBasicInformation = 0;
    private const int SeFileObject = 6;
    private const int AclSizeInformationClass = 2;
    private const byte AccessAllowedAceType = 0;
    private const byte AccessDeniedAceType = 1;
    private const uint OwnerSecurityInformation = 0x1;
    private const uint DaclSecurityInformation = 0x4;
}

internal interface IWindowsOverlappedOps
{
    IntPtr CreateEvent();
    bool ReadFile(SafeFileHandle handle, byte[] buffer, int count, out int read, ref System.Threading.NativeOverlapped overlapped);
    bool GetOverlappedResult(SafeFileHandle handle, ref System.Threading.NativeOverlapped overlapped, out int read, bool wait);
    bool CancelIoEx(SafeFileHandle handle, ref System.Threading.NativeOverlapped overlapped);
    uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    void CloseHandle(IntPtr handle);
    void Unpin();
    int LastError();
}

internal static class WindowsOverlappedRead
{
    // CancelIoEx only requests cancellation. GetOverlappedResult(wait: true) returns after the
    // kernel has finished with this stack OVERLAPPED and the pinned buffer. Close and unpin run
    // in the finally, so they cannot precede that return. A read that never completes keeps both
    // on this thread; the caller's 100 ms handoff does not free them.
    [SupportedOSPlatform("windows")]
    internal static int Read(IWindowsOverlappedOps ops, SafeFileHandle handle, ref long offset, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        var ev = IntPtr.Zero;
        try
        {
            ev = ops.CreateEvent();
            if (ev == IntPtr.Zero) throw new IOException("read event unavailable: win32=" + ops.LastError());
            var overlapped = new System.Threading.NativeOverlapped
            {
                OffsetLow = unchecked((int)offset),
                OffsetHigh = unchecked((int)(offset >> 32)),
                EventHandle = ev
            };
            if (!ops.ReadFile(handle, buffer, count, out var read, ref overlapped))
            {
                var error = ops.LastError();
                if (error == 38) return 0; // ERROR_HANDLE_EOF, not pending
                if (error != 997) throw new IOException("read failed: win32=" + error); // ERROR_IO_PENDING
                while (true)
                {
                    var wait = ops.WaitForSingleObject(ev, 50);
                    if (wait == 0) break;
                    if (wait == 258 && !cancellationToken.IsCancellationRequested) continue;
                    ops.CancelIoEx(handle, ref overlapped);
                    if (!ops.GetOverlappedResult(handle, ref overlapped, out _, true))
                    {
                        var pending = ops.LastError();
                        if (pending != 38 && pending != 995 && !cancellationToken.IsCancellationRequested)
                            throw new IOException("read failed: win32=" + pending);
                    }
                    if (cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(cancellationToken);
                    throw new IOException("read wait failed: win32=" + (wait == 0xFFFFFFFFu ? ops.LastError() : wait));
                }
                if (!ops.GetOverlappedResult(handle, ref overlapped, out read, false))
                {
                    var pending = ops.LastError();
                    if (pending == 38) return 0;
                    if (pending == 995 || cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(cancellationToken);
                    throw new IOException("read failed: win32=" + pending);
                }
            }
            if (read > 0) offset += read;
            return read;
        }
        finally
        {
            if (ev != IntPtr.Zero) ops.CloseHandle(ev);
            pin.Free();
            ops.Unpin();
        }
    }
}
