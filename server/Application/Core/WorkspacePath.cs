using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

internal static class WorkspacePath
{
    public static string DesktopLaunchDirectory(AgentTask task) =>
        task.WorktreePath ?? task.WorkingDirectory;

    /// <summary>
    /// True when <paramref name="candidate"/> is <paramref name="root"/> or sits beneath it.
    /// Compares normalised, separator-terminated paths so "C:\src\antiphon-evil" is NOT treated as
    /// being inside "C:\src\antiphon" — a plain StartsWith would let that through.
    /// </summary>
    public static bool IsWithinRoot(string candidate, string root)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(root))
            return false;

        string fullCandidate, fullRoot;
        try
        {
            fullCandidate = NormalizeSeparators(Path.GetFullPath(candidate));
            fullRoot = NormalizeSeparators(Path.GetFullPath(root));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(fullCandidate, fullRoot, comparison))
            return true;

        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(prefix, comparison);
    }

    /// <summary>Trailing-separator-trimmed, single-separator-style path for comparison.</summary>
    public static string NormalizeSeparators(string path)
    {
        var normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return normalized.Length > 3 && normalized.EndsWith(Path.DirectorySeparatorChar)
            ? normalized.TrimEnd(Path.DirectorySeparatorChar)
            : normalized;
    }
}
