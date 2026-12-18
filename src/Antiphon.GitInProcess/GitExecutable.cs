using System.Diagnostics;

namespace Antiphon.GitInProcess;

/// <summary>
/// Bypass the extra Git for Windows launcher process only when the parent's executable search
/// identifies a single inner git.exe beside the winning cmd\git.exe. Any doubt keeps "git".
/// </summary>
internal static class GitExecutable
{
    private static readonly string[] InnerFolders = ["mingw64", "ucrt64", "clangarm64"];

    /// <summary>For configured server and runner children, after in-process eligibility has been decided.</summary>
    internal static void ApplyTo(ProcessStartInfo start)
    {
        // With MSYSTEM already set, git.exe can skip setting up PATH for hooks and helpers.
        if (!OperatingSystem.IsWindows() || start.FileName != "git"
            || start.Environment.TryGetValue("MSYSTEM", out var system) && !string.IsNullOrEmpty(system))
            return;

        string program;
        try { program = Current(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return;
        }
        start.FileName = program;
    }

    /// <summary>The program for a git child started now by this process.</summary>
    public static string Current() =>
        OperatingSystem.IsWindows()
            ? Resolve(Environment.GetEnvironmentVariable("PATH"), SearchedBeforePath(), File.Exists)
            : "git";

    /// <summary>
    /// The real git.exe beside the launcher Windows would start for "git", or "git". <paramref name="beforePath"/>
    /// are the folders CreateProcess searches before PATH; <paramref name="exists"/> answers for a full file path.
    /// </summary>
    internal static string Resolve(string? path, IReadOnlyList<string> beforePath, Func<string, bool> exists)
    {
        foreach (var folder in beforePath)
            if (string.IsNullOrEmpty(folder) || exists(Path.Combine(folder, "git.exe"))) return "git";
        if (string.IsNullOrEmpty(path)) return "git";
        foreach (var entry in path.Split(Path.PathSeparator))
        {
            if (entry.Length == 0) continue;
            // CreateProcess reads PATH entries as written: anything but a plain full folder is its to resolve.
            if (entry.Contains('"') || entry != entry.Trim() || !Path.IsPathFullyQualified(entry)) return "git";
            var candidate = Path.Combine(entry, "git.exe");
            if (!exists(candidate)) continue;
            var folder = entry.TrimEnd('\\', '/');
            if (!string.Equals(Path.GetFileName(folder), "cmd", StringComparison.OrdinalIgnoreCase)) return "git";
            var installation = Path.GetDirectoryName(folder);
            if (string.IsNullOrEmpty(installation)) return "git";
            var inner = InnerFolders.Select(name => Path.Combine(installation, name, "bin", "git.exe")).Where(exists).ToList();
            return inner.Count == 1 ? inner[0] : "git";
        }

        return "git";
    }

    // CreateProcess's search ahead of PATH for a bare "git": the parent's image folder, its current folder, the
    // 32-bit and 16-bit system folders and the Windows folder. An unknown folder (empty) keeps "git".
    private static IReadOnlyList<string> SearchedBeforePath()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return
        [
            Path.GetDirectoryName(Environment.ProcessPath) ?? "",
            Environment.CurrentDirectory,
            Environment.SystemDirectory,
            windows.Length == 0 ? "" : Path.Combine(windows, "System"),
            windows,
        ];
    }
}
