using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace Antiphon.LandGraphAudit;

/// <summary>
/// D-5: evaluation cannot inspect target execution or the other OS branch. Review approves
/// these exact XML bodies, including task parameters. A pin never bypasses evaluation checks.
/// </summary>
internal static class TargetPins
{
    private const string PinsPath = "server/Application/Services/LandVerificationBuildGraph.pins.txt";

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal sealed record AuditInputs(string[] Tracked, (string Relative, XmlDocument Document)[] Definitions);

    public static AuditInputs Check(string repo, ISet<string> refusals)
    {
        var paths = ListFiles(repo);
        var tracked = TrackedPaths(repo, paths);
        var pins = ReadPins(repo, tracked, refusals);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var definitions = DefinitionDocuments(repo, tracked).ToArray();
        foreach (var (relative, document) in definitions)
        {
            foreach (var element in Elements(document.DocumentElement!))
            {
                if (!IsPinned(element)) continue;
                var target = element.LocalName == "Target";
                var selector = target ? element.GetAttribute("Name") : ElementPath(element);
                var display = relative + " " + (target ? "Target " : "") + selector;
                if (selector.Length == 0 || selector.IndexOfAny(['\t', '\r', '\n']) >= 0)
                {
                    refusals.Add($"refused: {display} (invalid element identity)");
                    continue;
                }
                var key = relative + "\t" + selector;
                if (!seen.Add(key))
                    refusals.Add($"refused: {display} (duplicate element)");
                if (!pins.TryGetValue(key, out var expected))
                    refusals.Add($"refused: {display} (missing pin)");
                else if (!expected.Equals(Hash(element), StringComparison.OrdinalIgnoreCase))
                    refusals.Add($"refused: {display} (changed pin)");
            }
        }
        foreach (var key in pins.Keys.Where(key => !seen.Contains(key)))
            refusals.Add($"refused: {key.Replace('\t', ' ')} (stale pin)");
        return new AuditInputs(paths, definitions);
    }

