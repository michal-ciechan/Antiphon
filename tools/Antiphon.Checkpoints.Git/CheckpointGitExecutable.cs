namespace Antiphon.Checkpoints;

/// <summary>
/// The program the adapter's git children start. "git" everywhere, except where Windows would start Git for Windows'
/// launcher, <c>&lt;Git&gt;\cmd\git.exe</c>: that launcher only sets up its environment and starts
/// <c>&lt;Git&gt;\&lt;mingw64|ucrt64|clangarm64&gt;\bin\git.exe</c> of the same installation as a second process (with its own
/// console host), so a checkpoint run paid three processes per git read. Here the adapter starts that git.exe directly.
/// <para>
/// The trust and resolution rules do not change: the installation is the one Windows would have picked for "git"
/// (the same search CreateProcess makes: the parent's image folder, its current folder, the system folders, then
/// PATH in order), and any doubt keeps "git": a git.exe found before PATH, a quoted or relative PATH entry ahead of
/// the hit, a first git.exe that is not in a folder named cmd, no inner git.exe or more than one. The children run
/// only builtins with system and global config, hooks, fsmonitor, external diff, attributes and filter/textconv
/// drivers switched off (CheckpointProcessRunner.HardenGit and the driver lookup), so nothing the launcher adds to the
/// environment (its PATH prefix for helper programs, MSYSTEM) reaches anything they run; HOME, when unset, git.exe
/// derives the same way the launcher does. The arguments, the environment the adapter sets and the hardening are the
/// same for either program.
/// </para>
/// </summary>
internal static class CheckpointGitExecutable
{
    private static readonly string[] InnerFolders = ["mingw64", "ucrt64", "clangarm64"];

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
