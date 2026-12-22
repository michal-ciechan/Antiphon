using System.Diagnostics;

namespace Antiphon.SessionRunner.Tests;

internal sealed class RunnerChildDirectories
{
    public string LogPath { get; }
    public string PtyHostDir { get; }

    private RunnerChildDirectories(string logPath, string ptyHostDir) =>
        (LogPath, PtyHostDir) = (logPath, ptyHostDir);

    public static RunnerChildDirectories Create(string fixtureRoot, string logPath, string ptyHostDir) =>
        new(logPath, ptyHostDir);

    public void ApplyTo(ProcessStartInfo info)
    {
        info.ArgumentList.Add("--SessionRunner:SessionLogPath");
        info.ArgumentList.Add(LogPath);
    }
}
