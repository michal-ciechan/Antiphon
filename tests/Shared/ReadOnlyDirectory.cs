using System.Diagnostics;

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

    internal static void Delete(string path, Action<string, bool> delete, bool attributesCleared = false)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.Filesystem, "delete-tree");
        if (!attributesCleared && Directory.Exists(path))
            ClearReadOnly(path);

        // The fixture owns the tree and has joined its writers. A failed recursive delete can
        // already have removed siblings. Retry just the remaining delete, never the test body.
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                delete(path, true);
                return;
            }
            catch (IOException error) when ((uint)error.HResult is 0x80070020 or 0x80070021)
            {
                var remaining = TimeSpan.FromSeconds(3) - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    throw new IOException($"Fixture delete failed for {path} (0x{error.HResult:X8}): {error.Message}. {Holders(path)}", error);
                Thread.Sleep(remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100));
            }
        }
    }

    private static string Holders(string root)
    {
        if (!OperatingSystem.IsWindows()) return "holder unknown: Restart Manager requires Windows";
        try
        {
            // Restart Manager takes files, not directories. Query the survivors in one session
            // without parsing a localized exception message or following directory links.
            var files = Directory.EnumerateFiles(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false,
            }).Take(128).ToArray();
            if (files.Length == 0) return "holder unknown: no remaining file for Restart Manager";
            return Task.Run(() => WindowsFileLockOwners.QueryFiles(files))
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
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);

        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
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
