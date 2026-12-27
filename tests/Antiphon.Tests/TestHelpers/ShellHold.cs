using System.Runtime.InteropServices;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// A Git hook or filter waits using only shell builtins until the test calls <see cref="Release"/>
/// or the product timeout kills the shell. Unix reads a FIFO. Git for Windows reads a regular
/// file because an MSYS FIFO cannot be opened by a native FileStream.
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
    public string ReadCommand
    {
        get
        {
            var file = Quote(Path.Replace('\\', '/'));
            return OperatingSystem.IsWindows()
                ? $"while [ -f {file} ] && ! read _ < {file}; do :; done"
                : $"read _ < {file}";
        }
    }

    public static ShellHold Create()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "antiphon-hold-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, "hold");
        if (!OperatingSystem.IsWindows() && MkFifo(path, 0x1B6) != 0)
            throw new IOException("mkfifo failed: " + Marshal.GetLastPInvokeError());
        // O_RDWR does not block, and it counts as the writer a later read needs in order to open.
        var mode = OperatingSystem.IsWindows() ? FileMode.CreateNew : FileMode.Open;
        var gate = new FileStream(path, mode, FileAccess.ReadWrite, FileShare.ReadWrite);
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

    private static string Quote(string path) => "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifo(string path, uint mode);
}
