namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// Creates a directory reparse point for link-rejection tests. A symbolic link needs a privilege an
/// ordinary Windows account may not hold, so it falls back to a junction (no privilege needed);
/// both are reparse points the production link checks must reject. No process starts.
/// </summary>
internal static class DirectoryLinkHelper
{
    public static void Create(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
        }

        // Group-110 round 39: the junction is made in process (DirectoryLink: CreateDirectoryW, then
        // FSCTL_SET_REPARSE_POINT with the mount-point buffer mklink /J writes), not by a cmd.exe child.
        // DirectoryLinkFixtureWindowsTests pins that junction (a reparse point whose target .NET reads back).
        if (Antiphon.Tests.TestHelpers.DirectoryLink.TryCreate(link, target) is null || !Directory.Exists(link))
            throw new IOException("junction " + link + " -> " + target + " could not be made");
    }
}
