using System.Xml;

namespace Antiphon.Checkpoints;

// Static XML closure of ProjectReference elements in this project file only; imports and Directory.Build.props are
// outside it. Builds write each project's standard bin/ and obj/ (operator, 2026-12-21), so those two beside every
// statically visible project are the predicted write roots the preflight checks. The scan stays XML-only: invoking
// MSBuild here would write intermediates before the check. It is not a complete prediction of the build.
public static class ProjectWriteRoots
{
    public const string ClosureRefusal = "project-closure";

    public static string DirectoryOf(string projectFull)
    {
        if (!IsProjectFile(projectFull))
            return projectFull;
        var parent = Path.GetDirectoryName(projectFull);
        return string.IsNullOrEmpty(parent) ? projectFull : parent;
    }

    public static string? Preflight(string workingDirectory, string project, string? gitExecutable = null)
    {
        var refusal = TryCollect(workingDirectory, project, out var directories);
        if (refusal is not null)
            return refusal;
        return SafeWrite.Preflight(workingDirectory, directories, gitExecutable);
    }

    public static string? TryCollect(string workingDirectory, string project, out List<string> directories)
    {
        directories = [];
        var projectFull = Path.GetFullPath(Path.IsPathRooted(project) ? project : Path.Combine(workingDirectory, project));
        if (!TryFindProjectFile(projectFull, out var entry, out var failed))
        {
            if (failed)
                return ClosureRefusal;
            AddPair(directories, DirectoryOf(projectFull));
            return null;
        }

        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(entry!);
        while (queue.Count > 0)
        {
            var current = Path.GetFullPath(queue.Dequeue());
            if (!seen.Add(current))
                continue;
            AddPair(directories, DirectoryOf(current));
            List<string> references;
            try
            {
                if (!TryReadReferences(current, out references))
                    return ClosureRefusal;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or InvalidOperationException)
            {
                return ClosureRefusal;
            }

            foreach (var include in references)
            {
                var resolved = Path.GetFullPath(Path.Combine(DirectoryOf(current), include.Replace('\\', Path.DirectorySeparatorChar)));
                if (!File.Exists(resolved))
                    return ClosureRefusal;
                queue.Enqueue(resolved);
            }
        }

        return null;
    }

    private static void AddPair(List<string> directories, string projectDirectory)
    {
        directories.Add(Path.GetFullPath(Path.Combine(projectDirectory, "bin")));
        directories.Add(Path.GetFullPath(Path.Combine(projectDirectory, "obj")));
    }

    internal static bool TryFindProjectFile(string projectFull, out string? file, out bool failed)
    {
        file = null;
        failed = false;
        if (File.Exists(projectFull))
        {
            if (!IsProjectFile(projectFull))
            {
                failed = true;
                return false;
            }

            file = projectFull;
            return true;
        }

        if (!Directory.Exists(projectFull))
            return false;

        try
        {
            var matches = new List<string>();
            foreach (var candidate in Directory.GetFiles(projectFull))
            {
                if (IsProjectFile(candidate))
                    matches.Add(candidate);
            }

            if (matches.Count == 0)
                return false;
            if (matches.Count != 1)
            {
                failed = true;
                return false;
            }

            file = matches[0];
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failed = true;
            return false;
        }
    }

    private static bool TryReadReferences(string projectFile, out List<string> includes)
    {
        includes = [];
        var document = SecureXml.Parse(ReceiptFile.ReadText(projectFile));
        foreach (var element in document.Descendants())
        {
            if (!string.Equals(element.Name.LocalName, "ProjectReference", StringComparison.Ordinal))
                continue;
            var include = element.Attribute("Include")?.Value?.Trim();
            if (string.IsNullOrEmpty(include) || include.IndexOfAny(['$', '*', '?']) >= 0)
                return false;
            includes.Add(include);
        }

        return true;
    }

    private static bool IsProjectFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase);
    }
}
