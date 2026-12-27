using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// A fifo this process holds open and does not feed until <see cref="Release"/>.
/// A git hook or clean/smudge filter blocks in the shell builtin <c>read</c> on that path.
/// The hook needs nothing from PATH, so Git for Windows sh still waits when <c>usr\bin</c>
/// (where <c>sleep</c> lives) is absent. The product timeout kills the hook, or the test
/// calls <see cref="Release"/> once it has observed the live step.
/// </summary>
internal sealed class ShellHold : IDisposable
{
    private readonly FileStream _gate;
    private bool _released;

    private ShellHold(string path, FileStream gate)
    {
        Path = path;
        _gate = gate;
    }

    public string Path { get; }

    /// <summary>One POSIX <c>sh</c> command. The redirect applies only to <c>read</c>, so a following <c>cat</c> still sees the original stdin.</summary>
    public string ReadCommand => "read _ < " + Quote(Path.Replace('\\', '/'));

    public static ShellHold Create()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "antiphon-hold-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, "hold");
        CreateFifo(path);
        // O_RDWR does not block, and it counts as the writer a later read needs in order to open.
        var gate = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        return new ShellHold(path, gate);
    }

    public void Release()
    {
        if (_released) return;
        _released = true;
        _gate.WriteByte((byte)'\n');
        _gate.Flush();
    }

    public void Dispose()
    {
        _gate.Dispose();
        var directory = System.IO.Path.GetDirectoryName(Path);
        try
        {
            if (directory is not null && Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CreateFifo(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (MkFifo(path, 0x1B6) != 0)
                throw new IOException("mkfifo failed: " + Marshal.GetLastPInvokeError());
            return;
        }

        // Git for Windows ships mkfifo.exe under usr\bin, which is not on PATH. The hook still uses only read.
        var mkfifo = FindGitTool("mkfifo.exe");
        var start = new ProcessStartInfo(mkfifo) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(path);
        using var process = Process.Start(start) ?? throw new IOException("mkfifo did not start: " + mkfifo);
        if (!process.WaitForExit(10_000) || process.ExitCode != 0)
            throw new IOException("mkfifo failed (" + mkfifo + ") exit " + process.ExitCode);
    }

    internal static string FindGitTool(string fileName)
    {
        var git = FindOnPath("git.exe") ?? FindOnPath("git");
        if (git is not null)
        {
            var root = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(git));
            if (root is not null)
            {
                foreach (var relative in new[] { System.IO.Path.Combine("usr", "bin", fileName), System.IO.Path.Combine("bin", fileName) })
                {
                    var candidate = System.IO.Path.Combine(root, relative);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }

        throw new FileNotFoundException("Git for Windows " + fileName + " was not found beside git.");
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var dir in path.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = System.IO.Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    private static string Quote(string path)
    {
        if (path.Contains('\'', StringComparison.Ordinal))
            throw new InvalidOperationException("fifo path must not contain a single quote");
        return "'" + path + "'";
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifo(string path, uint mode);
}
