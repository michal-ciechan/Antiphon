using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Deletes a fixture directory that may contain read-only git loose objects.
/// Windows <see cref="Directory.Delete(string, bool)"/> does not clear that bit and throws
/// <see cref="UnauthorizedAccessException"/>. A directory link is not walked.
/// </summary>
internal static class ReadOnlyDirectory
{
    public static void Delete(string path) =>
        Delete(path, static (candidate, recursive) => Directory.Delete(candidate, recursive));

    /// <param name="linksAbsent">The caller has just listed the whole tree and found no link: the walk that unlinks child
    /// links is left to a retry, after a first delete was refused.</param>
    internal static void Delete(string path, Action<string, bool> delete, bool attributesCleared = false, bool linksAbsent = false)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.Filesystem, "delete-tree");
        // A root that is itself a link is only unlinked. Walking it would enter the outside target.
        if (IsReparsePoint(path))
        {
            Retry(path, () => delete(path, false));
            return;
        }

        if (!attributesCleared && Directory.Exists(path))
            ClearReadOnly(path);

        // Recursive delete records access denied on a child junction and leaves the root.
        // Unlink those links first, then delete the real tree. Access denied retries with a sharing violation.
        Retry(path, () =>
        {
            if (!linksAbsent && Directory.Exists(path) && !IsReparsePoint(path))
                UnlinkChildLinks(path);
            linksAbsent = false;
            delete(path, true);
        });
    }

    private static void Retry(string path, Action delete)
    {
        // The fixture owns the tree and has joined its writers. A failed recursive delete can
        // already have removed siblings. Retry just the remaining delete, never the test body.
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                delete();
                return;
            }
            catch (Exception error) when (error is UnauthorizedAccessException
                || error is IOException && (uint)error.HResult is 0x80070020 or 0x80070021 or 0x80070005)
            {
                var remaining = TimeSpan.FromSeconds(3) - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    throw new IOException($"Fixture delete failed for {path} (0x{error.HResult:X8}): {error.Message}. {Holders(path)}", error);
                Thread.Sleep(remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100));
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void UnlinkChildLinks(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
        {
            AttributesToSkip = 0,
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
        }))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(entry);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                // Not the injected delegate: sharing witnesses count that delegate's calls.
                if ((attributes & FileAttributes.Directory) != 0)
                    Directory.Delete(entry, recursive: false);
                else
                    File.Delete(entry);
                continue;
            }

            if ((attributes & FileAttributes.Directory) != 0)
                UnlinkChildLinks(entry);
        }
    }

    private static string Holders(string root)
    {
        if (!OperatingSystem.IsWindows()) return "holder unknown: Restart Manager requires Windows";
        try
        {
            return Task.Run(() => WindowsLockDiagnostics.QueryTree(root))
                .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            return "holder query failed: " + ex.Message;
        }
    }

    internal static void ClearReadOnly(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) return;
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);

        if ((attributes & FileAttributes.Directory) == 0)
            return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", new EnumerationOptions
        {
            AttributesToSkip = 0,
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
        }))
            ClearReadOnly(entry);
    }
}

// Shared by fixture teardown and the isolated WindowsFileLockOwners worker.
// Observation only. A lock is never permission to stop a process.
internal static class WindowsLockDiagnostics
{
    internal static string QueryTree(string root)
    {
        // A partial recursive delete leaves the locked files and their ancestors. Restart
        // Manager accepts only files. A process can also pin an otherwise empty directory.
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return "holder unknown: linked root";
        var options = new EnumerationOptions { RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        var files = Directory.EnumerateFiles(root, "*", options).Take(128).ToArray();
        if (files.Length != 0)
            return $"remaining file: {files[0]}; {QueryFiles(files)}";

        foreach (var path in Directory.EnumerateDirectories(root, "*", options).Prepend(root).Take(128))
        {
            using var handle = CreateFileW(path, 0x80 /* FILE_READ_ATTRIBUTES */, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, FileMode.Open, 0x02200000 /* BACKUP_SEMANTICS | OPEN_REPARSE_POINT */, IntPtr.Zero);
            if (handle.IsInvalid) continue;
            // FileProcessIdsUsingFileInformation: ULONG count then pointer-aligned process IDs.
            var ids = new nuint[513];
            if (NtQueryInformationFile(handle, out _, ids, (uint)(ids.Length * IntPtr.Size), 47) != 0) continue;
            foreach (var pid in ids.Skip(1).Take((int)(uint)ids[0]).Select(id => (int)id))
            {
                if (pid == Environment.ProcessId) continue; // Our diagnostic handle.
                try
                {
                    using var process = Process.GetProcessById(pid);
                    return $"directory {path} holder pid={pid} image={process.ProcessName}";
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                { return $"directory {path} holder pid={pid} image=unknown ({ex.Message})"; }
            }
        }
        return "holder unknown: no remaining file or visible directory owner";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { internal IntPtr Status, Information; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(SafeFileHandle handle, out IoStatusBlock status,
        [Out] nuint[] buffer, uint length, int informationClass);

    internal static string QueryFiles(string[] paths)
    {
        var key = new StringBuilder(33);
        var status = RmStartSession(out var session, 0, key);
        if (status != 0) return "holder unknown: RmStartSession=" + status;
        try
        {
            status = RmRegisterResources(session, (uint)paths.Length, paths, 0, IntPtr.Zero, 0, IntPtr.Zero);
            if (status != 0) return "holder unknown: RmRegisterResources=" + status;
            uint count = 0;
            status = RmGetList(session, out var needed, ref count, null, out _);
            for (var attempt = 0; status == 234 && attempt < 3; attempt++)
            {
                if (needed > 512) return "holder unknown: owner list exceeds diagnostic bound";
                var rows = new ProcessInfo[needed];
                count = needed;
                status = RmGetList(session, out needed, ref count, rows, out _);
                if (status != 0) continue;
                if (count == 0) return "holder unknown: empty owner list";
                return string.Join("; ", rows.Take((int)count).Select(Describe));
            }
            return "holder unknown: " + (status == 0 ? "empty owner list" : $"RmGetList={status}; partial query");
        }
        finally { RmEndSession(session); }
    }

    private static string Describe(ProcessInfo row)
    {
        var fileTime = ((long)(uint)row.Process.Start.dwHighDateTime << 32) | (uint)row.Process.Start.dwLowDateTime;
        var start = DateTime.FromFileTimeUtc(fileTime);
        var image = "unknown";
        try
        {
            using var process = Process.GetProcessById(row.Process.Pid);
            if (process.StartTime.ToUniversalTime() == start)
                image = process.MainModule?.FileName ?? process.ProcessName;
            else image = "unknown: generation changed";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        { image = "unknown: unreadable"; }
        return $"holder pid={row.Process.Pid} start={start.Ticks} application={row.Application} service={row.Service} image={image}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UniqueProcess { internal int Pid; internal FILETIME Start; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        internal UniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Application;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string Service;
        internal int Type;
        internal uint Status, SessionId;
        [MarshalAs(UnmanagedType.Bool)] internal bool Restartable;
    }
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] names, uint applications, IntPtr processes, uint services, IntPtr serviceNames);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[]? info, out uint reasons);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
