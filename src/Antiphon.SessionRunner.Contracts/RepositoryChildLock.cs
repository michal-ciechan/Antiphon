using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

public enum ChildLockState { Held, Free, Missing, Unknown }

/// <summary>A journal entry is replaced on PID save. Its lock must stay on the same inode.</summary>
public static class RepositoryChildLock
{
    private static string LockPath(string entry) => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(entry)!)!,
        "child-locks", Path.GetFileNameWithoutExtension(entry) + ".lock");

    public static IDisposable Create(string entry)
    {
        var path = LockPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!OperatingSystem.IsLinux())
            return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

        // No O_CLOEXEC and no LOCK_UN. Only the last close, including inherited copies,
        // releases this open file description. FileStream does both things we must avoid.
        const int createExclusive = 2 | 0x40 | 0x80; // O_RDWR | O_CREAT | O_EXCL
        var handle = new SafeFileHandle(Open(path, createExclusive, 0x180), ownsHandle: true); // 0600
        if (!handle.IsInvalid && Flock(handle, LockExclusive | NonBlocking) == 0) return handle;
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        handle.Dispose();
        throw new IOException($"Cannot lock repository child {path}", error);
    }

    public static ChildLockState Read(string entry)
    {
        var path = LockPath(entry);
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return ChildLockState.Unknown;
            if (!OperatingSystem.IsLinux())
            {
                using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return ChildLockState.Free;
            }
            const int readOnly = 0x80000; // O_RDONLY | O_CLOEXEC
            using var handle = new SafeFileHandle(Open(path, readOnly, 0), ownsHandle: true);
            if (handle.IsInvalid) return ChildLockState.Unknown;
            if (Flock(handle, LockShared | NonBlocking) == 0) return ChildLockState.Free;
            return IsHeldCode(Marshal.GetLastPInvokeError()) ? ChildLockState.Held : ChildLockState.Unknown;
        }
        catch (FileNotFoundException) { return ChildLockState.Missing; }
        catch (DirectoryNotFoundException) { return ChildLockState.Missing; }
        catch (IOException ex) when (IsHeldCode(ex.HResult)) { return ChildLockState.Held; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ChildLockState.Unknown; }
    }

    // The one code by which each system says that another handle holds the lock. Every other failure stays Unknown.
    private static bool IsHeldCode(int code) => code == (
        OperatingSystem.IsWindows() ? unchecked((int)0x80070020) // ERROR_SHARING_VIOLATION
        : OperatingSystem.IsMacOS() ? 35 // EWOULDBLOCK
        : 11); // EAGAIN

    // Called only after removing the entry. A leftover empty lock file has no effect.
    public static void Delete(string entry)
    {
        try { File.Delete(LockPath(entry)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private const int LockShared = 1, LockExclusive = 2, NonBlocking = 4;

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags, int mode);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle handle, int operation);
}
