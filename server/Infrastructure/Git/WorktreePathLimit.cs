using Antiphon.Server.Application.Dtos;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// CARD-1714 (Debug 52410842 item 2): the longest path <see cref="WorktreeNoFollowDelete"/> can open. On Windows
/// it opens each entry with a plain <c>CreateFileW</c>, without the <c>\\?\</c> prefix, so an entry whose full
/// path is <see cref="WindowsMaxPath"/> characters or longer cannot be deleted. A removal that had set the tree
/// aside and dropped its registration would stop there, Partial, and every retry would stop at the same entry.
/// The same call cannot name an entry whose last part Win32 rewrites or refuses (<see cref="IsUnsupportedName"/>), such
/// as the <c>nul</c> Git Bash leaves for <c>2&gt;nul</c>: a directory listing shows it, and no open reaches it.
/// Guarded removal measures the tree under the name it will have once set aside (longer than the original by the
/// <c>.removing-</c> suffix) and refuses while nothing has moved. The no-follow delete on Linux has no such limit
/// (PATH_MAX 4096 is never approached), so <see cref="System"/> measures nothing there.
/// </summary>
public sealed class WorktreePathLimit(int? limit)
{
    /// <summary>MAX_PATH: a path of this many characters or more does not fit with its terminator.</summary>
    public const int WindowsMaxPath = 260;

    public static WorktreePathLimit System { get; } = new(OperatingSystem.IsWindows() ? WindowsMaxPath : null);

    public int? Limit => limit;

    /// <summary>The refusal code of an entry past the limit.</summary>
    public const string TooLong = WorktreeRemovalReasons.PathTooLong;

    /// <summary>The refusal code of an entry whose name Win32 cannot open.</summary>
    public const string UnsupportedName = WorktreeRemovalReasons.PathNameUnsupported;

    /// <summary>
    /// The first entry of <paramref name="tree"/> the delete could not open: its full path, named as it will be under
    /// <paramref name="aside"/>, reaches the limit, or its name is one Win32 cannot open (then the path it has now is
    /// given). Null when every entry can be opened or there is no limit. Read-only and never follows a link. The walk
    /// itself is long-path capable: it enumerates through the extended-length form on Windows, which also shows such names.
    /// </summary>
    public (string Reason, string Path)? FirstUnopenable(string tree, string aside)
    {
        if (limit is not { } max) return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tree));
        var asideRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(aside));
        if (asideRoot.Length >= max) return (TooLong, asideRoot);
        var start = ExtendedWindowsPath(root);
        var pending = new Stack<string>();
        pending.Push(start);
        while (pending.Count != 0)
        {
            foreach (var entry in new DirectoryInfo(pending.Pop()).EnumerateFileSystemInfos("*", ListOnly))
            {
                // Children are named under the string the walk started from, so the tail is the relative name.
                var tail = entry.FullName[start.Length..];
                if (IsUnsupportedName(entry.Name)) return (UnsupportedName, root + tail);
                if (asideRoot.Length + tail.Length >= max) return (TooLong, asideRoot + tail);
                if ((entry.Attributes & FileAttributes.Directory) != 0 && (entry.Attributes & FileAttributes.ReparsePoint) == 0)
                    pending.Push(entry.FullName);
            }
        }
        return null;
    }

    /// <summary>
    /// Whether a plain Win32 path cannot name this entry: a trailing dot or space is dropped from it, a DOS device name
    /// opens the device (with any extension before Windows 11, which only then made <c>nul.txt</c> an ordinary file), and
    /// some characters are invalid. The names are checked here and not through <c>Path.GetFullPath</c>, whose answer
    /// for a device name depends on the Windows version. A name refused without need only holds the tree.
    /// </summary>
    internal static bool IsUnsupportedName(string name)
    {
        if (name.Length == 0 || name[^1] is '.' or ' ' || name.AsSpan().IndexOfAny("<>:\"|?*\\") >= 0 || name.Any(c => c < ' '))
            return true;
        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && stem[3] is >= '0' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3';
    }

    internal static string ExtendedWindowsPath(string path)
    {
        if (!OperatingSystem.IsWindows() || path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    private static readonly EnumerationOptions ListOnly = new()
    {
        RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false,
    };
}
