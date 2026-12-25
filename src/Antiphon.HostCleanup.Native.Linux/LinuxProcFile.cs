namespace Antiphon.HostCleanup.Checkpoints;

// ESRCH (errno 3) is what the kernel returns when a /proc/<pid> file was opened and the
// process was reaped before the read. The runtime throws IOException, not FileNotFoundException
// or DirectoryNotFoundException. The low 16 bits are the errno, whether or not the runtime
// also sets the Win32 facility bit. Any other IOException stays an IOException.
internal static class LinuxProcFile
{
    internal static bool EndedDuringRead(Exception exception) =>
        exception is IOException io
        && exception is not FileNotFoundException
        && exception is not DirectoryNotFoundException
        && (io.HResult & 0xFFFF) == 3;

    internal static string ReadAllText(string path, Func<string, string>? read = null)
    {
        try
        {
            return (read ?? File.ReadAllText)(path);
        }
        catch (IOException ex) when (EndedDuringRead(ex))
        {
            throw new FileNotFoundException("process exited during read", path, ex);
        }
    }
}
