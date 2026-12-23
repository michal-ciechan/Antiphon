namespace Antiphon.Tests.TestHelpers;

internal static class PowerShellLocator
{
    internal static string ResolveInstalledPowerShell(string? searchPath)
    {
        var path = searchPath ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.GetFullPath(Path.Combine(directory, "pwsh.exe"));
            if (IsWindowsAppExecutionAlias(candidate) ||
                !File.Exists(candidate) || (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                continue;
            return candidate;
        }
        throw new FileNotFoundException("Windows qualification requires a regular installed pwsh.exe on PATH; App Execution Aliases are not supported.");
    }

    internal static bool IsWindowsAppExecutionAlias(string path) =>
        path.Replace('/', '\\').Contains("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase);
}
