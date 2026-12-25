using System.Diagnostics;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// The platform shell as an owned child: path, name, interactive arguments and a started dummy. Used by the pty-host,
/// liveness and launch tests of every backend; formerly static members of <c>HerdrTestProcess</c>.
/// </summary>
internal static class TestShell
{
    public static string ShellPath => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
    public static string ShellName => OperatingSystem.IsWindows() ? "cmd.exe" : "sh";
    public static string[] InteractiveArgs => OperatingSystem.IsWindows()
        ? ["/d", "/q", "/k", "@echo off & prompt $G"] : ["-i"];

    public static string CreateOwnedUnixArgvChild(string root)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        Directory.CreateDirectory(root);
        var path = System.IO.Path.Combine(root, "owned-argv-child.sh");
        File.WriteAllText(path, "#!/bin/sh\n"
            + "if [ -n \"$ANTIPHON_TEST_ARGV\" ]; then\n"
            + "  printf '%s\\0' \"$@\" > \"${ANTIPHON_TEST_ARGV}.tmp\""
            + " && mv \"${ANTIPHON_TEST_ARGV}.tmp\" \"$ANTIPHON_TEST_ARGV\" || exit 1\n"
            + "fi\nwhile :; do sleep 1; done\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    public static Process StartDummy()
    {
        var start = new ProcessStartInfo(ShellPath)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in InteractiveArgs) start.ArgumentList.Add(arg);
        using var span = Antiphon.Tests.TestHelpers.TestTrace.ChunkSpan("test shell launch");
        return Process.Start(start) ?? throw new IOException("Owned shell child did not start.");
    }
}
