using System.Runtime.InteropServices;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>The identity of a folder is kept in a file beside it, so that a server started later still knows it for its own.</summary>
internal sealed class ScratchFolders : IScratchFolders
{
    private const string Record = ".made-here";

    /// <summary>The walk's delete; a test replaces it.</summary>
    internal WorktreeRenames Renames { get; init; } = WorktreeRenames.System;

    public void Make(string folder)
    {
        if (WorktreeNoFollowDelete.ReadPathAttributes(folder) is not null) throw new IOException($"{folder} exists already");
        Directory.CreateDirectory(folder);
        File.WriteAllText(folder + Record, WorktreeNoFollowDelete.DirectoryIdentity(Real(folder)));
    }

    public string? Delete(string folder)
    {
        try
        {
            if (WorktreeNoFollowDelete.ReadPathAttributes(folder) is { } attributes)
            {
                var real = Real(folder);
                // A server that stopped inside Make leaves an empty folder. This delete could take nothing with it.
                if (!attributes.HasFlag(FileAttributes.ReparsePoint) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(real);
                else if (!File.Exists(folder + Record)) return $"{folder} was left: it is not known to be this server's";
                else if (Lasting(WorktreeNoFollowDelete.DirectoryIdentity(real)) != Lasting(File.ReadAllText(folder + Record)))
                    return $"{folder} was left: it is not the folder that was made there";
                else WorktreeNoFollowDelete.DeleteSettled(real, preserveNestedRepositories: false, Renames);
                // On Windows the name stays while something holds the folder open.
                if (WorktreeNoFollowDelete.ReadPathAttributes(folder) is not null) return $"{folder} was left: something holds it open";
            }
            if (File.Exists(folder + Record)) File.Delete(folder + Record);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{folder} was left: {ex.Message}";
        }
    }

    // A container gets another device number for the same file system at every start. The inode and its time of birth stay, and
    // together they are enough; without a time of birth the whole identity counts.
    private static string Lasting(string identity) =>
        identity.Split(':') is [var system, _, _, var inode, var birth] ? $"{system}:{inode}:{birth}" : identity;

    // The walk refuses a link on the way to the folder, and a temporary or configured root may be behind one.
    private static string Real(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (OperatingSystem.IsWindows()) return WorktreePathLimit.ExtendedWindowsPath(full);
        var parent = realpath(Path.GetDirectoryName(full)!, IntPtr.Zero);
        if (parent == IntPtr.Zero) throw new IOException("the folder it is in cannot be read");
        try { return Path.Combine(Marshal.PtrToStringUTF8(parent)!, Path.GetFileName(full)); }
        finally { free(parent); }
    }

    [DllImport("libc")]
    private static extern IntPtr realpath(string path, IntPtr resolved);

    [DllImport("libc")]
    private static extern void free(IntPtr pointer);
}
