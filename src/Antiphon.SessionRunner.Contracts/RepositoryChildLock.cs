using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

public enum ChildLockState { Held, Free, Missing, Unknown }

/// <summary>A journal entry is replaced on PID save. Its lock must stay on the same inode.</summary>
public sealed class RepositoryChildLock : IDisposable
{
    private readonly IDisposable _owner;
    private readonly string _path;
    private int _disposed;

    private RepositoryChildLock(string path, IDisposable owner) => (_path, _owner) = (path, owner);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_owner is not SafeFileHandle handle)
        {
            _owner.Dispose();
            return;
        }

        // A concurrent fork shares our open file description until exec. Revoke
        // the gate's /proc fd before unlocking that description, so a delayed
        // gate can never prove overlap after recovery has observed Free. The
        // nominated child holds a separate description. If dup fails, close
        // alone leaves any fork copies fencing until exec.
        const int duplicateCloseOnExec = 1030; // F_DUPFD_CLOEXEC
        using var copy = new SafeFileHandle(Fcntl(handle, duplicateCloseOnExec, 0), ownsHandle: true);
        handle.Dispose();
        if (!copy.IsInvalid) Flock(copy, Unlock);
    }

    public SafeFileHandle WindowsHandle => ((FileStream)_owner).SafeFileHandle;

    // An old Linux reader probes with LOCK_SH. It must see Missing (fail closed),
    // never mistake the new shared holders for a free legacy lock.
    private static string LockPath(string entry, bool legacy = false) =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(entry)!)!, "child-locks",
            Path.GetFileNameWithoutExtension(entry) + (OperatingSystem.IsLinux() && !legacy ? ".shared.lock" : ".lock"));

    public static RepositoryChildLock Create(string entry)
    {
        var path = LockPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!OperatingSystem.IsLinux())
            return new(path, new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));

        // Never clear CLOEXEC on the server, even briefly. An unrelated spawn can
        // run concurrently with any part of the journal's lifetime, including Start.
        const int createExclusive = CloseOnExec | 2 | 0x40 | 0x80; // O_RDWR | O_CREAT | O_EXCL
        var handle = new SafeFileHandle(Open(path, createExclusive, 0x180), ownsHandle: true); // 0600
        if (!handle.IsInvalid && Flock(handle, LockShared | NonBlocking) == 0) return new(path, handle);
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        handle.Dispose();
        throw new IOException($"Cannot lock repository child {path}", error);
    }

    // Only the designated child opens an inheritable descriptor. Check for overlap
    // AFTER locking: if the server died before the handoff, recovery may already
    // have admitted another writer. Never exec in that case. The command and its
    // arguments are positional parameters, never shell source. Exec preserves PID.
    private const string TakeLock = """
        exec 9<"$1" || exit 125
        /usr/bin/flock -sn 9 && [ "$2" -ef /proc/self/fd/9 ] || exit 125
        shift 2
        command -v "$1" >/dev/null || { printf '\002' >&2; exit 127; }
        printf '\001' >&2 || exit 125
        exec "$@"
        """;

    internal void PrepareLinuxStart(ProcessStartInfo start)
    {
        var handle = (SafeFileHandle)_owner;
        ObjectDisposedException.ThrowIf(handle.IsClosed, this);
        start.RedirectStandardError = true;
        var args = start.ArgumentList;
        args.Insert(0, start.FileName);
        args.Insert(0, $"/proc/{Environment.ProcessId}/fd/{handle.DangerousGetHandle()}");
        args.Insert(0, _path);
        args.Insert(0, "repository-child");
        args.Insert(0, TakeLock);
        args.Insert(0, "-c");
        start.FileName = "/bin/sh";
    }

    public Process Start(ProcessStartInfo start)
    {
        if (!OperatingSystem.IsLinux()) return Process.Start(start)!;
        PrepareLinuxStart(start);
        var child = Process.Start(start)!;
        try
        {
            // Consume exactly the gate byte, leaving the command's stderr intact.
            // Returning only after acquisition also covers an immediate owner close.
            var reply = new byte[1];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var read = child.StandardError.BaseStream.ReadAsync(reply, timeout.Token).AsTask().GetAwaiter().GetResult();
            if (read == 1 && reply[0] == 1) return child;
            if (read == 1 && reply[0] == 2) throw new Win32Exception(2);
            throw new IOException("repository_child_lock_handoff_failed");
        }
        catch
        {
            using (child)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                child.WaitForExit();
            }
            throw;
        }
        finally { GC.KeepAlive(_owner); }
    }

    public static ChildLockState Read(string entry)
    {
        var state = ReadPath(LockPath(entry));
        return state == ChildLockState.Missing && OperatingSystem.IsLinux()
            ? ReadPath(LockPath(entry, legacy: true)) : state;
    }

    private static ChildLockState ReadPath(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return ChildLockState.Unknown;
            if (!OperatingSystem.IsLinux())
            {
                using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return ChildLockState.Free;
            }
            using var handle = new SafeFileHandle(Open(path, CloseOnExec, 0), ownsHandle: true);
            if (handle.IsInvalid) return ChildLockState.Unknown;
            if (Flock(handle, LockExclusive | NonBlocking) == 0)
            {
                Flock(handle, Unlock); // A concurrent fork must not retain the probe either.
                return ChildLockState.Free;
            }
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
        try
        {
            File.Delete(LockPath(entry));
            if (OperatingSystem.IsLinux()) File.Delete(LockPath(entry, legacy: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private const int CloseOnExec = 0x80000, LockShared = 1, LockExclusive = 2, NonBlocking = 4, Unlock = 8;

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int Fcntl(SafeFileHandle handle, int command, int value);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags, int mode);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle handle, int operation);
}
