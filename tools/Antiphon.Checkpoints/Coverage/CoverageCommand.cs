using System.Text.RegularExpressions;
using System.Xml.Linq;
using Antiphon.SourceSearch;

namespace Antiphon.Checkpoints.Coverage;

/// <summary>Read-only CLI adapter, deliberately independent of CheckpointApp and its runtime.</summary>
public sealed class CoverageCommand
{
    public int Run(string root, string plan, IReadOnlyList<string>? tests = null, string format = "text", string? checklist = null, TextWriter? output = null)
        => Run(root, plan, tests, format, checklist, output, beforeCheckpoint: null);

    internal int Run(string root, string plan, IReadOnlyList<string>? tests, string format, string? checklist,
        TextWriter? output, Action<CheckpointSpec>? beforeCheckpoint)
    {
        output ??= Console.Out;
        var report = new PlanCoverageReport { Plan = SafeDisplay(plan) };
        var inputPath = SafeDisplay(plan);
        try
        {
            if (format is not ("text" or "json")) throw new InvalidDataException("unsupported format");
            root = CanonicalRoot(root);
            var contents = new Dictionary<string, (string Text, int Bytes)>(PathComparer());
            var folders = new Dictionary<string, string>(PathComparer());
            var planPath = SelectPath(plan); var planText = Read(planPath, ConfinedFileReader.DocumentLimit);
            report.Plan = Relative(root, planPath); report.PlanSha256 = PlanCoverageReport.Hash(planText);
            var imported = PlanTableImporter.ImportMarkdown(planText, planPath);
            if (imported.Manifest is null) throw new InvalidDataException(imported.Error ?? "invalid checkpoint manifest");
            var checklistText = checklist is null ? null : Read(SelectPath(checklist), ConfinedFileReader.DocumentLimit);
            var contract = new PlanCoverageReader().Read(report.Plan, planText, checklistText);
            var census = !contract.Invalid && contract.SelectedClassCensus ? new ClassCensusSelection() : null;
            // Outside census mode a class row needs only the project files that declare its classes, and each of those
            // holds the row's class text, so git grep picks them before anything is read. The census also resolves base
            // classes and attributes by name, so it reads the whole project.
            var needles = census is null ? ClassNeedles(imported.Manifest.Checkpoints) : null;
            var selected = new Dictionary<string, CoverageSource>(PathComparer());
            var projects = new Dictionary<string, ProjectSourceIndex>(PathComparer());
            var explicitSet = new HashSet<string>(PathComparer());
            foreach (var path in tests ?? [])
            {
                var canonical = SelectPath(path);
                if (!explicitSet.Add(canonical)) throw new InvalidDataException("duplicate explicit source");
                Add(canonical);
            }
            // Read literal test paths only in Scope/implementation sections, never command/code cells elsewhere.
            var scope = false; var fence = false;
            foreach (var line in planText.Replace("\r\n", "\n").Split('\n'))
            {
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) { fence = !fence; continue; }
                if (fence) continue;
                if (Regex.IsMatch(line, @"^#{1,3} ")) scope = Regex.IsMatch(line, @"scope|implementation footprint", RegexOptions.IgnoreCase);
                if (!scope) continue;
                foreach (Match match in Regex.Matches(line, @"(?:tests/[A-Za-z0-9._/-]+\.cs)\b")) Add(SelectPath(match.Value));
                // Cells listing a directory then short filenames inherit that directory.
                var prefix = Regex.Match(line, @"tests/[A-Za-z0-9._/-]+/[A-Za-z0-9_]+\.cs");
                if (prefix.Success)
                    foreach (Match shortName in Regex.Matches(line, @"`([A-Za-z_][A-Za-z0-9_]+\.cs)`"))
                        Add(SelectPath(Path.Combine(Path.GetDirectoryName(prefix.Value)!, shortName.Groups[1].Value)));
            }
            foreach (var row in imported.Manifest.Checkpoints)
            {
                beforeCheckpoint?.Invoke(row);
                // Folders can change between rows, as files and project links can.
                folders.Clear();
                var supported = ClassCensusSelection.Supports(row, out _);
                if (census is not null && !supported) census.Add(row, planText, null);
                if (row.IsCommand)
                {
                    if (explicitSet.Count == 0 || checklist is null && !planText.Contains("```plan-coverage-v1", StringComparison.Ordinal))
                        throw new InvalidDataException("command selection requires explicit tests and bindings");
                    continue;
                }
                var segments = row.Filter?.Split('/');
                if (segments is null || segments.Length != 5 || segments[1] != "*" || segments[2].Contains('[')
                    || segments[3] == "*" || segments[3].Contains('['))
                {
                    if (explicitSet.Count == 0 || checklist is null && !planText.Contains("```plan-coverage-v1", StringComparison.Ordinal)) throw new InvalidDataException("unsupported class selection requires explicit tests and bindings");
                    continue;
                }
                var classOperands = segments[3].Split('|').Select(s => s.Trim('(', ')')).ToArray();
                if (classOperands.Any(s => !Regex.IsMatch(s, @"^[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*\*?$")))
                {
                    if (census is not null && explicitSet.Count > 0) continue;
                    throw new InvalidDataException("unsupported class filter");
                }
                if (census is not null && !supported) continue;
                var build = imported.Manifest.Builds.Single(b => b.Id == row.Build);
                var project = SelectPath(build.Project, true);
                var directory = Directory.Exists(project) ? project : Path.GetDirectoryName(project)!;
                // Local files and project links can change between rows. Refresh membership but reuse cached C# text.
                var (localPaths, linkedPaths) = ReadProjectSourcePaths(root, directory, ReadProjectXml, folders);
                if (!projects.TryGetValue(directory, out var projectIndex))
                {
                    projectIndex = new ProjectSourceIndex();
                    projects.Add(directory, projectIndex);
                }
                var projectDirectory = directory;
                Func<HashSet<string>>? holders = needles is null ? null : () => SourceGrep.FilesContaining(CheckpointGitExecutable.Current(),
                    projectDirectory, SourceGrep.CSharpFiles, needles).ToHashSet(PathComparer());
                var (candidates, index) = projectIndex.Select(localPaths, linkedPaths, selected.Keys, census is not null, holders, Prefetch,
                    path => new CoverageSource(Relative(root, path), Read(path, ConfinedFileReader.SourceLimit)));
                if (index.Diagnostics.Any()) throw new InvalidDataException("invalid selected project syntax");
                census?.Add(row, planText, index);
                foreach (var operand in classOperands)
                {
                    var token = operand.TrimEnd('*'); var suffix = operand.EndsWith('*');
                    var matchingPaths = index.Declarations.Where(c => MatchesClass(c.Class, token, suffix, segments[2]))
                        .Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
                    if (matchingPaths.Count == 0) throw new InvalidDataException("unresolved selected class");
                    foreach (var source in candidates.Where(s => matchingPaths.Contains(s.Path)))
                    {
                        var path = SelectPath(source.Path);
                        if (!path.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) && !selected.ContainsKey(path))
                            throw new InvalidDataException("linked source requires explicit scope or tests");
                        Add(path);
                    }
                }
            }
            if (selected.Count == 0) throw new InvalidDataException("empty source selection");
            report = new PlanCoverageAnalyzer().Analyze(report.Plan, planText, selected.Values.OrderBy(s => s.Path, StringComparer.Ordinal).ToArray(), checklistText, census);
            string ReadProjectXml(string path)
            {
                inputPath = Relative(root, path);
                return ConfinedFileReader.Read(root, path, ConfinedFileReader.SourceLimit);
            }
            // Reads the sources about to be selected, SourceGrep.ReadWidth at a time, into the read cache. A file that fails
            // here is read again, alone, by Read, which reports it with its path.
            void Prefetch(IReadOnlyList<string> paths)
            {
                var pending = paths.Where(path => !contents.ContainsKey(path)).Distinct(PathComparer()).ToArray();
                var fetched = new (string Text, int Bytes)?[pending.Length];
                SourceGrep.ForEach(pending.Length, i =>
                {
                    try { fetched[i] = (ConfinedFileReader.Read(root, pending[i], ConfinedFileReader.SourceLimit, out var bytes), bytes); }
                    catch (Exception) { fetched[i] = null; }
                });
                for (var i = 0; i < pending.Length; i++)
                    if (fetched[i] is { } content) contents[pending[i]] = content;
            }
            string Read(string path, int limit)
            {
                inputPath = Relative(root, path);
                if (!contents.TryGetValue(path, out var content))
                {
                    var text = ConfinedFileReader.Read(root, path, limit, out var bytes);
                    content = (text, bytes);
                    contents.Add(path, content);
                }
                if (content.Bytes > limit) throw new InvalidDataException("selected file exceeds size limit");
                return content.Text;
            }
            string SelectPath(string path, bool directoryAllowed = false)
            {
                var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
                inputPath = full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? Relative(root, full) : SafeDisplay(path);
                return Confined(root, path, folders, directoryAllowed);
            }
            void Add(string path)
            {
                inputPath = Relative(root, path);
                if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("source must be C#");
                if (!selected.ContainsKey(path)) selected.Add(path, new(Relative(root, path), Read(path, ConfinedFileReader.SourceLimit)));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
                                   or System.Xml.XmlException or NotSupportedException)
        {
            report.Invalid = true;
            report.Diagnostics.Add(new("INPUT_INVALID", TestPath: inputPath, Detail: ex is InvalidDataException ? ex.Message : "unreadable or invalid selected path"));
        }
        catch (Exception)
        {
            report.Invalid = true; report.Diagnostics.Add(new("ANALYSIS_INVALID", Detail: "internal analysis failure"));
        }
        output.Write(format == "json" ? report.Json() : report.Text());
        return report.ExitCode;
    }
    private static bool MatchesClass(string name, string token, bool suffix, string ns)
    {
        var simple = name[(name.LastIndexOf('.') + 1)..];
        var match = token.Contains('.') ? (suffix ? name.StartsWith(token, StringComparison.Ordinal) || name.Contains("." + token, StringComparison.Ordinal) : name == token || name.EndsWith("." + token, StringComparison.Ordinal))
            : suffix ? simple.StartsWith(token, StringComparison.Ordinal) : simple == token;
        return match && (ns == "*" || name.StartsWith(ns + ".", StringComparison.Ordinal));
    }
    private sealed class ProjectSourceIndex
    {
        private HashSet<string> _lastLocalPaths = new(PathComparer());
        private string[] _lastLinks = [];
        private CoverageSource[] _sources = [];
        private TestAssertionIndex? _index;

        /// <param name="holders">The project folder's files that hold a selected class's text (null: every local file is read).
        /// Linked files are always read.</param>
        public (CoverageSource[] Sources, TestAssertionIndex Index) Select(HashSet<string> localPaths, List<string> linkedPaths,
            IEnumerable<string> selectedPaths, bool includeExplicitLinks, Func<HashSet<string>>? holders,
            Action<IReadOnlyList<string>> prefetch, Func<string, CoverageSource> read)
        {
            // Outside census mode, a linked file already in scope need not select its class again.
            var links = linkedPaths.Where(path => includeExplicitLinks || !selectedPaths.Contains(path, StringComparer.Ordinal)).ToArray();
            if (_index is null || !_lastLocalPaths.SetEquals(localPaths) || !_lastLinks.SequenceEqual(links, StringComparer.Ordinal))
            {
                IEnumerable<string> local = localPaths;
                if (holders is not null)
                {
                    var holding = holders();
                    local = localPaths.Where(holding.Contains);
                }
                var paths = local.Concat(links).Distinct(PathComparer()).Order(StringComparer.Ordinal).ToArray();
                prefetch(paths);
                _sources = paths.Select(read).ToArray();
                _index = new TestAssertionIndex(_sources);
                _lastLocalPaths = localPaths;
                _lastLinks = links;
            }
            return (_sources, _index);
        }
    }

    private static (HashSet<string> LocalPaths, List<string> LinkedPaths) ReadProjectSourcePaths(string root, string directory, Func<string, string> read,
        Dictionary<string, string> folders)
    {
        var paths = new HashSet<string>(PathComparer());
        var links = new List<string>();
        var visited = new HashSet<string>(PathComparer());
        void Walk(string dir)
        {
            if (!visited.Add(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs")) paths.Add(Confined(root, file, folders));
            foreach (var child in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(child);
                if (name is "bin" or "obj" or "workspace" || name.StartsWith("bin-", StringComparison.Ordinal)) continue;
                Walk(Confined(root, child, folders, true));
            }
        }
        Walk(directory);
        foreach (var project in Directory.EnumerateFiles(directory, "*.csproj"))
        {
            foreach (var include in SecureXml.Parse(read(Confined(root, project, folders))).Descendants("Compile").Attributes("Include"))
            {
                var value = include.Value.Replace('\\', Path.DirectorySeparatorChar);
                if (value.Contains('*') || value.Contains('$')) throw new InvalidDataException("unsupported linked source requires literal scope");
                // In-root linked files may declare a filter-selected class. External links are never admitted.
                links.Add(Confined(root, Path.Combine(directory, value), folders));
            }
        }
        return (paths, links);
    }
    // The text a file declaring a class that a row's class operands select must hold: each operand's last dotted part
    // without its * (the class's own name, or a namespace or outer class part, starts with it).
    private static HashSet<string> ClassNeedles(IEnumerable<CheckpointSpec> rows)
    {
        var needles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var segments = row.Filter?.Split('/');
            if (segments is null || segments.Length != 5) continue;
            foreach (var operand in segments[3].Split('|').Select(s => s.Trim('(', ')').TrimEnd('*')))
            {
                var last = operand[(operand.LastIndexOf('.') + 1)..];
                if (last.Length > 0) needles.Add(last);
            }
        }
        return needles;
    }
    private static StringComparer PathComparer() => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
    private static string SafeDisplay(string path) => Path.IsPathRooted(path) ? Path.GetFileName(path) : path.Replace('\\', '/');
    private static string CanonicalRoot(string root)
    {
        var full = Path.GetFullPath(root);
        return ResolveComponents(full, []);
    }
    private static string Confined(string root, string path, Dictionary<string, string> folders, bool directoryAllowed = false)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('*') || path.Contains('?')) throw new InvalidDataException("literal path required");
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        var canonical = ResolveComponents(full, folders);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!canonical.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison)
            || !File.Exists(canonical) && !(directoryAllowed && Directory.Exists(canonical))) throw new InvalidDataException("missing or unconfined selected path");
        return canonical;
    }
    // Resolves every link in a full path. folders holds the resolved form of each folder met so far, so the files of one
    // folder check that folder's components once; the last component is always read. This chooses the name to read. What
    // keeps the bytes inside the root is ConfinedFileReader, which refuses an opened file whose real path is outside it,
    // so a folder swapped for a link after its check (here, or before the read as ever) gets nothing read.
    private static string ResolveComponents(string path, Dictionary<string, string> folders)
    {
        var full = Path.TrimEndingDirectorySeparator(path);
        var parent = Path.GetDirectoryName(full);
        if (parent is null) return full;
        if (!folders.TryGetValue(parent, out var folder))
        {
            folder = ResolveComponents(parent, folders);
            folders.Add(parent, folder);
        }
        var current = Path.Combine(folder, Path.GetFileName(full));
        // One read answers an ordinary entry and a missing name (-1): a link always carries the reparse point attribute.
        var attributes = new FileInfo(current).Attributes;
        if ((int)attributes != -1 && (attributes & FileAttributes.ReparsePoint) != 0)
        {
            FileSystemInfo entry = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            current = entry.ResolveLinkTarget(true)?.FullName ?? throw new InvalidDataException("unresolvable link");
        }
        return Path.GetFullPath(current);
    }
}
