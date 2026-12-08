namespace Antiphon.AppHost;

internal static class ClientNodeExecutable
{
    public static string Resolve(string? path)
    {
        foreach (var entry in (path ?? "").Split(Path.PathSeparator))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;

            var executable = Path.Combine(directory, "node.exe");
            if (File.Exists(executable))
                return executable;
        }

        throw new InvalidOperationException("The Windows AppHost client requires node.exe in an absolute directory on PATH. Install Node.js or add its installation directory to PATH.");
    }
}
