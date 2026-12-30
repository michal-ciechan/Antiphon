using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Build.Construction;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Framework;

namespace Antiphon.LandGraphAudit;

/// <summary>
/// Plan D-2/D-3: evaluate each MSBuild project of the solution the way the land's
/// `dotnet build --artifacts-path &lt;tmp&gt; --configuration Debug` would see it, with no restore,
/// and refuse every evaluated item whose FullPath is docs/**/*.md or the root README.md.
/// </summary>
internal static class SolutionAudit
{
    private const string SolutionConfiguration = "Debug";
    private const string SolutionPlatform = "Any CPU";

    public static int Run(string repo, string solution, string sdkDirectory, TextWriter output, bool projectTimings)
    {
        // Each pass has its own budget. The old single wait covered both passes and the copy.
        var passBudget = EvaluationBudget.PassTimeout;
        var copyBudget = EvaluationBudget.CopyTimeout;
        string? artifacts = null;
        EvaluationSnapshot? baseline = null;
        CanaryRepository? canary = null;
        using var diagnostics = new StringWriter();

        // CARD-2737: the expression scan and the file listing run before the pass clocks, like the
        // pin check in Program. On a busy disk they cost seconds that belong to no evaluation pass.
        // The process watchdog (EvaluationBudget.ToolCeilingSeconds) still ends a runaway here, and
        // the listing keeps its own 10 s git limit.
        // Locator has registered the SDK before this method is entered. Inspect every
        // repository evaluation expression, including inactive branches and metadata.
        var scanClock = System.Diagnostics.Stopwatch.StartNew();
        var expressionRefusals = new SortedSet<string>(StringComparer.Ordinal);
        EvaluationExpressionPolicy.Check(repo, expressionRefusals);
        if (expressionRefusals.Count > 0)
        {
            foreach (var refusal in expressionRefusals) output.WriteLine(refusal);
            return Program.Refused;
        }

        var tracked = BuildInputPolicy.TrackedFiles(repo);
        var timings = projectTimings ? output : null;
        output.WriteLine($"timing: {solution} scan elapsed {scanClock.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} s (no phase budget)");
        output.Flush();
        try
        {
            return AuditPhases.Run(
                solution,
                output,
                new WallClock(),
                passBudget,
                copyBudget,
                pass1: () =>
                {
                    artifacts = Path.Combine(Path.GetTempPath(), "antiphon-landgraph-artifacts-" + Guid.NewGuid().ToString("N"));
                    baseline = new EvaluationSnapshot(repo, repo);
                    return RunPass(repo, solution, sdkDirectory, output, tracked, artifacts, baseline, timings, 1);
                },
                copy: () =>
                {
                    canary = CanaryRepository.Create(repo);
                    return Program.Approved;
                },
                pass2: () =>
                {
                    output.WriteLine("phase=pass2");
                    output.Flush();
                    if (canary is null || baseline is null || artifacts is null)
                        return Program.Fail("evaluation produced no baseline");
                    var changed = new EvaluationSnapshot(canary.Root, repo);
                    try
                    {
                        var second = RunPass(canary.Root, solution, sdkDirectory, diagnostics, tracked, artifacts, changed, timings, 2);
                        if (second != Program.Approved)
                        {
                            output.WriteLine($"refused: differential canary evaluation refused: {Program.OneLine(diagnostics.ToString())}");
                            return Program.Refused;
                        }
                    }
                    catch (Exception ex)
                    {
                        // A previously successful evaluation that fails after changing only documentation
                        // is itself a dependency witness (not an approval and not a baseline load failure).
                        output.WriteLine($"refused: differential canary evaluation failed: {Program.OneLine(Program.Describe(ex))}");
                        return Program.Refused;
                    }

                    var difference = baseline.Difference(changed, canary.IsIgnoredRepositoryFile);
                    if (difference is not null)
                    {
                        output.WriteLine($"refused: differential {difference}");
                        return Program.Refused;
                    }

                    return Program.Approved;
                },
                onTimeout: () =>
                {
                    try { canary?.Dispose(); }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"canary delete failed: {ex.GetType().Name}: {ex.Message}");
                    }

                    CanaryRepository.DeleteActive();
                },
                copyClock: new WallClock(CanaryRepository.CancelCopy));
        }
        finally
        {
            canary?.Dispose();
        }
    }

    private static int RunPass(string repo, string solution, string sdkDirectory, TextWriter output,
        string[] tracked, string scratch, EvaluationSnapshot snapshot, TextWriter? timings, int pass)
    {
        var solutionPath = Path.GetFullPath(Path.Combine(repo, solution));
        var parsed = SolutionFile.Parse(solutionPath);
        var configuration = parsed.SolutionConfigurations.FirstOrDefault(c =>
                c.ConfigurationName == SolutionConfiguration && c.PlatformName == SolutionPlatform)
            ?? parsed.SolutionConfigurations.FirstOrDefault(c => c.ConfigurationName == SolutionConfiguration);

        // ArtifactsPath points at a directory that is never created: evaluation then finds no
        // restore output (D-12) and nothing under the repository's obj/ is read or written.
        var errors = new ErrorLogger();
        // The child process owns MSBuild's XML cache for this audit. Same-path SDK definitions
        // can reuse parsed XML. Relocated definitions have new absolute paths, and every
        // evaluation uses the new pass's filesystem context and global properties.
        using var collection = new ProjectCollection(
            globalProperties: null, loggers: [errors], remoteLoggers: null,
            ToolsetDefinitionLocations.Default, maxNodeCount: 1, onlyLogCriticalEvents: false,
            loadProjectsReadOnly: true, useAsynchronousLogging: false, reuseProjectRootElementCache: true,
            enableTargetOutputLogging: false);
        var fileSystem = new RecordingFileSystem(repo);
        var context = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared, fileSystem);
        var refusals = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        Func<string, string> realPath = fileSystem.ResolvePath;
        var realRepo = realPath(repo);
        var inputs = new BuildInputPolicy(repo, sdkDirectory, tracked, realPath);
        var evaluatedProjects = new ConcurrentDictionary<string, byte>(BuildInputPolicy.PathComparer);
        var evaluations = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var memberConfiguration = new Dictionary<string, (string? Configuration, string? Platform)>(BuildInputPolicy.PathComparer);
        var outsideSolution = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var explicitMemberConfiguration = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        // Membership is complete before any project is evaluated. A ProjectReference is resolved
        // while its parent is evaluated, and that parent can appear earlier in the solution than
        // the target. Recording members on the way through would clear Configuration for a target
        // that the solution does build.
        var solutionProjects = new List<(string Path, Dictionary<string, string> Globals)>();
        foreach (var entry in parsed.ProjectsInOrder)
        {
            if (entry.ProjectType == SolutionProjectType.SolutionFolder) continue;
            // The solution build also builds an entry of any other type it can load as a project
            // (a .dcproj, an .esproj); one the audit does not evaluate is a failed evaluation, never a pass.
            if (entry.ProjectType != SolutionProjectType.KnownToBeMSBuildFormat)
                return Program.Fail($"{solution} entry {entry.RelativePath} has project type {entry.ProjectType}, which the audit does not evaluate");

            var globals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Configuration"] = SolutionConfiguration,
                ["ArtifactsPath"] = scratch,
                ["SolutionDir"] = Path.GetDirectoryName(solutionPath) + Path.DirectorySeparatorChar,
                ["SolutionExt"] = Path.GetExtension(solutionPath),
                ["SolutionFileName"] = Path.GetFileName(solutionPath),
                ["SolutionName"] = Path.GetFileNameWithoutExtension(solutionPath),
                ["SolutionPath"] = solutionPath,
            };
            if (configuration is not null && entry.ProjectConfigurations.TryGetValue(configuration.FullName, out var mapped))
            {
                globals["Configuration"] = mapped.ConfigurationName;
                globals["Platform"] = mapped.PlatformName == "Any CPU" ? "AnyCPU" : mapped.PlatformName;
            }

            var absolutePath = MsBuildFullPath(entry.AbsolutePath);
            memberConfiguration[absolutePath] = (
                globals.TryGetValue("Configuration", out var configurationName) ? configurationName : null,
                globals.TryGetValue("Platform", out var platformName) ? platformName : null);
            solutionProjects.Add((absolutePath, globals));
        }

        // Workers share the pass's read caches. Evaluation keys are claimed before any loading,
        // so a reference cycle or overlap between solution members never waits or evaluates twice.
        Parallel.ForEach(solutionProjects, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount)
        }, entry => Evaluate(entry.Path, entry.Globals));

        void Evaluate(string projectPath, Dictionary<string, string> globals)
        {
            projectPath = MsBuildFullPath(projectPath);
            // A cycle or a second solution entry must not repeat the same evaluation. Different
            // global properties still need their own evaluation (including each target framework).
            var key = projectPath + "\0" + string.Join('\0', globals.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p => p.Key.ToUpperInvariant() + "=" + p.Value));
            if (!evaluations.TryAdd(key, 0)) return;
            evaluatedProjects.TryAdd(projectPath, 0);
            var started = Stopwatch.GetTimestamp();
            Project? project;
            fileSystem.Owner = Display(repo, projectPath);
            try
            {
                project = Project.FromFile(projectPath, new ProjectOptions
                {
                    GlobalProperties = globals,
                    ProjectCollection = collection,
                    EvaluationContext = context,
                    LoadSettings = ProjectLoadSettings.RecordDuplicateButNotCircularImports
                                   | ProjectLoadSettings.RecordEvaluatedItemElements,
                });
            }
            finally { fileSystem.Owner = null; }
            var loaded = Stopwatch.GetTimestamp();
            try
            {
                errors.ThrowIfAny(projectPath);
                var projectRefusals = new SortedSet<string>(StringComparer.Ordinal);
                inputs.Check(project, projectRefusals);
                var checkedInputs = Stopwatch.GetTimestamp();
                var items = project.AllEvaluatedItems.Select(item => (Item: item, Path: item.GetMetadataValue("FullPath"))).ToArray();
                snapshot.Add(project, globals, items);
                foreach (var (item, itemPath) in items)
                {
                    var fullPath = SkippablePath(repo, realRepo, itemPath,
                        Path.Combine(project.DirectoryPath, item.EvaluatedInclude), realPath);
                    if (fullPath is null) continue;
                    var definedIn = item.Xml?.ContainingProject?.FullPath ?? project.FullPath;
                    projectRefusals.Add($"refused: {Display(repo, definedIn)} {item.ItemType} {fullPath}");
                }
                foreach (var refusal in projectRefusals) refusals.TryAdd(refusal, 0);

                // A multi-targeting outer evaluation hides items conditioned on one framework.
                var frameworks = project.GetPropertyValue("TargetFramework").Length == 0
                    ? project.GetPropertyValue("TargetFrameworks")
                        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : [];
                // GetItems is the evaluated, surviving reference list: false Conditions and
                // removed references do not expand the solution build's project closure.
                var references = project.GetItems("ProjectReference")
                    .Select(item => (
                        Path: item.GetMetadataValue("FullPath"),
                        Globals: ReferenceGlobals(globals, item, memberConfiguration),
                        Explicit: HasExplicitReferenceGlobals(item)))
                    .ToArray();
                collection.UnloadProject(project);
                project = null;
                if (timings is not null)
                {
                    var finished = Stopwatch.GetTimestamp();
                    timings.WriteLine(FormattableString.Invariant(
                        $"project-timing: pass={pass} load_ms={Stopwatch.GetElapsedTime(started, loaded).TotalMilliseconds:F1} policy_ms={Stopwatch.GetElapsedTime(loaded, checkedInputs).TotalMilliseconds:F1} rows_ms={Stopwatch.GetElapsedTime(checkedInputs, finished).TotalMilliseconds:F1} path={Display(repo, projectPath)}"));
                }
                foreach (var framework in frameworks.Distinct(StringComparer.OrdinalIgnoreCase))
                    Evaluate(projectPath, new(globals, StringComparer.OrdinalIgnoreCase) { ["TargetFramework"] = framework });
                foreach (var reference in references)
                {
                    if (!string.IsNullOrEmpty(reference.Path))
                    {
                        var full = MsBuildFullPath(reference.Path);
                        if (!memberConfiguration.ContainsKey(full))
                        {
                            outsideSolution.TryAdd("outside-solution: " + Display(repo, full)
                                + " configuration=" + (reference.Globals.ContainsKey("Configuration") ? "kept" : "unset")
                                + " platform=" + (reference.Globals.ContainsKey("Platform") ? "kept" : "unset"), 0);
                        }
                        else if (reference.Explicit)
                        {
                            // The outside-solution line is absent for a member. This line is the
                            // configuration actually handed to that member, so a solution mapping
                            // can be told from explicit metadata. Absent when the reference sets none.
                            explicitMemberConfiguration.TryAdd("member-configuration: " + Display(repo, full)
                                + " configuration=" + (reference.Globals.TryGetValue("Configuration", out var assignedConfiguration) ? assignedConfiguration : "unset")
                                + " platform=" + (reference.Globals.TryGetValue("Platform", out var assignedPlatform) ? assignedPlatform : "unset"), 0);
                        }
                    }

                    Evaluate(reference.Path, reference.Globals);
                }
            }
            finally
            {
                if (project is not null) collection.UnloadProject(project);
            }
        }

        if (evaluations.IsEmpty)
            return Program.Fail($"{solution} names no MSBuild project");

        // Keep established item/import/glob diagnostics stable when those checks already deny.
        // The recording verdict remains independently decisive for otherwise-approved graphs.
        if (refusals.IsEmpty)
            foreach (var refusal in fileSystem.Refusals) refusals.TryAdd(refusal, 0);

        foreach (var line in outsideSolution.Keys.Order(StringComparer.Ordinal))
            output.WriteLine(line);
        foreach (var line in explicitMemberConfiguration.Keys.Order(StringComparer.Ordinal))
            output.WriteLine(line);
        foreach (var path in inputs.TrackedProjects.Where(path => !evaluatedProjects.ContainsKey(path)).Order(StringComparer.Ordinal))
            output.WriteLine($"not-built: {Display(repo, path)}");

        if (!refusals.IsEmpty)
        {
            foreach (var refusal in refusals.Keys.Order(StringComparer.Ordinal))
                output.WriteLine(refusal);
            return Program.Refused;
        }

        return Program.Approved;
    }

    // Solution entries and ProjectReference metadata keep '\' on every OS. Path.GetFullPath leaves
    // that character intact when the host separator is '/', so the same project would miss the map.
    private static string MsBuildFullPath(string path)
    {
        if (Path.DirectorySeparatorChar == '/')
            path = path.Replace('\\', '/');
        return Path.GetFullPath(path);
    }

    private static Dictionary<string, string> ReferenceGlobals(Dictionary<string, string> globals, ProjectItem reference,
        Dictionary<string, (string? Configuration, string? Platform)> memberConfiguration)
    {
        var result = new Dictionary<string, string>(globals, StringComparer.OrdinalIgnoreCase);
        // Let the referenced project choose its own frameworks; an explicit SetTargetFramework
        // below selects the requested one. Otherwise Evaluate visits all its inner evaluations.
        result.Remove("TargetFramework");
        // The MSBuild task applies Properties, then the item's AdditionalProperties, then
        // RemoveProperties. Properties carries Set*, whose Configuration and Platform
        // AssignProjectConfiguration has already overwritten with the solution mapping for an
        // in-solution reference; AdditionalProperties overrides that mapping. Every other
        // reference has both added to GlobalPropertiesToRemove
        // (ShouldUnsetParentConfigurationAndPlatform), and the item's own
        // GlobalPropertiesToRemove follows, so explicit metadata does not restore them.
        foreach (var metadata in new[] { "SetConfiguration", "SetPlatform", "SetTargetFramework" })
            ApplyAssignments(result, reference, metadata);

        var fullPath = reference.GetMetadataValue("FullPath");
        var member = false;
        if (!string.IsNullOrEmpty(fullPath) && memberConfiguration.TryGetValue(MsBuildFullPath(fullPath), out var mapped))
        {
            member = true;
            if (mapped.Configuration is null) result.Remove("Configuration");
            else result["Configuration"] = mapped.Configuration;
            if (mapped.Platform is null) result.Remove("Platform");
            else result["Platform"] = mapped.Platform;
        }

        ApplyAssignments(result, reference, "AdditionalProperties");
        if (!member)
        {
            result.Remove("Configuration");
            result.Remove("Platform");
        }

        foreach (var name in Project.GetMetadataValueEscaped(reference, "GlobalPropertiesToRemove")
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            result.Remove(ProjectCollection.Unescape(name));
        return result;
    }

    private static void ApplyAssignments(Dictionary<string, string> result, ProjectItem reference, string metadata)
    {
        foreach (var assignment in Project.GetMetadataValueEscaped(reference, metadata)
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = assignment.IndexOf('=');
            if (equals <= 0)
                throw new InvalidOperationException($"{reference.EvaluatedInclude}: invalid {metadata} assignment");
            result[ProjectCollection.Unescape(assignment[..equals].Trim())] =
                ProjectCollection.Unescape(assignment[(equals + 1)..].Trim());
        }
    }

    private static bool HasExplicitReferenceGlobals(ProjectItem reference)
    {
        foreach (var metadata in new[] { "SetConfiguration", "SetPlatform", "SetTargetFramework", "AdditionalProperties", "GlobalPropertiesToRemove" })
        {
            if (Project.GetMetadataValueEscaped(reference, metadata).Trim().Length > 0)
                return true;
        }

        return false;
    }

    /// <summary>
    /// The skippable path (D-3) the item reads, otherwise null. MSBuild reports a lexical FullPath, but the
    /// build opens the path through any links in it, so the lexical path, its real path and the real path
    /// of the include as written (where <c>link/..</c> leaves the link target) are all checked; a link
    /// match is shown under <paramref name="repo"/>.
    /// </summary>
    internal static string? SkippablePath(string repo, string realRepo, string fullPath, string rawPath, Func<string, string> real)
    {
        if (string.IsNullOrEmpty(fullPath)) return null;
        // MSBuild treats '\' as a separator on every OS; so does this rule (default-deny).
        if (Path.DirectorySeparatorChar == '/')
        {
            fullPath = fullPath.Replace('\\', '/');
            rawPath = rawPath.Replace('\\', '/');
        }
        var normalised = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        return Skippable(repo, normalised, repo)
               ?? Skippable(realRepo, real(normalised), repo)
               ?? (rawPath == normalised ? null : Skippable(realRepo, real(rawPath), repo));
    }

    private static string? Skippable(string root, string path, string display)
    {
        var readme = Path.Combine(root, "README.md");
        var docs = Path.Combine(root, "docs") + Path.DirectorySeparatorChar;
        var skippable = string.Equals(path, readme, StringComparison.OrdinalIgnoreCase)
                        || (path.StartsWith(docs, StringComparison.OrdinalIgnoreCase)
                            && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase));
        return skippable ? Path.Join(display, path[root.Length..]) : null;
    }

    private const int MaxLinks = 40;

    /// <summary>
    /// realpath: walks an absolute path from its root and replaces every existing symbolic link or
    /// junction by its target before the next component, so <c>..</c> after a link leaves the target.
    /// Missing components are kept as written; one that cannot be read throws. Windows folds <c>..</c> lexically before the file system
    /// sees it, so there this only over-approximates (another candidate, never fewer refusals).
    /// </summary>
    internal static string RealPath(string path) => RealPath(path, ReadLinkTarget);

    internal static string RealPath(string path, Func<string, string?> linkTarget)
    {
        var combined = Path.Combine(Environment.CurrentDirectory, path);
        var root = Path.GetPathRoot(combined)!;
        return Walk(Path.GetFullPath(root), Components(combined[root.Length..]), linkTarget);
    }

    internal static string? ReadLinkTarget(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                ? new FileInfo(path).LinkTarget
                : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static string Walk(string current, IEnumerable<string> components, Func<string, string?> linkTarget)
    {
        var pending = new List<string>(components);
        var links = 0;
        for (var i = 0; i < pending.Count; i++)
        {
            var component = pending[i];
            if (component is "" or ".") continue;
            if (component == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var next = Path.Combine(current, component);
            var target = linkTarget(next);
            if (target is null)
            {
                current = next;
                continue;
            }

            if (++links > MaxLinks)
                throw new IOException($"{next}: more than {MaxLinks} links");
            // The target replaces the link and is walked itself: it may hold links or '..'.
            var resolved = Path.Combine(current, target);
            var root = Path.GetPathRoot(resolved)!;
            pending.RemoveRange(0, i + 1);
            pending.InsertRange(0, Components(resolved[root.Length..]));
            current = Path.GetFullPath(root);
            i = -1;
        }

        return Path.TrimEndingDirectorySeparator(current);
    }

    private static string[] Components(string relative) => relative.Split(['/', '\\']);

    private static string Display(string repo, string path)
    {
        var relative = Path.GetRelativePath(repo, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? path
            : relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>Any error MSBuild logs while evaluating is a failed evaluation (D-8), never an approval.</summary>
    private sealed class ErrorLogger : ILogger
    {
        private readonly List<string> _errors = [];

        public LoggerVerbosity Verbosity { get; set; } = LoggerVerbosity.Quiet;
        public string? Parameters { get; set; }

        public void Initialize(IEventSource eventSource) =>
            eventSource.ErrorRaised += (_, e) => { lock (_errors) _errors.Add($"{e.File}({e.LineNumber}): {e.Code} {e.Message}"); };

        public void Shutdown() { }

        public void ThrowIfAny(string projectPath)
        {
            lock (_errors)
            {
                if (_errors.Count > 0)
                    throw new InvalidOperationException($"{projectPath}: {string.Join("; ", _errors)}");
            }
        }
    }
}
