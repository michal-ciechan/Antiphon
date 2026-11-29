using Antiphon.HostCleanup.Checkpoints;
using System.Text.RegularExpressions;
using System.Xml;

namespace Antiphon.Checkpoints;

// Repository XML is checked as data before invoking the SDK. The second pass
// checks the SDK's actual import list before graph evaluation and the build.
internal static class CleanProjectContainment
{
    private static readonly string[] DirectoryImports =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];
    private static readonly string[] ImportProperties =
    [
        "DirectoryBuildPropsPath", "DirectoryBuildTargetsPath", "DirectoryPackagesPropsPath",
        "CustomBeforeDirectoryBuildProps", "CustomAfterDirectoryBuildProps",
        "CustomBeforeMicrosoftCommonProps", "CustomAfterMicrosoftCommonProps",
        "CustomBeforeMicrosoftCommonTargets", "CustomAfterMicrosoftCommonTargets",
    ];
    private static readonly string[] ExtensionsProperties = ["MSBuildProjectExtensionsPath", "BaseIntermediateOutputPath"];
    private static readonly Regex Property = new(@"\$\(([a-zA-Z_][a-zA-Z0-9_.-]*)\)", RegexOptions.CultureInvariant);
    private static readonly Regex SdkName = new(@"^[a-zA-Z0-9_.-]+(?:/[a-zA-Z0-9_.+-]+)?$", RegexOptions.CultureInvariant);
    private static readonly StringComparer PropertyComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static (string Reason, string Detail)? Check(string root, string project, string outputPath,
        IReadOnlyList<KeyValuePair<string, string>> requestedProperties, int repeat, bool windows,
        TextWriter console, CancellationToken cancellationToken, out string? canonicalProject)
    {
        canonicalProject = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var paths = new CleanProjectPath(root);
            var selection = Path.Combine(root, project);
            var resolved = paths.Resolve(selection);
            if (!ProjectWriteRoots.TryFindProjectFile(resolved, out var selected, out _))
                return ("clean_source_project_invalid", selection);
            var entry = Path.GetFullPath(Directory.Exists(resolved) ? Path.Combine(selection, Path.GetFileName(selected!)) : selection);
            paths.Resolve(entry);
            if (repeat > 1)
                canonicalProject = RepeatRequest.CanonicalProject(root, project);
            var properties = BuildStep.PropertyArguments(requestedProperties, windows, repeat, canonicalProject).ToList();
            var layout = BuildStep.AppendSharedLayout(properties, root, project, outputPath);
            var globals = new Dictionary<string, string>(PropertyComparer);
            foreach (var argument in properties)
            {
                var equals = argument.IndexOf('=');
                globals[argument["--property:".Length..equals]] = argument[(equals + 1)..];
            }
            var projects = ScanRepository(paths, entry, layout, globals, deadline.Token);
            var trace = new CleanProjectImportTrace(root, paths, layout, properties);
            console.WriteLine("CLEAN SOURCE import-preflight projects=" + projects.Count);
            foreach (var candidate in projects)
                trace.Check(candidate, deadline.Token);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { return ("clean_source_project_invalid", "MSBuild import preflight timed out"); }
        catch (OutsideCleanProject ex) { return ("clean_source_project_outside", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        { return ("clean_source_project_invalid", ex.Message); }
    }

    private static HashSet<string> ScanRepository(CleanProjectPath paths, string entry, BuildConfinement.OutputLayout layout,
        IReadOnlyDictionary<string, string> globals, CancellationToken cancellationToken)
    {
        var queue = new Queue<(string Path, string Project)>();
        var seen = new HashSet<(string, string)>();
        var projects = new HashSet<string>(PathComparer);
        EnqueueProject(entry);
        while (queue.TryDequeue(out var input))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(input)) continue;
            if (seen.Count > BuildConfinement.WalkCap)
                throw new IOException("project and import walk cap exceeded");
            var resolved = paths.Resolve(input.Path);
            if (!File.Exists(resolved)) continue; // A conditional literal import may be absent.
            var xml = SecureXml.Parse(ReceiptFile.ReadText(CheckpointCleanupDefaults.Context, resolved, cancellationToken));
            var directory = Path.GetDirectoryName(input.Path)!;
            var projectDirectory = Path.GetDirectoryName(input.Project)!;
            var declarations = xml.Descendants().Where(element => element.Parent?.Name.LocalName == "PropertyGroup"
                    && !element.Ancestors().Any(parent => parent.Name.LocalName == "Target"))
                .ToLookup(element => element.Name.LocalName, element => element.Value.Trim(), PropertyComparer);

            foreach (var element in xml.Descendants())
            {
                var sdk = element.Attribute("Sdk")?.Value ?? (element.Name.LocalName == "Sdk" ? element.Attribute("Name")?.Value : null);
                if (sdk is not null)
                {
                    foreach (var name in Split(Expand(sdk)))
                        if (!SdkName.IsMatch(name) || name.Split('/').Any(part => part is "." or ".."))
                            throw new IOException(input.Path + ": invalid SDK name " + name);
                }

                var reference = element.Name.LocalName == "ProjectReference";
                var import = element.Name.LocalName == "Import";
                var operand = reference ? element.Attribute("Include")?.Value : import ? element.Attribute("Project")?.Value : null;
                if (operand is null) continue;
                foreach (var part in Split(Expand(operand)))
                {
                    // An Import with Sdk= resolves a relative file in the SDK. MSBuild
                    // reports that resolved location in the second pass.
                    if (import && sdk is not null && !Path.IsPathRooted(FixSeparators(part)))
                    {
                        if (FixSeparators(part).Split(Path.DirectorySeparatorChar).Contains(".."))
                            throw new IOException(input.Path + ": SDK import contains a parent component " + part);
                        continue;
                    }
                    var target = Target(directory, part);
                    paths.Resolve(target);
                    target = Path.GetFullPath(target);
                    if (reference) EnqueueProject(target);
                    else queue.Enqueue((target, input.Project));
                }
            }

            foreach (var name in ImportProperties)
                foreach (var value in Values(name).Where(value => value.Length > 0))
                    foreach (var part in Split(Expand(value)))
                        EnqueueImport(Target(projectDirectory, part), input.Project);
            foreach (var name in ExtensionsProperties)
                foreach (var value in Values(name).Where(value => value.Length > 0))
                    EnqueueGenerated(Target(projectDirectory, Expand(value)), input.Project);

            IEnumerable<string> Values(string name)
            {
                if (globals.TryGetValue(name, out var global))
                    yield return global;
                if ((ImportProperties.Contains(name, PropertyComparer) || ExtensionsProperties.Contains(name, PropertyComparer))
                    && Environment.GetEnvironmentVariable(name) is { Length: > 0 } environment)
                    yield return environment;
                foreach (var declaration in declarations[name])
                    yield return declaration;
            }

            string Expand(string expression)
            {
                var text = expression;
                for (var depth = 0; depth < 16; depth++)
                {
                    var result = Property.Replace(text, match =>
                    {
                        var name = match.Groups[1].Value;
                        if (PropertyComparer.Equals(name, "MSBuildThisFileDirectory")) return directory + Path.DirectorySeparatorChar;
                        if (PropertyComparer.Equals(name, "MSBuildThisFileFullPath")) return input.Path;
                        if (PropertyComparer.Equals(name, "MSBuildProjectDirectory")) return projectDirectory;
                        if (PropertyComparer.Equals(name, "MSBuildProjectFullPath")) return input.Project;
                        var values = Values(name).Distinct(StringComparer.Ordinal).Take(2).ToArray();
                        return values.Length == 1 ? values[0] : match.Value;
                    });
                    if (result == text) break;
                    text = result;
                }
                if (text.IndexOfAny(['$', '@', '%', '*', '?']) >= 0)
                    throw new IOException(input.Path + ": unresolved import or reference " + expression);
                return text;
            }
        }
        return projects;

        void EnqueueProject(string path)
        {
            if (!projects.Add(path)) return;
            queue.Enqueue((path, path));
            var projectDirectory = Path.GetDirectoryName(path)!;
            foreach (var name in DirectoryImports)
            {
                for (var directory = projectDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
                {
                    var candidate = Path.Combine(directory, name);
                    if (CleanProjectPath.Attributes(candidate) is null) continue;
                    EnqueueImport(candidate, path);
                    break;
                }
            }
            EnqueueGenerated(Path.Combine(projectDirectory, "obj"), path);
            EnqueueGenerated(Path.Combine(layout.Artifacts, "obj", Path.GetFileNameWithoutExtension(path)), path);
            EnqueueImport(path + ".user", path);
        }

        void EnqueueGenerated(string directory, string owner)
        {
            var resolved = paths.Resolve(directory);
            if (!Directory.Exists(resolved)) return;
            var prefix = Path.GetFileName(owner) + ".";
            foreach (var file in Directory.EnumerateFiles(resolved, prefix + "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))
                    EnqueueImport(Path.Combine(directory, name), owner);
            }
        }

        void EnqueueImport(string path, string project)
        {
            paths.Resolve(path);
            queue.Enqueue((Path.GetFullPath(path), project));
        }
    }

    private static string[] Split(string value) => value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private static string Target(string directory, string value) => Path.Combine(directory, FixSeparators(value));
    private static string FixSeparators(string value) => value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
}
