using System.Text.RegularExpressions;

namespace Antiphon.Checkpoints;

// CARD-2368 (Review 85f3c8b8). A global property wins over a project assignment, so the native Linux reference-folder
// default must not reach a build whose projects choose RefAssembliesFolderName themselves. This read-only text scan
// covers the entry project and its literal ProjectReference closure; for each project its .user file and every
// Directory.Build.props, Directory.Build.targets, Directory.Build.rsp and Directory.Packages.props above it; and,
// transitively, the literal Import paths those files name (relative or $(MSBuildThisFileDirectory)-based). Any mention
// of the property name, in any casing, counts as a selection. So does an unreadable file, a reference the scan cannot
// resolve, or a closure past the file bound: the scan fails closed, leaving the SDK and project choice in place.
// NuGet package props/targets exist only after restore and are outside the scan. No project, Directory.Build file or
// tracked import in this repository names the property (the land-graph precheck refuses a tracked assignment), so the
// repository's own checkpoint builds keep the default.
internal static class ReferenceFolderSelection
{
    internal const int MaxFiles = 512;

    private static readonly string[] AncestorFiles =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp", "Directory.Packages.props"];

    private static readonly Regex ProjectReference = new(
        "<ProjectReference\\b[^>]*?\\bInclude\\s*=\\s*[\"']([^\"']*)[\"']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    private static readonly Regex Import = new(
        "<Import\\b([^>]*)>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    private static readonly Regex ImportProject = new(
        "\\bProject\\s*=\\s*[\"']([^\"']*)[\"']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    private static readonly Regex ImportSdk = new(
        "\\bSdk\\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>True when the project (or anything the scan reaches) names the reference folder, or the scan cannot tell.
    /// False only for a resolved project closure that never mentions it, or a project path that resolves to nothing
    /// (that build fails on its own).</summary>
    internal static bool ProjectSelects(string workingDirectory, string project)
    {
        var projectFull = Path.GetFullPath(Path.IsPathRooted(project) ? project : Path.Combine(workingDirectory, project));
        if (!ProjectWriteRoots.TryFindProjectFile(projectFull, out var entry, out var failed))
            return failed;

        var scanned = new HashSet<string>(PathComparer);
        var files = new Queue<string>();
        var projects = new Queue<string>();
        var seenProjects = new HashSet<string>(PathComparer);
        projects.Enqueue(Path.GetFullPath(entry!));
        while (projects.Count > 0 || files.Count > 0)
        {
            if (files.Count == 0)
            {
                var current = projects.Dequeue();
                if (!seenProjects.Add(current))
                    continue;
                files.Enqueue(current);
                files.Enqueue(current + ".user");
                for (var directory = Path.GetDirectoryName(current); !string.IsNullOrEmpty(directory);
                     directory = Path.GetDirectoryName(directory))
                {
                    foreach (var name in AncestorFiles)
                        files.Enqueue(Path.Combine(directory, name));
                }
                continue;
            }

            var file = Path.GetFullPath(files.Dequeue());
            if (!scanned.Add(file))
                continue;
            if (scanned.Count > MaxFiles)
                return true;
            string text;
            try
            {
                if (!File.Exists(file))
                    continue;
                text = File.ReadAllText(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }

            if (text.Contains(BuildStep.ReferenceFolderProperty, StringComparison.OrdinalIgnoreCase))
                return true;
            var directoryOfFile = Path.GetDirectoryName(file)!;
            foreach (Match reference in ProjectReference.Matches(text))
            {
                var include = reference.Groups[1].Value.Trim();
                if (include.Length == 0 || include.IndexOfAny(['$', '*', '?', '@', '%']) >= 0)
                    return true;
                projects.Enqueue(Resolve(directoryOfFile, include));
            }

            foreach (Match import in Import.Matches(text))
            {
                var attributes = import.Groups[1].Value;
                if (ImportSdk.IsMatch(attributes) || ImportProject.Match(attributes) is not { Success: true } path)
                    continue;
                var value = Regex.Replace(path.Groups[1].Value.Trim(), Regex.Escape("$(MSBuildThisFileDirectory)"),
                    (directoryOfFile + Path.DirectorySeparatorChar).Replace("$", "$$"), RegexOptions.IgnoreCase);
                // Other properties and wildcards need evaluation; the SDK's own imports are among them.
                if (value.Length == 0 || value.IndexOfAny(['$', '*', '?', '@', '%']) >= 0)
                    continue;
                files.Enqueue(Resolve(directoryOfFile, value));
            }
        }

        return false;
    }

    private static string Resolve(string directory, string path)
    {
        var native = path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        return Path.GetFullPath(Path.IsPathRooted(native) ? native : Path.Combine(directory, native));
    }
}
