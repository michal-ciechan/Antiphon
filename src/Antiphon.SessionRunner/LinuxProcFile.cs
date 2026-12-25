namespace Antiphon.SessionRunner;

// Same rule as Antiphon.HostCleanup.Checkpoints.LinuxProcFile. The runner does not reference
// that assembly. ESRCH during a /proc/<pid> read is errno 3 in the low 16 bits of HResult.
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
