using System.Diagnostics;

namespace Antiphon.SessionRunner.Tests;

internal sealed class RunnerChildDirectories
{
    public string LogPath { get; }
    public string PtyHostDir { get; }

    private RunnerChildDirectories(string logPath, string ptyHostDir) =>
        (LogPath, PtyHostDir) = (logPath, ptyHostDir);

    public static RunnerChildDirectories Create(string fixtureRoot) => Create(fixtureRoot, ".", "pty-hosts");

    // Admit both paths before the first write. The fixture exclusively owns the tree from here on.
    public static RunnerChildDirectories Create(string fixtureRoot, string logPath, string ptyHostDir)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fixtureRoot));
        var logs = Path.TrimEndingDirectorySeparator(Path.GetFullPath(logPath, root));
        var hosts = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ptyHostDir, root));
        var relativeLogs = Path.GetRelativePath(root, logs);
        var relativeHosts = Path.GetRelativePath(root, hosts);
        RequireInside(relativeLogs, nameof(logPath));
        RequireInside(relativeHosts, nameof(ptyHostDir));
        if (Inspect(root))
        {
            InspectChildren(root, relativeLogs);
            InspectChildren(root, relativeHosts);
        }
        return new(logs, hosts);
    }

    private static void RequireInside(string relative, string parameter)
    {
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Runner directory is outside the fixture root.", parameter);
    }

    private static void InspectChildren(string directory, string relative)
    {
        if (relative == ".") return;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            directory = Path.Combine(directory, part);
            if (!Inspect(directory)) break;
        }
    }

    private static bool Inspect(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"Runner directory contains a reparse point at {path}.");
        return true;
    }

    public void ApplyTo(ProcessStartInfo info)
    {
        // The persisted provider loads after command-line options. Opt out before it can read its file.
        info.ArgumentList.Add("--Settings:DatabaseOverrides:Enabled");
        info.ArgumentList.Add("false");
        info.ArgumentList.Add("--PhoneHome:Enabled");
        info.ArgumentList.Add("false");
        info.ArgumentList.Add("--SessionRunner:SessionLogPath");
        info.ArgumentList.Add(LogPath);
        info.ArgumentList.Add("--SessionRunner:PtyHostDir");
        info.ArgumentList.Add(PtyHostDir);
    }
}
