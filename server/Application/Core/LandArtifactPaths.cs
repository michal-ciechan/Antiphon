using System.Text;

namespace Antiphon.Server.Infrastructure.Git;

internal static class LandArtifactPaths
{
    internal static void CreateOwned(string path, string owner)
    {
        RequireNoLinks(path);
        if (Path.Exists(path)) throw new IOException("pre-existing-output");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var marker = new FileStream(Path.Combine(path, "owner.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        marker.Write(Encoding.UTF8.GetBytes(owner));
    }

    internal static string CreateResultsDirectory(string output)
    {
        var path = Path.Combine(output, "results-" + Guid.NewGuid().ToString("N"));
        CreateOwned(path, """{"owner":"antiphon-land-results","version":1}""");
        return path;
    }

    internal static void RequireNoLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("linked-output");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