    // Shared with the post-Locator evaluation-expression gate; the census and XML loader
    // must not drift from the exact definition/pin boundary.
    private static IEnumerable<(string Relative, XmlDocument Document)> DefinitionDocuments(
        string repo, IReadOnlySet<string>? tracked = null)
    {
        foreach (var file in (tracked ?? TrackedPaths(repo, ListFiles(repo))).Where(Definition).Order(StringComparer.Ordinal))
        {
            var text = File.ReadAllText(file);
            var extension = Path.GetExtension(file);
            var projectXml = extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase)
                             || extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
                             || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase)
                             || file.EndsWith("proj.user", StringComparison.OrdinalIgnoreCase);
            // Some digested definitions are JSON, solution text or response files. Also inspect
            // XML-shaped definitions with unusual names (e.g. Directory.Build.custom), which D-7
            // permits as imports. A broken project XML file fails closed in XmlReader.
            if (!projectXml && !text.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal)) continue;
            var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            });
            document.Load(reader);
            var relative = Path.GetRelativePath(repo, file).Replace(Path.DirectorySeparatorChar, '/');
            yield return (relative, document);
        }
    }

    private static Dictionary<string, string> ReadPins(string repo, IReadOnlySet<string> tracked, ISet<string> refusals)
    {
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = Path.GetFullPath(Path.Combine(repo, PinsPath));
        if (!File.Exists(path))
        {
            if (tracked.Contains(path)) refusals.Add($"refused: {PinsPath} (missing pins file)");
            return pins;
        }
        if (!tracked.Contains(path))
        {
            refusals.Add($"refused: {PinsPath} (untracked pins file)");
            return pins;
        }
        // Reject linked pin components below the caller-selected repository root. Inspect attributes
        // too: LinkTarget alone can return null after an access error. No MSBuild type is loaded here.
        for (var component = path; !PathComparer.Equals(component, repo); component = Path.GetDirectoryName(component)!)
        {
            if (component is null) throw new InvalidDataException("pins path escaped repository");
            if (new FileInfo(component).LinkTarget is not null
                || File.GetAttributes(component).HasFlag(FileAttributes.ReparsePoint))
            {
                refusals.Add($"refused: {PinsPath} (linked pins file)");
                return pins;
            }
        }
        var lineNumber = 0;
        foreach (var line in File.ReadLines(path))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
            var fields = line.Split('\t');
            if (fields.Length != 3 || fields[0].Length == 0 || fields[1].Length == 0
                || fields[0].Contains('\\') || fields[0].Split('/').Any(p => p is "" or "." or "..")
                || Path.IsPathRooted(fields[0]) || fields[2].Length != 64 || !fields[2].All(Uri.IsHexDigit))
            {
                refusals.Add($"refused: {PinsPath}:{lineNumber} (invalid pin)");
                continue;
            }
            if (!pins.TryAdd(fields[0] + "\t" + fields[1], fields[2]))
                refusals.Add($"refused: {PinsPath}:{lineNumber} {fields[0]} {fields[1]} (duplicate pin)");
        }
        return pins;
    }

    /// <summary>
    /// Prints the current pin rows. Not an evaluation and not an approval.
    /// The land-refresh script uses this to rewrite pins for files the batch itself changed.
    /// </summary>
    internal static void Print(string repo, TextWriter output)
    {
        foreach (var (relative, document) in DefinitionDocuments(repo))
        {
            foreach (var element in Elements(document.DocumentElement!))
            {
                if (!IsPinned(element)) continue;
                var target = element.LocalName == "Target";
                var selector = target ? element.GetAttribute("Name") : ElementPath(element);
                if (selector.Length == 0 || selector.IndexOfAny(['\t', '\r', '\n']) >= 0) continue;
                output.WriteLine(relative + "\t" + selector + "\t" + Hash(element));
            }
        }
    }

    private static bool IsPinned(XmlElement element)
    {
        if (element.LocalName == "Target") return true;
        if (OsDependent(element.GetAttribute("Condition"))) return true;
        if (element.Attributes.Cast<XmlAttribute>().Any(attribute =>
                EvaluationExpressionPolicy.ReadsReviewedEnvironment(attribute.Value)))
            return true;
        var text = string.Concat(element.ChildNodes.OfType<XmlCharacterData>()
            .Where(node => node is XmlText or XmlCDataSection)
            .Select(node => node.Value));
        return EvaluationExpressionPolicy.ReadsReviewedEnvironment(text);
    }

    private static bool OsDependent(string condition) =>
        condition.Contains("$(OS)", StringComparison.OrdinalIgnoreCase)
        || condition.Contains("IsOSPlatform", StringComparison.OrdinalIgnoreCase)
        || condition.Contains("RuntimeInformation", StringComparison.OrdinalIgnoreCase);

    // Same closed inventory as LandVerificationBuildGraph.Includes. This gate deliberately has
    // no Microsoft.Build dependency: it runs before Locator registers the chosen SDK assembly.
    private static bool Definition(string path)
    {
        var name = Path.GetFileName(path);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension.EndsWith("proj", StringComparison.Ordinal)
               || extension is ".props" or ".targets" or ".sln" or ".slnx" or ".slnf" or ".rsp"
               || name.StartsWith("Directory.Build.", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith("proj.user", StringComparison.OrdinalIgnoreCase)
               || name.ToLowerInvariant() is "global.json" or "nuget.config" or "packages.lock.json"
                   or "packages.config" or "directory.packages.props";
    }

    private static HashSet<string> TrackedPaths(string repo, string[] paths) =>
        paths.Select(path => Path.GetFullPath(Path.Combine(repo, path))).ToHashSet(PathComparer);

    internal static string[] ListFiles(string repo, bool untracked = false)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repo, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("ls-files");
        start.ArgumentList.Add("-z");
        if (untracked)
        {
            start.ArgumentList.Add("--others");
            start.ArgumentList.Add("--exclude-standard");
        }
        else start.ArgumentList.Add("--cached");
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(10_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new InvalidOperationException("git file inventory timed out");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git file inventory failed: {stderr.GetAwaiter().GetResult()}");
        return stdout.GetAwaiter().GetResult().Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static IEnumerable<XmlElement> Elements(XmlElement element)
    {
        yield return element;
        // The Target pin owns its complete body, including nested knob reads.
        if (element.LocalName == "Target") yield break;
        foreach (var child in element.ChildNodes.OfType<XmlElement>())
            foreach (var descendant in Elements(child)) yield return descendant;
    }

    internal static string ElementPath(XmlElement element)
    {
        var index = 1;
        for (var sibling = element.PreviousSibling; sibling is not null; sibling = sibling.PreviousSibling)
            if (sibling is XmlElement other && other.Name == element.Name) index++;
        return (element.ParentNode is XmlElement parent ? ElementPath(parent) : "") + $"/{element.Name}[{index}]";
    }

    private static string Hash(XmlElement element)
    {
        var copy = (XmlElement)element.CloneNode(true);
        NormalizeLayout(copy);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(copy.OuterXml)));
    }

    private static void NormalizeLayout(XmlElement element)
    {
        var children = element.ChildNodes.OfType<XmlElement>().ToArray();
        // Never trim text/CDATA, attribute values, leaf whitespace or xml:space=preserve.
        // Only indentation in element-only content is layout, rather than a property value.
        if (children.Length > 0 && !element.ChildNodes.Cast<XmlNode>().Any(n => n is XmlText or XmlCDataSection))
            foreach (var whitespace in element.ChildNodes.OfType<XmlWhitespace>().ToArray())
                element.RemoveChild(whitespace);
        foreach (var child in children) NormalizeLayout(child);
    }
}
