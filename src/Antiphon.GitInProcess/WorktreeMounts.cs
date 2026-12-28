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
            if (OperatingSystem.IsWindows()) return new(WindowsVolumePaths(), resolved);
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

    // The runner is not elevated. Enumerate volume GUIDs and ask for all their DOS paths,
    // including mounted folders. Ordinary junctions are not volume paths.
    private static string[] WindowsVolumePaths()
    {
        const int noMoreFiles = 18, moreData = 234;
        var paths = new List<string>();
        var volume = new StringBuilder(64);
        var buffer = new char[512];
        var search = FindFirstVolumeW(volume, volume.Capacity);
        if (search == -1) throw new Win32Exception();
        try
        {
            do
            {
                var name = volume.ToString();
                int length;
                while (!GetVolumePathNamesForVolumeNameW(name, buffer, buffer.Length, out length))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != moreData || length <= buffer.Length) throw new Win32Exception(error);
                    buffer = new char[length];
                }
                // MULTI_SZ includes embedded NULs. A StringBuilder would lose every alias after the first.
                foreach (var path in new string(buffer, 0, length).Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    paths.Add(path.Replace('\\', '/').TrimEnd('/'));
            }
            while (FindNextVolumeW(search, volume, volume.Capacity));
            if (Marshal.GetLastWin32Error() != noMoreFiles) throw new Win32Exception();
            return paths.ToArray();
        }
        finally { FindVolumeClose(search); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstVolumeW(StringBuilder volume, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextVolumeW(nint search, StringBuilder volume, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string volume, [Out] char[] paths, int size, out int length);
    [DllImport("kernel32.dll")]
    private static extern bool FindVolumeClose(nint search);
}
