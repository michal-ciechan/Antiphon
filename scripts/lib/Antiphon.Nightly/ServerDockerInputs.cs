// CARD-1586: the static guard over the server image's linked sources. It replaced scripts/check-server-docker-inputs.ps1 and
// its offline driver scripts/test-server-docker-inputs.ps1 (unit 46 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md,
// W8 slice A); the CLI runs it as
//
//   antiphon-scripts check-server-docker-inputs [--repository <dir>]
//
// (scripts/antiphon check-server-docker-inputs on sh, which the CI job's "Check server Docker linked inputs" step runs;
// scripts\antiphon.cmd check-server-docker-inputs on Windows). Walk the projects published by the server and runner,
// including analyzer references. Check their project files, imported files, linked sources and resources against each
// stage's COPY destinations before publish and that Dockerfile's effective ignore rules. Link is a logical name;
// Include is the file on disk.
// It reads files only: no MSBuild evaluation, build, Docker or network. Conditions are conservative except for
// supported same-path Exists imports and the repository's tests-only ItemGroup condition.
// a dynamic Include ($, @ or %), a wildcard Include (* or ?) that matches no file, a COPY option other than --from, --chown
// or --chmod, or a COPY with a variable fails closed. A wildcard Include stands for the files it matches (CARD-1729). Lines on host.Out: "DOCKER INPUT missing <path> (<reason>)" for each missing input (by path), then
// "DOCKER INPUT projects=<n> linked=<n> missing=<n>"; or one "DOCKER INPUT error: <message>". Exit 0 every input copied, 1 an
// input missing, 2 an error (and usage). Plain C#: no PowerShell types. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace Antiphon.Nightly
{
    /// <summary>The check-server-docker-inputs command's options (check-server-docker-inputs.ps1 -Repository).</summary>
    public sealed class ServerDockerInputsOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "check-server-docker-inputs [--repository <dir>]";

        /// <summary>The checkout whose projects, Dockerfile and ignore file are read.</summary>
        public string Repository { get; init; } = "";

        /// <summary>The arguments after the command name; defaultRepository is the checkout the CLI was built in.</summary>
        public static ServerDockerInputsOptions Parse(IReadOnlyList<string> arguments, string defaultRepository)
        {
            var flags = NightlyArgs.Parse(arguments, new[] { "--repository" }, Array.Empty<string>());
            var repository = flags.Value("--repository", "");
            return new ServerDockerInputsOptions { Repository = string.IsNullOrWhiteSpace(repository) ? defaultRepository ?? "" : repository };
        }
    }

    /// <summary>The linked-input guard (check-server-docker-inputs.ps1).</summary>
    public static class ServerDockerInputs
    {
        /// <summary>Exit 0: every linked input is copied.</summary>
        public const int Complete = 0;

        /// <summary>Exit 1: an input is missing from the image.</summary>
        public const int Missing = 1;

        /// <summary>Exit 2: the inputs could not be checked.</summary>
        public const int Error = 2;

        private const RegexOptions Insensitive = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex From = new Regex(@"^\s*FROM\s+\S+(?:\s+AS\s+(\S+))?", Insensitive);
        private static readonly Regex Publish = new Regex(@"\bdotnet\s+publish\s+(\S+)", Insensitive);
        private static readonly Regex Workdir = new Regex(@"^\s*WORKDIR\s+(\S+)\s*$", Insensitive);
        private static readonly Regex Copy = new Regex(@"^\s*COPY\s+(.+)$", Insensitive);
        private static readonly Regex CopyFrom = new Regex("^--from=", Insensitive);
        private static readonly Regex Ownership = new Regex(@"^(--(?:chown|chmod)=\S+\s+)+", Insensitive);
        private static readonly Regex Token = new Regex("\"[^\"]*\"|\\S+", RegexOptions.CultureInvariant);
        private static readonly Regex Dynamic = new Regex("[$@%]", RegexOptions.CultureInvariant);
        private const string ThisFileDirectory = "$(MSBuildThisFileDirectory)";
        private static readonly Regex OptionalImport = new Regex(@"\A\s*Exists\(\s*(['""])(.*?)\1\s*\)\s*\z", Insensitive);
        private const string TestsOnly =
            "'$([System.IO.Path]::GetDirectoryName($(MSBuildProjectDirectory)))' == '$(MSBuildThisFileDirectory)tests'";
        private static readonly Regex Wildcard = new Regex("[*?]", RegexOptions.CultureInvariant);

        // The files an MSBuild-style wildcard include matches under the directory before its first wildcard segment.
        private static List<string> ExpandWildcard(IFileSystem files, string projectDirectory, string include, char separator, string item)
        {
            var segments = include.Replace('\\', '/').Split('/');
            var fixedCount = 0;
            while (fixedCount < segments.Length && !Wildcard.IsMatch(segments[fixedCount])) fixedCount++;
            var root = files.Path.GetFullPath(JoinPath(projectDirectory, string.Join("/", segments.Take(fixedCount)), separator));
            var pattern = new System.Text.StringBuilder("^");
            foreach (var segment in segments.Skip(fixedCount))
            {
                if (segment == "**") { pattern.Append("(?:[^/]+/)*"); continue; }
                pattern.Append(Regex.Escape(segment).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]")).Append('/');
            }
            var regex = new Regex(pattern.ToString().TrimEnd('/') + "$", RegexOptions.CultureInvariant);
            var matched = new List<string>();
            if (files.Directory.Exists(root))
            {
                foreach (var file in files.Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var relative = files.Path.GetRelativePath(root, file).Replace('\\', '/');
                    if (regex.IsMatch(relative)) matched.Add(files.Path.GetFullPath(file));
                }
            }
            if (matched.Count == 0) throw new InvalidOperationException("Wildcard " + item + " matches no file: " + include);
            matched.Sort(StringComparer.Ordinal);
            return matched;
        }

        private sealed record CopyRule(string Source, string Target, bool DirectoryTarget);

        /// <summary>Checks options.Repository and writes the lines to host.Out. Returns Complete, Missing or Error.</summary>
        public static int Run(ServerDockerInputsOptions options, NightlyHost host, IFileSystem files)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (files == null) throw new ArgumentNullException(nameof(files));
            try
            {
                return Check(files.Path.GetFullPath(options.Repository), host.Out, files);
            }
            catch (Exception e)
            {
                // Fail closed: whatever stopped the check (an unreadable or malformed file, an unsupported line) is exit 2.
                host.Out.WriteLine("DOCKER INPUT error: " + e.Message);
                return Error;
            }
        }

        private static int Check(string repository, TextWriter output, IFileSystem files)
        {
            var missing = new List<string>();
            var projects = new HashSet<string>(StringComparer.Ordinal);
            var linked = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (dockerfile, stage) in new[] { ("Dockerfile", "server-build"), ("docker/session-runner-grok/Dockerfile", "build") })
            {
                var file = files.Path.Combine(repository, dockerfile);
                var (copies, roots) = BuildCopies(files.File.ReadAllText(file), stage);
                var ignore = files.File.Exists(file + ".dockerignore") ? file + ".dockerignore" : files.Path.Combine(repository, ".dockerignore");
                var rules = IgnoreRules(files.File.ReadAllLines(ignore));
                var missingReason = MissingInputReason(repository, files, copies, rules);
                var required = ImageInputs(repository, files, roots, projects, linked, missingReason);
                foreach (var path in required.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ThenBy(p => p, StringComparer.Ordinal))
                {
                    var reason = missingReason(path);
                    if (reason != null)
                        missing.Add((stage == "server-build" ? "" : dockerfile + ": ") + path + " (" + reason + ")");
                }
            }
            if (linked.Count == 0) throw new InvalidOperationException("No projects or linked inputs found");
            foreach (var failure in missing) output.WriteLine("DOCKER INPUT missing " + failure);
            output.WriteLine("DOCKER INPUT projects=" + projects.Count + " linked=" + linked.Count + " missing=" + missing.Count);
            return missing.Count == 0 ? Complete : Missing;
        }

        private static HashSet<string> ImageInputs(string repository, IFileSystem files, List<string> roots,
            HashSet<string> projects, HashSet<string> linked, Func<string, string> missingReason)
        {
            var required = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<(string Project, string File)>();
            var imageProjects = new HashSet<string>(StringComparer.Ordinal);
            foreach (var root in roots) VisitProject(root);
            foreach (var shared in new[] { "global.json", "Directory.Packages.props" })
                if (files.File.Exists(files.Path.Combine(repository, shared))) required.Add(shared);
            foreach (var path in files.Directory.EnumerateFiles(repository))
                if (string.Equals(files.Path.GetFileName(path), "NuGet.config", StringComparison.OrdinalIgnoreCase))
                    required.Add(files.Path.GetFileName(path));
            return required;

            void VisitProject(string project)
            {
                if (!imageProjects.Add(project)) return;
                projects.Add(project);
                Visit(project, project);
                foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
                {
                    // MSBuild finds the nearest file of each kind independently. A parent
                    // shadowed by that file is reached only through an explicit import.
                    var search = files.Path.GetDirectoryName(project);
                    while (search != null)
                    {
                        var candidate = Normalize(files.Path.Combine(search, name));
                        if (files.File.Exists(files.Path.Combine(repository, candidate)))
                        {
                            Visit(project, candidate);
                            break;
                        }
                        search = search.Length == 0 ? null : files.Path.GetDirectoryName(search);
                    }
                }
            }

            void Visit(string project, string file)
            {
                if (!visited.Add((project, file))) return;
                required.Add(file);
                var directory = files.Path.GetDirectoryName(project) ?? "";
                var fileDirectory = files.Path.GetDirectoryName(file) ?? "";
                var xml = new XmlDocument { XmlResolver = null };
                xml.LoadXml(files.File.ReadAllText(files.Path.Combine(repository, file)));
                foreach (XmlElement item in xml.SelectNodes("//ItemGroup/*[@Include] | //Import[@Project]"))
                {
                    var import = item.Name == "Import";
                    if (!import && item.ParentNode is XmlElement group &&
                        string.Equals(group.GetAttribute("Condition").Trim(), TestsOnly, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(files.Path.GetDirectoryName(directory), files.Path.Combine(fileDirectory, "tests"), StringComparison.Ordinal))
                        continue;

                    var attribute = import ? "Project" : "Include";
                    var kind = item.Name + " " + attribute;
                    foreach (var include in item.GetAttribute(attribute).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        // Package assets (e.g. ConPTY) arrive at restore, not through the checkout.
                        if (item.Name == "Content" && include.StartsWith("$(Pkg", StringComparison.Ordinal)) continue;
                        var fromFile = include.StartsWith(ThisFileDirectory, StringComparison.OrdinalIgnoreCase);
                        var literal = fromFile ? include.Substring(ThisFileDirectory.Length).TrimStart('/', '\\') : include;
                        if (Dynamic.IsMatch(literal)) throw new InvalidOperationException("Dynamic " + kind + " needs guard support: " + include);
                        var parent = import || fromFile ? fileDirectory : directory;
                        var pathInRepo = files.Path.Combine(repository, parent, literal.Replace('\\', '/'));
                        var relative = Normalize(files.Path.GetRelativePath(repository, pathInRepo).Replace('\\', '/'));
                        if (import)
                        {
                            var condition = OptionalImport.Match(item.GetAttribute("Condition"));
                            if (condition.Success && string.Equals(condition.Groups[2].Value, include, StringComparison.Ordinal)
                                && missingReason(relative) != null)
                                continue;
                            required.Add(relative);
                            if (files.File.Exists(files.Path.Combine(repository, relative))) Visit(project, relative);
                            continue;
                        }
                        if (item.Name == "ProjectReference")
                        {
                            VisitProject(relative);
                            continue;
                        }
                        // Also protect explicitly embedded files after a move into their consuming project.
                        var external = directory.Length > 0 && !relative.StartsWith(directory.Replace('\\', '/') + "/", StringComparison.Ordinal);
                        if (!external && item.Name != "EmbeddedResource") continue;
                        var paths = Wildcard.IsMatch(literal)
                            ? ExpandWildcard(files, files.Path.Combine(repository, parent), literal, files.Path.DirectorySeparatorChar, kind)
                                .Select(path => files.Path.GetRelativePath(repository, path).Replace('\\', '/'))
                            : new[] { relative };
                        foreach (var path in paths)
                        {
                            required.Add(path);
                            if (external) linked.Add(path);
                        }
                    }
                }
            }
        }

        private static Func<string, string> MissingInputReason(string repository, IFileSystem files,
            List<CopyRule> copies, (bool Negated, Regex Pattern)[] rules)
        {
            var separator = files.Path.DirectorySeparatorChar;
            var sources = copies.Select(copy => copy.Source).Distinct().ToDictionary(source => source, source =>
                (IsDirectory: files.Directory.Exists(JoinPath(repository, source, separator)), Pattern: GlobPattern(source)));
            return path =>
            {
                if (!files.File.Exists(JoinPath(repository, path, separator))) return "source absent";
                if (IsIgnored(path, rules)) return "dockerignore excludes input";
                var expected = "src/" + path;
                foreach (var copy in copies)
                {
                    var source = copy.Source;
                    string actual = null;
                    if (sources[source].IsDirectory && (source.Length == 0 || path.StartsWith(source + "/", StringComparison.Ordinal)))
                    {
                        var suffix = source.Length == 0 ? path : path.Substring(source.Length + 1);
                        actual = Normalize(copy.Target + "/" + suffix);
                    }
                    else if (sources[source].Pattern.IsMatch(path))
                    {
                        actual = copy.DirectoryTarget ? Normalize(copy.Target + "/" + path.Split('/')[^1]) : copy.Target;
                    }
                    if (string.Equals(actual, expected, StringComparison.Ordinal)) return null;
                }
                return "no COPY to /" + expected + " before publish";
            };
        }

        // COPYs must precede the first publish. One continued RUN can publish several projects.
        private static (List<CopyRule>, List<string>) BuildCopies(string dockerfile, string buildStage)
        {
            var roots = new List<string>();
            var copies = new List<CopyRule>();
            var stage = "";
            var workdir = "";
            foreach (var line in Regex.Split(Regex.Replace(dockerfile, @"\\\r?\n", " "), @"\r?\n"))
            {
                var from = From.Match(line);
                if (from.Success)
                {
                    stage = from.Groups[1].Value;
                    workdir = "";
                    continue;
                }
                if (!string.Equals(stage, buildStage, StringComparison.OrdinalIgnoreCase)) continue;
                if (line.TrimStart().StartsWith("RUN ", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (Match match in Publish.Matches(line))
                    {
                        var root = match.Groups[1].Value.Trim('"');
                        if (!root.EndsWith(".csproj", StringComparison.Ordinal)) throw new InvalidOperationException("Unsupported publish: " + line);
                        roots.Add(Normalize(root));
                    }
                }
                if (roots.Count > 0) continue;
                var dir = Workdir.Match(line);
                if (dir.Success)
                {
                    var value = dir.Groups[1].Value;
                    workdir = Normalize(value.StartsWith('/') ? value : workdir + "/" + value);
                }
                var tokens = LocalCopy(line);
                if (tokens == null) continue;
                var destination = tokens[^1];
                var target = Normalize(destination.StartsWith('/') ? destination : workdir + "/" + destination);
                var directoryTarget = destination.EndsWith('/') || destination == "." || tokens.Length > 2;
                foreach (var source in tokens.Take(tokens.Length - 1)) copies.Add(new CopyRule(Normalize(source), target, directoryTarget));
            }
            if (roots.Count == 0) throw new InvalidOperationException("Missing " + buildStage + " stage or dotnet publish");
            return (copies, roots);
        }

        // A logical line with local COPY sources followed by the destination, or no context read.
        internal static string[] LocalCopy(string line)
        {
            var copy = Copy.Match(line);
            if (!copy.Success) return null;
            var body = Ownership.Replace(copy.Groups[1].Value, "");
            if (CopyFrom.IsMatch(body)) return null;
            if (body.StartsWith("--", StringComparison.Ordinal) || body.Contains('$')) throw new InvalidOperationException("Unsupported COPY: " + line);
            var tokens = body.StartsWith('[') ? JsonTokens(body, line) : Token.Matches(body).Select(m => m.Value.Trim('"')).ToArray();
            if (tokens.Length < 2) throw new InvalidOperationException("Invalid COPY: " + line);
            return tokens;
        }

        // The exec form: a JSON array of strings.
        private static string[] JsonTokens(string body, string line)
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Invalid COPY: " + line);
            return document.RootElement.EnumerateArray()
                .Select(element => element.ValueKind == JsonValueKind.String ? element.GetString() : throw new InvalidOperationException("Invalid COPY: " + line))
                .ToArray();
        }

        // Join-Path: one separator between the parent and the child.
        private static string JoinPath(string parent, string child, char separator) =>
            parent.TrimEnd('\\', '/') + separator + child.TrimStart('\\', '/');

        /// <summary>A repository-relative path with '/' separators and no '.', '..' or empty segments; a '..' above the root throws.</summary>
        public static string Normalize(string path)
        {
            var parts = new List<string>();
            foreach (var part in path.Replace('\\', '/').Split('/'))
            {
                if (part.Length == 0 || part == ".") continue;
                if (part == "..")
                {
                    if (parts.Count == 0) throw new InvalidOperationException("Path escapes root: " + path);
                    parts.RemoveAt(parts.Count - 1);
                }
                else
                {
                    parts.Add(part);
                }
            }
            return string.Join("/", parts);
        }

        /// <summary>A Docker-style glob ('**/', '**', '*', '?'; '*' and '?' stop at '/') over the whole path, case-sensitive.</summary>
        public static bool Glob(string pattern, string path) => GlobPattern(pattern).IsMatch(path);

        internal static Regex GlobPattern(string pattern, bool descendants = false)
        {
            var regex = Regex.Escape(pattern).Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
            return new Regex("^" + regex + (descendants ? "(?:/.*)?" : "") + @"\z", RegexOptions.CultureInvariant);
        }

        /// <summary>
        /// True when the ignore rules exclude the path or one of its parent directories (Docker cannot re-include a child of
        /// an excluded directory); later rules win, '!' re-includes.
        /// </summary>
        public static bool IsIgnored(string path, IReadOnlyList<string> rules) =>
            IsIgnored(path, IgnoreRules(rules));

        private static (bool Negated, Regex Pattern)[] IgnoreRules(IEnumerable<string> lines) =>
            lines.Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith('#'))
                .Select(line => (line.StartsWith('!'), GlobPattern(line.TrimStart('!').Trim('/')))).ToArray();

        private static bool IsIgnored(string path, (bool Negated, Regex Pattern)[] rules)
        {
            var parts = path.Split('/');
            for (var i = 1; i <= parts.Length; i++)
            {
                var prefix = string.Join("/", parts.Take(i));
                var ignored = false;
                foreach (var rule in rules)
                    if (rule.Pattern.IsMatch(prefix)) ignored = !rule.Negated;
                if (ignored) return true;
            }
            return false;
        }
    }
}
