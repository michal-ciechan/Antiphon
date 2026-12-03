using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.FakeLlmApi;

internal static partial class CodexTestHome
{
    private const uint WindowsReadAttributes = 0x80;
    private const uint WindowsShareAll = 7;
    private const uint WindowsOpenReparsePoint = 0x00200000;

    private static SafeFileHandle OpenWindowsOwnedDirectory(string path)
    {
        const uint directoryAccess = 0x27; // list, add file, add subdirectory, traverse
        const uint openExisting = 3, backupSemantics = 0x02000000;
        var handle = CreateFileW(@"\\?\" + path, WindowsReadAttributes | directoryAccess, WindowsShareAll,
            IntPtr.Zero, openExisting, backupSemantics | WindowsOpenReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid && (ReadWindowsAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
            return handle;

        handle.Dispose();
        throw Refusal("the fixture directory could not be opened directly");
    }

    // One literal component relative to the held directory. FILE_CREATE is CreateNew for
    // both files and directories. FILE_OPEN_REPARSE_POINT keeps inspection and delete local.
    private static SafeFileHandle OpenWindowsAt(SafeFileHandle parent, string name,
        bool directory = false, bool create = false, bool delete = false, bool allowMissing = false)
    {
        const uint fileDirectory = 1, fileNonDirectory = 0x40, synchronousNonAlert = 0x20;
        const uint fileCreate = 2, fileOpen = 1;
        const uint synchronize = 0x00100000, deleteAccess = 0x00010000, genericWrite = 0x40000000;
        const uint directoryAccess = 0x27;
        const int statusObjectNameNotFound = unchecked((int)0xC0000034);
        const int statusNoSuchFile = unchecked((int)0xC000000F);

        var access = WindowsReadAttributes | synchronize;
        if (create)
            access |= directory ? directoryAccess : genericWrite;
        if (delete)
            access |= deleteAccess;
        var options = WindowsOpenReparsePoint | synchronousNonAlert;
        if (directory)
            options |= fileDirectory;
        else if (create)
            options |= fileNonDirectory;

        var buffer = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<WindowsUnicodeString>());
        var parentHeld = false;
        try
        {
            Marshal.StructureToPtr(new WindowsUnicodeString
            {
                Length = checked((ushort)(name.Length * sizeof(char))),
                MaximumLength = checked((ushort)((name.Length + 1) * sizeof(char))),
                Buffer = buffer,
            }, unicode, fDeleteOld: false);
            parent.DangerousAddRef(ref parentHeld);
            var attributes = new WindowsObjectAttributes
            {
                Length = Marshal.SizeOf<WindowsObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = unicode,
                Attributes = 0x40, // OBJ_CASE_INSENSITIVE
            };
            var status = NtCreateFile(out var entry, access, ref attributes, out _, IntPtr.Zero, 0,
                WindowsShareAll, create ? fileCreate : fileOpen, options, IntPtr.Zero, 0);
            if (status >= 0)
                return new SafeFileHandle(entry, ownsHandle: true);
            if (allowMissing && (status == statusObjectNameNotFound || status == statusNoSuchFile))
                return new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
            throw new IOException("Could not open an owned disposable CODEX_HOME entry.");
        }
        finally
        {
            if (parentHeld)
                parent.DangerousRelease();
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static FileAttributes ReadWindowsAttributes(SafeFileHandle handle)
    {
        const int fileAttributeTagInfo = 9;
        if (!GetWindowsAttributeTag(handle, fileAttributeTagInfo, out var info, 8))
            return 0;
        return (FileAttributes)info.Attributes;
    }

    private static WindowsFileIdentity WindowsIdentity(SafeFileHandle handle)
    {
        const int fileIdInfo = 18;
        if (!GetWindowsFileId(handle, fileIdInfo, out var identity, 24))
            throw Refusal("filesystem identity could not be established");
        return identity;
    }

    private static void TryDeleteWindowsHandle(SafeFileHandle handle)
    {
        const int fileDispositionInfoEx = 21;
        const uint deleteWithPosixSemantics = 3;
        var disposition = deleteWithPosixSemantics;
        SetWindowsFileDisposition(handle, fileDispositionInfoEx, ref disposition, sizeof(uint));
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct WindowsFileIdentity(ulong Volume, ulong Low, ulong High);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsAttributeTag
    {
        public uint Attributes;
        public uint Tag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsUnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsIoStatusBlock
    {
        public IntPtr Status;
        public nuint Information;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out IntPtr handle, uint access, ref WindowsObjectAttributes attributes,
        out WindowsIoStatusBlock ioStatus, IntPtr allocation, uint fileAttributes, uint share, uint disposition,
        uint options, IntPtr ea, uint eaLength);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool GetWindowsAttributeTag(SafeFileHandle handle, int infoClass, out WindowsAttributeTag info, uint length);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool GetWindowsFileId(SafeFileHandle handle, int infoClass, out WindowsFileIdentity info, uint length);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle")]
    private static extern bool SetWindowsFileDisposition(SafeFileHandle handle, int infoClass, ref uint info, uint length);
}
