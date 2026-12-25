namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-2737: the one git setting for a throwaway test repository. On a busy server2 disk, file writes and fsyncs wait
/// in the ext4 journal and single git commands took 30 s and more. A scratch repository needs no durability: no fsync
/// (<c>core.fsync=none</c>), no automatic gc (<c>gc.auto=0</c>) and no automatic maintenance
/// (<c>maintenance.auto=false</c>). The setting is written into the repository's own <c>.git/config</c>, so every git
/// process on it (the fixture's and the product's under test) reads it without another child process. Where it is small,
/// the repository lives in memory (<see cref="CreateDirectory"/>). Never a real repository: <see cref="Apply"/> refuses
/// a folder outside the temp folder and the memory root.
/// </summary>
public static class ScratchGitSettings
{
    public const string ConfigText = "[core]\n\tfsync = none\n[gc]\n\tauto = 0\n[maintenance]\n\tauto = false\n";

    /// <summary>Memory-backed <c>/dev/shm</c> on Linux where it exists, otherwise the temp folder.</summary>
    public static string MemoryRoot { get; } = OperatingSystem.IsLinux() && Directory.Exists("/dev/shm")
        ? "/dev/shm"
        : Path.GetTempPath();

    /// <summary>A new empty folder under <see cref="MemoryRoot"/>; the caller deletes it.</summary>
    public static string CreateDirectory(string prefix) =>
        Directory.CreateDirectory(Path.Combine(MemoryRoot, prefix + Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>Appends <see cref="ConfigText"/> to <paramref name="repository"/>'s <c>.git/config</c> after <c>git init</c>.</summary>
    public static void Apply(string repository)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository)) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!Under(full, MemoryRoot, comparison) && !Under(full, Path.GetTempPath(), comparison))
            throw new InvalidOperationException($"scratch git settings are for throwaway repositories only, not {repository}");
        File.AppendAllText(Path.Combine(full, ".git", "config"), ConfigText);
    }

    private static bool Under(string path, string root, StringComparison comparison) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, comparison);
}
