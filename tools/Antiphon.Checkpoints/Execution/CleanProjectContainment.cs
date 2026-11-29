using Antiphon.HostCleanup.Checkpoints;
using System.Xml;

namespace Antiphon.Checkpoints;

// MSBuild evaluates imports before returning ProjectReference items. Check the
// repository XML inputs while they are still data, before starting any SDK process.
internal static class CleanProjectContainment
{
    private static readonly string[] DirectoryImports =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];

    internal static (string Reason, string Detail)? Check(string root, string project, CancellationToken cancellationToken)
    {
        var comparison = CheckpointCleanupDefaults.Context.PathComparison;
        var queue = new Queue<(string Path, string Entry)>();
        var seen = new HashSet<(string, string)>();
        var selection = Path.GetFullPath(project, root);
        try
        {
            var resolved = Resolve(selection);
            if (!ProjectWriteRoots.TryFindProjectFile(resolved, out var selected, out _))
                return ("clean_source_project_invalid", selection);
            var entry = Directory.Exists(resolved) ? Path.Combine(selection, Path.GetFileName(selected!)) : selection;
            EnqueueProject(entry);
            while (queue.TryDequeue(out var input))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!seen.Add(input)) continue;
                if (seen.Count > BuildConfinement.WalkCap)
                    return ("clean_source_project_invalid", "project and import walk cap exceeded");
                var current = Resolve(input.Path);
                if (!File.Exists(current)) continue; // A conditional literal import may be absent.
                var xml = SecureXml.Parse(ReceiptFile.ReadText(current));
                var directory = Path.GetDirectoryName(input.Path)!;
                var projectDirectory = Path.GetDirectoryName(input.Entry)!;
                foreach (var element in xml.Descendants())
                {
                    var reference = element.Name.LocalName == "ProjectReference";
                    var name = reference ? element.Attribute("Include")?.Value
                        : element.Name.LocalName == "Import" ? element.Attribute("Project")?.Value : null;
                    if (name is null) continue;
                    foreach (var expression in name.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    {
                        var literal = expression
                            .Replace("$(MSBuildThisFileDirectory)", directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                            .Replace("$(MSBuildThisFileFullPath)", input.Path, StringComparison.OrdinalIgnoreCase)
                            .Replace("$(MSBuildProjectDirectory)", projectDirectory, StringComparison.OrdinalIgnoreCase)
                            .Replace("$(MSBuildProjectFullPath)", input.Entry, StringComparison.OrdinalIgnoreCase);
                        if (literal.IndexOfAny(['$', '@', '%', '*', '?']) >= 0)
                            return ("clean_source_project_invalid", input.Path + ": unresolved import or reference " + expression);
                        var target = Path.GetFullPath(literal.Replace('\\', Path.DirectorySeparatorChar), directory);
                        Resolve(target);
                        if (reference) EnqueueProject(target);
                        else queue.Enqueue((target, input.Entry));
                    }
                }
            }
            return null;
        }
        catch (OutsideCheckout ex) { return ("clean_source_project_outside", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        { return ("clean_source_project_invalid", ex.Message); }

        void EnqueueProject(string path)
        {
            queue.Enqueue((path, path));
            foreach (var name in DirectoryImports)
            {
                for (var directory = Path.GetDirectoryName(path); directory is not null; directory = Path.GetDirectoryName(directory))
                {
                    var candidate = Path.Combine(directory, name);
                    if (!File.Exists(candidate) && new FileInfo(candidate).LinkTarget is null) continue;
                    Resolve(candidate);
                    queue.Enqueue((candidate, path));
                    break;
                }
            }
        }

        string Resolve(string path)
        {
            var current = path;
            // Resolve a link one hop at a time. Even a link's target can contain a
            // linked directory, so restart at the checkout boundary after each hop.
            for (var links = 0; links < 40; links++)
            {
                var relative = Path.GetRelativePath(root, current);
                if (Path.IsPathRooted(relative) || relative == ".."
                    || relative.StartsWith(".." + Path.DirectorySeparatorChar, comparison))
                    throw new OutsideCheckout(path + " -> " + current);
                if (relative == ".") return root;
                var parts = relative.Split(Path.DirectorySeparatorChar);
                var previous = root;
                var followed = false;
                for (var i = 0; i < parts.Length; i++)
                {
                    previous = Path.Combine(previous, parts[i]);
                    FileSystemInfo entry = Directory.Exists(previous) ? new DirectoryInfo(previous) : new FileInfo(previous);
                    if (entry.LinkTarget is null && (!entry.Exists || (entry.Attributes & FileAttributes.ReparsePoint) == 0))
                        continue;
                    var target = entry.ResolveLinkTarget(returnFinalTarget: false)
                        ?? throw new IOException("unresolvable project path: " + previous);
                    current = Path.GetFullPath(Path.Combine(target.FullName, Path.Combine(parts[(i + 1)..])));
                    followed = true;
                    break;
                }
                if (!followed) return current;
            }
            throw new IOException("project link depth exceeded: " + path);
        }
    }

    private sealed class OutsideCheckout(string message) : IOException(message);
}
