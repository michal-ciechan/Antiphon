using Antiphon.HostCleanup.Checkpoints;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Antiphon.Checkpoints;

// Read checkout XML as data before any MSBuild project evaluation. The
// project closure supplies the static boundary for the effective import trace.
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
    private static readonly HashSet<string> NativeSdks = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.NET.Sdk", "Microsoft.NET.Sdk.Web", "Microsoft.NET.Sdk.Worker",
        "Microsoft.NET.Sdk.Razor", "Microsoft.NET.Sdk.BlazorWebAssembly",
    };
    private static readonly HashSet<string> RowProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "Configuration", "TargetFramework", "RuntimeIdentifier", "SelfContained", "UseAppHost",
        // AnalyzerPolicy: inner-loop rows add RunAnalyzers=false (bd96cc8313); a caller may name it too.
        AnalyzerPolicy.Property,
    };
    private static readonly Regex SimpleValue = new(@"\A[A-Za-z0-9._+-]+\z", RegexOptions.CultureInvariant);
    private static readonly StringComparer PropertyComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static (string Reason, string Detail)? Check(string root, string project, string outputPath,
        IReadOnlyList<KeyValuePair<string, string>> requestedProperties, int repeat, bool windows,
        CancellationToken cancellationToken, out CleanProjectBuild? build)
    {
        build = null;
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
            var canonicalProject = repeat > 1 ? RepeatRequest.CanonicalProject(root, project) : null;
            var properties = BuildStep.PropertyArguments(requestedProperties, windows, repeat, canonicalProject, repositoryRoot: root).ToList();
            var layout = BuildStep.AppendSharedLayout(properties, root, project, outputPath);
            var sdk = new CleanSdkEnvironment(root, layout.Owned);
            sdk.AddProperties(properties);
            var packages = new CleanProjectPath(sdk.PackageRoot);
            var globals = new Dictionary<string, string>(PropertyComparer);
            foreach (var argument in properties)
            {
                var equals = argument.IndexOf('=');
                globals[argument["--property:".Length..equals]] = argument[(equals + 1)..];
            }
            var projects = Scan(root, paths, packages, entry, layout, globals, postRestore: false, deadline.Token);
            foreach (var (name, value) in requestedProperties)
                if (!RowProperties.Contains(name) || !SimpleValue.IsMatch(value))
                    throw new ForbiddenCleanProject("unsupported clean-source build property " + name);
            build = new CleanProjectBuild(root, entry, paths, layout, sdk, properties, projects,
                token => Scan(root, paths, packages, entry, layout, globals, postRestore: true, token));
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { return ("clean_source_project_invalid", "MSBuild import preflight timed out"); }
        catch (OutsideCleanProject ex) { return ("clean_source_project_outside", ex.Message); }
        catch (ForbiddenCleanProject ex) { return ("clean_source_forbidden_construct", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        { return ("clean_source_project_invalid", ex.Message); }
    }

    private static HashSet<string> Scan(string root, CleanProjectPath paths, CleanProjectPath packages, string entry,
        BuildConfinement.OutputLayout layout, IReadOnlyDictionary<string, string> globals, bool postRestore,
        CancellationToken cancellationToken)
    {
        var inventory = Inventory(root, paths, cancellationToken);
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
            var xml = inventory.TryGetValue(resolved, out var inventoried) ? inventoried : ReadXml(resolved, cancellationToken);
            var directory = Path.GetDirectoryName(input.Path)!;
            var projectDirectory = Path.GetDirectoryName(input.Project)!;
            var declarations = xml.Descendants().Where(element => element.Parent?.Name.LocalName == "PropertyGroup"
                    && !element.Ancestors().Any(parent => parent.Name.LocalName == "Target"))
                .ToLookup(element => element.Name.LocalName, element => element.Value.Trim(), PropertyComparer);
            var generated = postRestore && input.Path.StartsWith(
                Path.GetFullPath(Path.Combine(layout.Artifacts, "obj")) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                && Path.GetFileName(input.Path).Contains(".nuget.g.", StringComparison.OrdinalIgnoreCase);
            CleanProjectXmlPolicy.Check(xml, input.Path, selected: true, generated,
                expression => CheckPath(expression, directory, allowPackage: generated));

            foreach (var element in xml.Descendants())
            {
                var sdk = element.Attribute("Sdk")?.Value ?? (element.Name.LocalName == "Sdk" ? element.Attribute("Name")?.Value : null);
                if (sdk is not null)
                {
                    RequireStable(sdk);
                    if (element.Attribute("Version") is not null || element.Attribute("MinimumVersion") is not null)
                        throw new ForbiddenCleanProject(input.Path + ": explicit SDK version in project XML");
                    foreach (var name in Split(Expand(sdk)))
                        if (!NativeSdks.Contains(name))
                            throw new ForbiddenCleanProject(input.Path + ": unsupported SDK " + name);
                }

                var reference = element.Name.LocalName == "ProjectReference";
                var import = element.Name.LocalName == "Import";
                if (reference && element.DescendantsAndSelf().SelectMany(node => node.Attributes().Select(attribute => attribute.Name.LocalName)
                        .Concat(node.Elements().Select(child => child.Name.LocalName)))
                    .Any(name => name is "AdditionalProperties" or "GlobalPropertiesToRemove" or "SetTargetFramework"
                        or "SetConfiguration" or "SetPlatform"))
                    throw new ForbiddenCleanProject(input.Path + ": project reference property override");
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
                    var target = Target(reference ? projectDirectory : directory, part);
                    if (import && packages.Contains(target)
                        && (generated || operand.StartsWith("$(NuGetPackageRoot)", StringComparison.OrdinalIgnoreCase)))
                    {
                        packages.Resolve(target);
                        if (!generated) RequireStable(operand);
                        continue;
                    }
                    paths.Resolve(target);
                    if (Path.IsPathRooted(FixSeparators(operand)))
                        throw new ForbiddenCleanProject(input.Path + ": absolute import or reference");
                    RequireStable(operand);
                    target = Path.GetFullPath(target);
                    if (reference) EnqueueProject(target);
                    else queue.Enqueue((target, input.Project));
                }
            }

            foreach (var name in ImportProperties)
                foreach (var value in Values(name).Where(value => value.Length > 0))
                    foreach (var part in Split(Expand(value)))
                    {
                        var target = Target(projectDirectory, part);
                        paths.Resolve(target);
                        RequireStable(value);
                        EnqueueImport(target, input.Project);
                    }
            foreach (var name in ExtensionsProperties)
                foreach (var value in Values(name).Where(value => value.Length > 0))
                {
                    var target = Target(projectDirectory, Expand(value));
                    paths.Resolve(target);
                    RequireStable(value);
                    EnqueueGenerated(target, input.Project);
                }

            IEnumerable<string> Values(string name)
            {
                if (globals.TryGetValue(name, out var global))
                {
                    yield return global;
                    yield break;
                }
                    foreach (var declaration in declarations[name])
                    yield return declaration;
            }

            void CheckPath(string expression, string baseDirectory, bool allowPackage)
            {
                var target = Target(baseDirectory, Expand(expression));
                if (allowPackage && packages.Contains(target)) packages.Resolve(target);
                else paths.Resolve(target);
                RequireStable(expression);
            }

            void RequireStable(string expression)
            {
                foreach (Match match in Property.Matches(expression))
                    if (!PropertyComparer.Equals(match.Groups[1].Value, "MSBuildThisFileDirectory")
                        && !PropertyComparer.Equals(match.Groups[1].Value, "MSBuildThisFileFullPath")
                        && !PropertyComparer.Equals(match.Groups[1].Value, "MSBuildProjectDirectory")
                        && !PropertyComparer.Equals(match.Groups[1].Value, "MSBuildProjectFullPath")
                        && !PropertyComparer.Equals(match.Groups[1].Value, "NuGetPackageRoot"))
                        throw new ForbiddenCleanProject(input.Path + ": dynamic filesystem operand " + expression);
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
                    throw new ForbiddenCleanProject(input.Path + ": unresolved filesystem operand " + expression);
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
            CheckAutomaticFiles(projectDirectory);
            EnqueueGenerated(Path.Combine(projectDirectory, "obj"), path);
            EnqueueGenerated(Path.Combine(layout.Artifacts, "obj", Path.GetFileNameWithoutExtension(path)), path);
            EnqueueImport(path + ".user", path);
        }

        void CheckAutomaticFiles(string directory)
        {
            for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
            {
                foreach (var name in new[] { "Directory.Build.rsp", "global.json" })
                {
                    var candidate = Path.Combine(current, name);
                    if (CleanProjectPath.Attributes(candidate) is null) continue;
                    var resolved = paths.Resolve(candidate);
                    if (name.EndsWith(".rsp", StringComparison.Ordinal)
                        && ReceiptFile.ReadText(CheckpointCleanupDefaults.Context, resolved, cancellationToken).Split('\n')
                            .Select(line => line.Trim()).Any(line => line.Length > 0 && !line.StartsWith('#') && line != "-nodeReuse:false"))
                        throw new ForbiddenCleanProject(candidate + ": unsupported MSBuild response file argument");
                }
            }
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

    private static Dictionary<string, XDocument> Inventory(string root, CleanProjectPath paths, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        var files = new Dictionary<string, XDocument>(PathComparer);
        var count = 0;
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count > 100_000) throw new IOException("clean checkout inventory cap exceeded");
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if ((attributes & FileAttributes.ReparsePoint) == 0) pending.Push(entry);
                    continue;
                }
                var extension = Path.GetExtension(entry);
                if (!extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase)
                    && !extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
                    && !extension.Equals(".targets", StringComparison.OrdinalIgnoreCase))
                    continue;
                var resolved = paths.Resolve(entry);
                if (files.ContainsKey(resolved)) continue;
                var xml = ReadXml(resolved, cancellationToken);
                CleanProjectXmlPolicy.Check(xml, entry, selected: false, generated: false);
                files.Add(resolved, xml);
            }
        }
        return files;
    }

    private static XDocument ReadXml(string path, CancellationToken cancellationToken) =>
        SecureXml.Parse(ReceiptFile.ReadText(CheckpointCleanupDefaults.Context, path, cancellationToken));

    private static string[] Split(string value) => value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private static string Target(string directory, string value) => Path.Combine(directory, FixSeparators(value));
    private static string FixSeparators(string value) => value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
}
