using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Antiphon.GitInProcess;

/// <summary>
/// One snapshot for a worktree operation. Device numbers miss same-device bind mounts, including
/// a single file. Compare whole path components without inspecting anything inside the tree.
/// </summary>
internal sealed class WorktreeMounts(string[]? paths, string? physicalParent = null)
{
    internal static WorktreeMounts Read(string parent, Func<string[]>? read = null)
    {
        try
        {
            if (read is not null) return new(read());
            // An allowed root can itself be reached through a link. Resolve only its parent
            // directory, never descend into a slot or follow a link at its leaf.
            var resolved = InProcessGitReads.GitRealPath(parent);
            if (resolved is null) return new(null);
            if (OperatingSystem.IsWindows()) return new(MountedFolders(resolved).ToArray(), resolved);
            var drives = DriveInfo.GetDrives();
            if (drives.Length > 0) return new(Array.ConvertAll(drives, drive => drive.Name), resolved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { }
        return new(null);
    }

    internal string? Refusal(string path)
    {
        if (paths is null) return "no_follow_mount_unknown: " + path;
        if (physicalParent is not null)
            path = physicalParent.TrimEnd('/') + "/" + Path.GetFileName(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = path + "/";
        foreach (var mount in paths)
            if (mount.Equals(path, comparison) || mount.StartsWith(prefix, comparison))
                return "no_follow_mount: " + mount;
        return null;
    }

    // Windows DriveInfo lists drive letters only. Ask the volume containing the slot parent
    // for its mounted folders. Names returned by Find* are relative and end in a backslash.
    private static IEnumerable<string> MountedFolders(string parent)
    {
        const int noMoreFiles = 18;
        var buffer = new StringBuilder(32768);
        if (!GetVolumePathNameW(Path.GetFullPath(parent), buffer, buffer.Capacity))
            throw new Win32Exception();
        var volume = buffer.ToString();
        if (!GetVolumeNameForVolumeMountPointW(volume, buffer, buffer.Capacity))
            throw new Win32Exception();
        var search = FindFirstVolumeMountPointW(buffer.ToString(), buffer, buffer.Capacity);
        if (search == -1)
        {
            if (Marshal.GetLastWin32Error() != noMoreFiles) throw new Win32Exception();
            yield break;
        }
        try
        {
            do { yield return (volume + buffer).Replace('\\', '/').TrimEnd('/'); }
            while (FindNextVolumeMountPointW(search, buffer, buffer.Capacity));
            if (Marshal.GetLastWin32Error() != noMoreFiles) throw new Win32Exception();
        }
        finally { FindVolumeMountPointClose(search); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder volume, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string path, StringBuilder volume, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstVolumeMountPointW(string volume, StringBuilder name, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextVolumeMountPointW(nint search, StringBuilder name, int size);
    [DllImport("kernel32.dll")]
    private static extern bool FindVolumeMountPointClose(nint search);
}
