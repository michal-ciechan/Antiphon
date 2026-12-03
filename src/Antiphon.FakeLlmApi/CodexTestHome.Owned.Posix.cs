using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.FakeLlmApi;

internal static partial class CodexTestHome
{
    private const int PosixFileMissing = 2;
    private static int PosixDirectoryFlag => OperatingSystem.IsLinux() ? 0x10000 : 0x100000;
    private static int PosixNoFollow => OperatingSystem.IsLinux() ? 0x20000 : 0x100;
    private static int PosixCloseOnExec => OperatingSystem.IsLinux() ? 0x80000 : 0x1000000;

    internal static void RequireSupportedPosixOwnedHome(OSPlatform platform, Architecture architecture)
    {
        if (platform != OSPlatform.Linux && platform != OSPlatform.OSX)
            throw Refusal("directory identity is unavailable on this platform");
    }

    private static SafeFileHandle OpenPosixOwnedDirectory(string path)
        => OwnedPosixHandle(OpenPath(path, PosixDirectoryFlag | PosixNoFollow | PosixCloseOnExec));

    private static SafeFileHandle CreatePosixDirectoryAt(SafeFileHandle parent, string name)
    {
        const uint ownerOnly = 0x1c0; // 0700
        var staging = ".codex-create-" + Guid.NewGuid().ToString("N");
        if (MakeDirectoryAt(parent, staging, ownerOnly) != 0)
            throw new IOException("Could not exclusively create the disposable test CODEX_HOME.");

        var created = OpenPosixEntryAt(parent, staging, directory: true);
        try
        {
            if (RenamePosixWithoutReplace(parent, staging, name) != 0)
                throw new IOException("Could not exclusively publish the disposable test CODEX_HOME.");
            return created;
        }
        catch
        {
            try
            {
                TryRemovePosixEntry(parent, staging, created, directory: true);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or EntryPointNotFoundException)
            {
                // A staging entry without a provable identity is left in place.
            }
            finally
            {
                created.Dispose();
            }
            throw;
        }
    }

    private static SafeFileHandle CreatePosixSeedAt(SafeFileHandle parent, string name)
    {
        const int writeOnly = 1;
        const uint ownerOnly = 0x180; // 0600
        var exclusiveCreate = OperatingSystem.IsLinux() ? 0xc0 : 0xa00;
        return OwnedPosixHandle(OpenAt(parent, name, writeOnly | exclusiveCreate | PosixNoFollow | PosixCloseOnExec, ownerOnly));
    }

    private static SafeFileHandle OpenPosixEntryAt(
        SafeFileHandle parent, string name, bool directory = false, bool allowMissing = false)
    {
        // Linux O_PATH and macOS O_EVTONLY get metadata without opening a device or FIFO for IO.
        var metadataOnly = OperatingSystem.IsLinux() ? 0x200000 : 0x8000;
        var flags = PosixNoFollow | PosixCloseOnExec | (directory ? PosixDirectoryFlag : metadataOnly);
        var fd = OpenAt(parent, name, flags, 0);
        if (fd < 0 && allowMissing && Marshal.GetLastPInvokeError() == PosixFileMissing)
            return new SafeFileHandle(new IntPtr(-1), ownsHandle: false);

        return OwnedPosixHandle(fd);
    }

    private static SafeFileHandle OwnedPosixHandle(int fd)
    {
        if (fd < 0)
            throw new IOException("Could not open an owned disposable CODEX_HOME entry.");

        return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
    }

    private static PosixFileIdentity PosixIdentity(SafeFileHandle handle)
    {
        if (OperatingSystem.IsLinux())
            return ReadLinuxIdentity(handle.DangerousGetHandle().ToInt32());

        const int resultSize = 16;
        var attributes = new MacAttributeList { BitmapCount = 5, Common = 0x02000002 };
        if (GetFdAttributes(handle, ref attributes, out var info, resultSize, 0) != 0
            || info.Length != resultSize || info.Inode == 0)
        {
            throw Refusal("filesystem identity could not be established");
        }

        return new PosixFileIdentity(info.Device, info.Inode, Mount: 0);
    }

    private static void TryRemovePosixEntry(SafeFileHandle parent, string name, SafeFileHandle expected, bool directory,
        Action? beforeDirectoryRemove = null)
    {
        using var named = OpenPosixEntryAt(parent, name, directory);
        var identity = PosixIdentity(expected);
        if (PosixIdentity(named) != identity)
            return;

        // POSIX has no unlink-by-handle. Move the entry to a private, previously unused
        // sibling name and verify the moved entry before unlinking anything.
        var held = ".codex-discard-" + Guid.NewGuid().ToString("N");
        if (RenamePosixWithoutReplace(parent, name, held) != 0)
            return;

        var deleted = false;
        try
        {
            beforeDirectoryRemove?.Invoke();
            using var moved = OpenPosixEntryAt(parent, held, directory);
            if (PosixIdentity(moved) == identity)
            {
                var removeDirectory = OperatingSystem.IsLinux() ? 0x200 : 0x80;
                deleted = UnlinkAt(parent, held, directory ? removeDirectory : 0) == 0;
            }
        }
        finally
        {
            // If another writer filled the original name, both entries survive.
            if (!deleted)
                RenamePosixWithoutReplace(parent, held, name);
        }
    }

    private static int RenamePosixWithoutReplace(SafeFileHandle parent, string from, string to)
        => OperatingSystem.IsLinux() ? RenameAt2(parent, from, parent, to, 1) : RenameAtMac(parent, from, parent, to, 4);

    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MakeDirectoryAt(SafeFileHandle parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint mode);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(SafeFileHandle parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags, uint mode);

    [DllImport("libc", EntryPoint = "unlinkat")]
    private static extern int UnlinkAt(SafeFileHandle parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);

    [DllImport("libc", EntryPoint = "renameat2")]
    private static extern int RenameAt2(SafeFileHandle fromParent, [MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        SafeFileHandle toParent, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);

    [DllImport("libc", EntryPoint = "renameatx_np")]
    private static extern int RenameAtMac(SafeFileHandle fromParent, [MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        SafeFileHandle toParent, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);

    [DllImport("libc", EntryPoint = "fgetattrlist")]
    private static extern int GetFdAttributes(SafeFileHandle fd, ref MacAttributeList attributes,
        out MacPathAttributes output, nuint length, nuint options);
}
