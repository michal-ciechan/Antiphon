using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

/// <summary>One package a project resolved, with the ranges it declares on its own dependencies (GitHub #222).</summary>
public sealed record ResolvedPackage(
    string Id,
    string Version,
    bool Direct,
    string? Requested,
    IReadOnlyList<PackageDependency> Dependencies,
    string? UncoveredAsset);

/// <summary>A range one package declares on another, as the lock file or nuspec group recorded it.</summary>
public sealed record PackageDependency(string Id, string Range);

/// <summary>The resolved graph of one project (one target framework, when the ecosystem has them).</summary>
public sealed record ProjectGraph(
    string ProjectPath,
    string Ecosystem,
    string? TargetFramework,
    string Source,
    IReadOnlyList<ResolvedPackage> Packages,
    bool IgnoreCase = false);

/// <summary>Base and head graphs for one project. <see cref="Problem"/> is set when the resolved graph could not be read.</summary>
public sealed record ProjectSide(string ProjectPath, string Ecosystem, ProjectGraph? Base, ProjectGraph? Head, string? Problem);

/// <summary>The pack section and the packs-step summary line. Both are empty when the pull request changes no dependency manifest.</summary>
public sealed record DependencyGraphReport(string Section, string Notes)
{
    public static DependencyGraphReport Empty { get; } = new("", "");
}

/// <summary>What a sandboxed restore is asked to produce. <see cref="PackageSource"/> is a local feed or a configured URL.</summary>
public sealed record DependencyRestoreRequest(
    string ProjectPath,
    string ProjectText,
    IReadOnlyDictionary<string, string> CompanionFiles,
    string? PackageSource,
    bool AllowRemoteFeeds,
    string? NuGetConfigText);

/// <summary>The restore's <c>project.assets.json</c>, or why it produced none. It never throws for a restore failure.</summary>
public sealed record DependencyRestoreResult(string? AssetsJson, string? Failure)
{
    /// <summary>
    /// GitHub #246: no restore can work for this change (no .NET SDK on the host, or none that matches the repository's
    /// <c>global.json</c>). The graph names <see cref="Failure"/> once, asks for no further restores, and spends none of its cap.
    /// </summary>
    public bool Unavailable { get; init; }
}

/// <summary>Reads a resolved graph for one side of a project. Tests supply a fake; production uses <see cref="NuGetSandboxRestore"/>.</summary>
public interface IDependencyGraphRestore
{
    Task<DependencyRestoreResult> RestoreAsync(DependencyRestoreRequest request, CancellationToken ct);
}

/// <summary>
/// GitHub #222: a reviewer pack is a git checkout, so <c>obj/project.assets.json</c> is absent, and a reviewer that only reads
/// the diff has to remember what each bumped package depends on. This reads the lock file when the repository has one and
/// otherwise restores the project in a sandbox, then writes the per-project resolved diff (major jumps, every shared
/// dependency's declared ranges, diamond splits and target-framework gaps) for the pack and the verifier.
/// npm, pip and Go use the same diff when their lock or module file is in the tree. A manifest the cut cannot restore is
/// named in the section instead of being fetched from a live feed.
/// </summary>
public static class ReviewDependencyGraph
{
    /// <summary>The most projects one pull request resolves. The rest are named.</summary>
    public const int MaxProjects = 8;

    /// <summary>The most sandboxed restores (base and head each count) one pull request runs.</summary>
    public const int MaxRestores = 4;

    private const int MaxSectionChars = 24_000;

    /// <summary>
    /// The report for <paramref name="files"/>, empty when none of them is a dependency manifest or the host cannot read
    /// file text. Restore failures are recorded on the section; they do not throw.
    /// </summary>
    public static async Task<DependencyGraphReport> CollectAsync(ICodeHost host, CodeHostTarget target, CodeHostRange range,
        IReadOnlyList<CodeHostChangedFile> files, IDependencyGraphRestore? restore, CancellationToken ct)
    {
        if (!host.Capabilities.CanReadFiles)
            return DependencyGraphReport.Empty;
        var manifests = files.Select(f => f.Path.Replace('\\', '/')).Where(IsManifest).Distinct(StringComparer.Ordinal).ToList();
        if (manifests.Count == 0)
            return DependencyGraphReport.Empty;

        var projects = Group(manifests);
        var sides = new List<ProjectSide>();
        var restores = 0;
        string? unavailable = null;
        foreach (var project in projects.Take(MaxProjects))
        {
            var head = await LoadSideAsync(host, target, range.HeadSha, project, restore, restores, ct);
            restores = head.Restores;
            if (head.Unavailable is { } headReason)
                (unavailable, restore) = (headReason, null);
            var baseGraph = await LoadSideAsync(host, target, range.BaseSha, project, restore, restores, ct);
            restores = baseGraph.Restores;
            if (baseGraph.Unavailable is { } baseReason)
                (unavailable, restore) = (baseReason, null);
            var problem = head.Problem ?? baseGraph.Problem;
            if (head.Graphs.Count == 0 && baseGraph.Graphs.Count == 0)
            {
                sides.Add(new(project.Key, project.Ecosystem, null, null, problem ?? "no resolved graph"));
                continue;
            }

            var tfms = head.Graphs.Select(g => g.TargetFramework ?? "").Concat(baseGraph.Graphs.Select(g => g.TargetFramework ?? ""))
                .Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();
            foreach (var tfm in tfms)
            {
                sides.Add(new(project.Key, project.Ecosystem,
                    baseGraph.Graphs.FirstOrDefault(g => (g.TargetFramework ?? "") == tfm),
                    head.Graphs.FirstOrDefault(g => (g.TargetFramework ?? "") == tfm),
                    problem));
            }
        }

        if (projects.Count > MaxProjects)
        {
            sides.Add(new(projects[MaxProjects].Key, projects[MaxProjects].Ecosystem, null, null,
                $"{projects.Count - MaxProjects} more projects were not resolved (cap of {MaxProjects})"));
        }

        return Render(sides, unavailable);
    }

    /// <summary>
    /// The pack section for graphs already in hand (tests, and <see cref="CollectAsync"/>). <paramref name="restoreUnavailable"/> is
    /// stated once at the top (GitHub #246) instead of on every project that has no lock file.
    /// </summary>
    public static DependencyGraphReport Render(IReadOnlyList<ProjectSide> sides, string? restoreUnavailable = null)
    {
        if (sides.Count == 0 || sides.All(s => s.Base is null && s.Head is null && s.Problem is null))
            return DependencyGraphReport.Empty;
        var text = new StringBuilder();
        text.AppendLine().AppendLine("## Dependency graph");
        text.AppendLine("Resolved package versions for the changed projects, from the lock file or a sandboxed restore against the configured feed.");
        text.AppendLine("A diamond split is two packages whose lower bounds need different major versions of the same dependency; the resolver can pick one and stay silent.");
        text.AppendLine("Do not pass a split because the code calls only part of the old package: the assemblies load at start-up.");
        if (restoreUnavailable is not null)
            text.Append("Restore unavailable: ").Append(restoreUnavailable)
                .AppendLine(". A .NET project without a lock file shows its declared versions only, so its shared-dependency ranges and framework coverage are not known.");
        var jumps = 0;
        var splits = 0;
        var gaps = 0;
        var unresolved = 0;
        foreach (var side in sides)
        {
            text.AppendLine().Append("### ").Append(side.ProjectPath);
            var tfm = side.Head?.TargetFramework ?? side.Base?.TargetFramework;
            text.Append(" (").Append(side.Ecosystem);
            if (!string.IsNullOrEmpty(tfm))
                text.Append(", ").Append(tfm);
            text.AppendLine(")");
            if (side.Problem is { } problem)
            {
                unresolved++;
                text.Append("Resolved graph: ").AppendLine(problem);
            }

            var source = side.Head?.Source ?? side.Base?.Source;
            if (source is not null)
                text.Append("Source: ").AppendLine(source);
            if (side.Head is null && side.Base is null)
                continue;

            var head = side.Head?.Packages ?? [];
            var before = side.Base?.Packages ?? [];
            var comparer = side.Head?.IgnoreCase == true || side.Base?.IgnoreCase == true
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
            var ids = head.Select(p => p.Id).Concat(before.Select(p => p.Id)).Distinct(comparer).OrderBy(id => id, comparer).ToList();
            var headById = head.GroupBy(p => p.Id, comparer).ToDictionary(g => g.Key, g => g.First(), comparer);
            var baseById = before.GroupBy(p => p.Id, comparer).ToDictionary(g => g.Key, g => g.First(), comparer);

            var major = new List<string>();
            var changes = new List<string>();
            foreach (var id in ids)
            {
                headById.TryGetValue(id, out var after);
                baseById.TryGetValue(id, out var prior);
                if (after is null)
                {
                    changes.Add($"- {id} {prior!.Version} removed");
                    continue;
                }

                if (prior is null)
                {
                    changes.Add($"- {id} {after.Version} added");
                    continue;
                }

                if (string.Equals(prior.Version, after.Version, StringComparison.Ordinal))
                    continue;
                var jump = LowerMajor(prior.Version) is { } from && LowerMajor(after.Version) is { } to && from != to;
                changes.Add($"- {id} {prior.Version} -> {after.Version}{(jump ? " (major)" : "")}");
                if (jump)
                    major.Add($"- {id} {prior.Version} -> {after.Version}");
            }

            jumps += major.Count;
            text.AppendLine(major.Count == 0 ? "Major-version jumps: none" : "Major-version jumps:");
            foreach (var line in major)
                text.AppendLine(line);
            text.AppendLine(changes.Count == 0 ? "Resolved version diff: none" : "Resolved version diff:");
            foreach (var line in changes.Take(80))
                text.AppendLine(line);
            if (changes.Count > 80)
                text.Append("- ... ").Append(changes.Count - 80).AppendLine(" more version changes");

            var parents = new Dictionary<string, List<(string Parent, string Range)>>(comparer);
            void AddParent(string dependency, string parent, string range)
            {
                if (!parents.TryGetValue(dependency, out var list))
                    parents[dependency] = list = [];
                if (list.Any(p => comparer.Equals(p.Parent, parent) && p.Range == range))
                    return;
                list.Add((parent, range));
            }

            foreach (var package in head)
            {
                if (package.Direct && package.Requested is { Length: > 0 } requested)
                    AddParent(package.Id, "(project)", requested);
                foreach (var dependency in package.Dependencies)
                    AddParent(dependency.Id, package.Id + " " + package.Version, dependency.Range);
            }

            var shared = parents.Where(p => p.Value.Count >= 2).OrderBy(p => p.Key, comparer).ToList();
            text.AppendLine(shared.Count == 0 ? "Shared dependencies: none" : "Shared dependencies:");
            foreach (var (id, declared) in shared)
            {
                var resolved = headById.TryGetValue(id, out var package) ? package.Version : "unresolved";
                text.Append("- ").Append(id).Append(" resolved ").AppendLine(resolved);
                foreach (var (parent, range) in declared.OrderBy(d => d.Parent, StringComparer.Ordinal))
                    text.Append("  - ").Append(parent).Append(": ").AppendLine(range);
                var majors = declared.Select(d => LowerMajor(d.Range)).OfType<int>().Distinct().OrderBy(m => m).ToList();
                if (majors.Count >= 2)
                {
                    splits++;
                    text.Append("  - DIAMOND SPLIT: lower bounds need major ").Append(string.Join(" and major ", majors)).AppendLine(".");
                }
            }

            var uncovered = head.Where(p => p.UncoveredAsset is not null).OrderBy(p => p.Id, comparer).ToList();
            gaps += uncovered.Count;
            if (uncovered.Count == 0)
                text.AppendLine(side.Head?.Source?.Contains("assets", StringComparison.OrdinalIgnoreCase) == true
                    || side.Head?.Source?.Contains("restore", StringComparison.OrdinalIgnoreCase) == true
                    ? "Target framework coverage: every restored package has an asset for this framework."
                    : "Target framework coverage: not known from this source (a lock file has no asset list).");
            else
            {
                text.AppendLine("Target framework coverage:");
                foreach (var package in uncovered)
                    text.Append("- ").Append(package.Id).Append(' ').Append(package.Version).Append(" does not cover ")
                        .Append(tfm ?? "the target framework").Append(" (").Append(package.UncoveredAsset).AppendLine(")");
            }

            var direct = head.Where(p => p.Direct).OrderBy(p => p.Id, comparer).ToList();
            text.AppendLine(direct.Count == 0 ? "Dependency groups: none" : "Dependency groups (every direct package, bumped and unbumped):");
            foreach (var package in direct.Take(60))
            {
                var mark = !baseById.TryGetValue(package.Id, out var prior) ? "added"
                    : string.Equals(prior.Version, package.Version, StringComparison.Ordinal) ? "unchanged" : "bumped";
                text.Append("- ").Append(package.Id).Append(' ').Append(package.Version).Append(" [").Append(mark).AppendLine("]");
                if (package.Dependencies.Count == 0)
                    text.AppendLine("  - (no dependencies in the graph)");
                foreach (var dependency in package.Dependencies.OrderBy(d => d.Id, comparer))
                    text.Append("  - ").Append(dependency.Id).Append(' ').AppendLine(dependency.Range);
            }

            if (direct.Count > 60)
                text.Append("- ... ").Append(direct.Count - 60).AppendLine(" more direct packages");
        }

        if (text.Length > MaxSectionChars)
        {
            text.Length = MaxSectionChars;
            text.AppendLine().AppendLine("[truncated]");
        }

        var resolvedProjects = sides.Select(s => s.ProjectPath).Distinct(StringComparer.Ordinal).Count();
        var notes = new StringBuilder().Append("\nDependency graph: ").Append(resolvedProjects)
            .Append(resolvedProjects == 1 ? " project" : " projects");
        notes.Append(", ").Append(jumps).Append(jumps == 1 ? " major jump" : " major jumps");
        notes.Append(", ").Append(splits).Append(splits == 1 ? " diamond split" : " diamond splits");
        notes.Append(", ").Append(gaps).Append(gaps == 1 ? " target-framework gap" : " target-framework gaps");
        if (unresolved > 0)
            notes.Append(", ").Append(unresolved).Append(" not fully resolved");
        if (restoreUnavailable is not null)
            notes.Append(", restore unavailable (").Append(restoreUnavailable.Split(" (")[0]).Append(')');
        return new(text.ToString(), notes.ToString());
    }

    /// <summary>The first version's major, or null when <paramref name="range"/> has no lower bound.</summary>
    public static int? LowerMajor(string? range)
    {
        if (string.IsNullOrWhiteSpace(range))
            return null;
        var text = range.Trim();
        if (text is "*" or "x" or "X" or "latest")
            return null;
        if (text.StartsWith("workspace:", StringComparison.Ordinal) || text.StartsWith("file:", StringComparison.Ordinal)
            || text.StartsWith("git+", StringComparison.Ordinal) || text.StartsWith("git:", StringComparison.Ordinal)
            || text.StartsWith("http://", StringComparison.Ordinal) || text.StartsWith("https://", StringComparison.Ordinal))
            return null;
        if (text.StartsWith('[') || text.StartsWith('('))
        {
            var body = text.TrimStart('[', '(');
            var comma = body.IndexOf(',');
            var lower = (comma >= 0 ? body[..comma] : body.TrimEnd(']', ')')).Trim();
            return lower.Length == 0 ? null : MajorOf(lower);
        }

        return MajorOf(text.TrimStart('^', '~', '=', '>', '<', 'v', 'V', ' '));
    }

    /// <summary>NuGet <c>packages.lock.json</c>, one graph per target framework.</summary>
    public static IReadOnlyList<ProjectGraph> ParseNuGetLock(string json, string projectPath)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("dependencies", out var frameworks))
            return [];
        var graphs = new List<ProjectGraph>();
        foreach (var framework in frameworks.EnumerateObject())
        {
            var packages = new List<ResolvedPackage>();
            foreach (var package in framework.Value.EnumerateObject())
            {
                var resolved = package.Value.TryGetProperty("resolved", out var version) ? version.GetString() : null;
                if (string.IsNullOrEmpty(resolved))
                    continue;
                var type = package.Value.TryGetProperty("type", out var kind) ? kind.GetString() : null;
                var requested = package.Value.TryGetProperty("requested", out var request) ? request.GetString() : null;
                packages.Add(new(package.Name, resolved, type is "Direct", requested, ReadDependencies(package.Value), null));
            }

            graphs.Add(new(projectPath, "nuget", framework.Name, "packages.lock.json", packages, IgnoreCase: true));
        }

        return graphs;
    }

    /// <summary>A restore's <c>project.assets.json</c>, one graph per target framework. Compile assets that are only <c>_._</c> do not cover it.</summary>
    public static IReadOnlyList<ProjectGraph> ParseAssets(string json, string projectPath)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var targets = root.TryGetProperty("targets", out var targetElement) ? targetElement : default;
        var libraries = root.TryGetProperty("libraries", out var libraryElement) ? libraryElement : default;
        var frameworks = root.TryGetProperty("project", out var project) && project.TryGetProperty("frameworks", out var frameworkElement)
            ? frameworkElement
            : default;
        if (targets.ValueKind != JsonValueKind.Object)
            return [];

        var names = frameworks.ValueKind == JsonValueKind.Object
            ? frameworks.EnumerateObject().Select(f => f.Name).ToList()
            : targets.EnumerateObject().Select(t => ShortTfm(t.Name)).Distinct(StringComparer.Ordinal).ToList();
        var graphs = new List<ProjectGraph>();
        foreach (var name in names)
        {
            var target = targets.EnumerateObject().FirstOrDefault(t => t.Name == name || ShortTfm(t.Name) == name);
            if (target.Value.ValueKind != JsonValueKind.Object)
                continue;
            JsonElement direct = default;
            if (frameworks.ValueKind == JsonValueKind.Object)
            {
                foreach (var framework in frameworks.EnumerateObject())
                {
                    if (framework.Name == name && framework.Value.TryGetProperty("dependencies", out var dependencies))
                        direct = dependencies;
                }
            }

            var packages = new List<ResolvedPackage>();
            foreach (var entry in target.Value.EnumerateObject())
            {
                var slash = entry.Name.LastIndexOf('/');
                if (slash <= 0)
                    continue;
                var id = entry.Name[..slash];
                var version = entry.Name[(slash + 1)..];
                var requested = direct.ValueKind == JsonValueKind.Object && direct.TryGetProperty(id, out var spec)
                    && spec.TryGetProperty("version", out var requestedVersion) ? requestedVersion.GetString() : null;
                string? uncovered = null;
                if (entry.Value.TryGetProperty("compile", out var compile) && compile.ValueKind == JsonValueKind.Object)
                {
                    var assets = compile.EnumerateObject().Select(a => a.Name).ToList();
                    if (assets.Count > 0 && assets.All(a => a == "_._" || a.EndsWith("/_._", StringComparison.Ordinal)))
                        uncovered = assets[0];
                }

                if (libraries.ValueKind == JsonValueKind.Object && libraries.TryGetProperty(entry.Name, out var library)
                    && library.TryGetProperty("files", out var files))
                {
                    var newest = NewestLib(files);
                    if (uncovered is null && newest is not null && DesktopOnly(files) && ModernNet(name))
                        uncovered = "lib/" + newest;
                    if (uncovered is not null && newest is not null)
                        uncovered += "; newest packaged lib is " + newest;
                }

                packages.Add(new(id, version, requested is not null, requested, ReadDependencies(entry.Value), uncovered));
            }

            graphs.Add(new(projectPath, "nuget", name, "project.assets.json (sandboxed restore)", packages, IgnoreCase: true));
        }

        return graphs;
    }

    /// <summary>npm <c>package-lock.json</c> (the <c>packages</c> map, or the v1 <c>dependencies</c> tree).</summary>
    public static ProjectGraph ParsePackageLock(string json, string projectPath)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var packages = new List<ResolvedPackage>();
        var direct = new HashSet<string>(StringComparer.Ordinal);
        if (root.TryGetProperty("packages", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            if (map.TryGetProperty("", out var rootPackage))
            {
                AddNames(rootPackage, "dependencies");
                AddNames(rootPackage, "devDependencies");
            }

            foreach (var entry in map.EnumerateObject())
            {
                if (entry.Name.Length == 0)
                    continue;
                var name = PackageName(entry.Name);
                var version = entry.Value.TryGetProperty("version", out var versionElement) ? versionElement.GetString() : null;
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(version))
                    continue;
                packages.Add(new(name, version, direct.Contains(name), null, ReadDependencies(entry.Value), null));
            }
        }
        else if (root.TryGetProperty("dependencies", out var tree))
        {
            WalkNpmV1(tree, directNames: null);
        }

        return new(projectPath, "npm", null, "package-lock.json", Dedupe(packages), IgnoreCase: false);

        void AddNames(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object)
                return;
            foreach (var item in value.EnumerateObject())
                direct.Add(item.Name);
        }

        void WalkNpmV1(JsonElement element, HashSet<string>? directNames)
        {
            foreach (var entry in element.EnumerateObject())
            {
                var version = entry.Value.TryGetProperty("version", out var versionElement) ? versionElement.GetString() : null;
                if (!string.IsNullOrEmpty(version))
                {
                    var deps = entry.Value.TryGetProperty("requires", out _)
                        ? ReadDependencies(entry.Value, "requires")
                        : ReadDependencies(entry.Value);
                    packages.Add(new(entry.Name, version, directNames is null, null, deps, null));
                }

                if (entry.Value.TryGetProperty("dependencies", out var nested))
                    WalkNpmV1(nested, []);
            }
        }
    }

    /// <summary>Declared ranges from <c>package.json</c>. These are not resolved versions.</summary>
    public static ProjectGraph ParsePackageJson(string json, string projectPath)
    {
        using var doc = JsonDocument.Parse(json);
        var packages = new List<ResolvedPackage>();
        Add("dependencies");
        Add("devDependencies");
        Add("optionalDependencies");
        return new(projectPath, "npm", null, "package.json (declared ranges; no lock file, so nothing was resolved)", packages, IgnoreCase: false);

        void Add(string property)
        {
            if (!doc.RootElement.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object)
                return;
            foreach (var entry in value.EnumerateObject())
            {
                var range = entry.Value.GetString() ?? "";
                packages.Add(new(entry.Name, range, true, range, [], null));
            }
        }
    }

    /// <summary>poetry.lock, read line by line (name, version, <c>[package.dependencies]</c>).</summary>
    public static ProjectGraph ParsePoetryLock(string text, string projectPath)
    {
        var packages = new List<ResolvedPackage>();
        string? name = null;
        string? version = null;
        var deps = new List<PackageDependency>();
        var inDeps = false;
        void Flush()
        {
            if (name is { Length: > 0 } && version is { Length: > 0 })
                packages.Add(new(name, version, false, null, deps.ToList(), null));
            name = null;
            version = null;
            deps = [];
            inDeps = false;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("[[package]]", StringComparison.Ordinal))
            {
                Flush();
                continue;
            }

            if (line.StartsWith("[package.dependencies]", StringComparison.Ordinal))
            {
                inDeps = true;
                continue;
            }

            if (line.StartsWith('['))
            {
                inDeps = false;
                continue;
            }

            var quoted = Quoted(line);
            if (line.StartsWith("name", StringComparison.Ordinal) && quoted is not null)
                name = quoted;
            else if (line.StartsWith("version", StringComparison.Ordinal) && quoted is not null && !inDeps)
                version = quoted;
            else if (inDeps && line.Contains('=', StringComparison.Ordinal))
            {
                var key = line.Split('=', 2)[0].Trim().Trim('"');
                if (key.Length > 0 && key != "python" && quoted is not null)
                    deps.Add(new(key, quoted));
            }
        }

        Flush();
        // A package nobody depends on is treated as direct, so its group is still listed. The root project is not in the lock.
        var depended = packages.SelectMany(p => p.Dependencies).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var marked = packages.Select(p => p with { Direct = !depended.Contains(p.Id) }).ToList();
        return new(projectPath, "pip", null, "poetry.lock", marked, IgnoreCase: false);
    }

    /// <summary>Pinned and ranged requirements. There is no transitive graph in the file.</summary>
    public static ProjectGraph ParseRequirements(string text, string projectPath)
    {
        var packages = new List<ResolvedPackage>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("-r ", StringComparison.Ordinal) || line.StartsWith('-'))
                continue;
            var extras = line.IndexOf('[', StringComparison.Ordinal);
            var nameEnd = extras > 0 ? extras : IndexOfAny(line, '=', '>', '<', '!', '~', ' ');
            if (nameEnd <= 0)
                continue;
            var name = line[..nameEnd].Trim();
            var range = line[nameEnd..].Trim().TrimStart('[', ']');
            if (extras > 0 && range.StartsWith(']'))
                range = range[1..].Trim();
            var version = range.StartsWith("==", StringComparison.Ordinal) ? range[2..].Trim() : range;
            if (name.Length == 0 || version.Length == 0)
                continue;
            packages.Add(new(name, version, true, range, [], null));
        }

        return new(projectPath, "pip", null, "requirements.txt (declared pins; no lock file, so transitive ranges were not resolved)", packages, IgnoreCase: false);
    }

    /// <summary>Go module selected versions from <c>go.mod</c>. The file has no dependency groups; <c>go mod graph</c> is not run.</summary>
    public static ProjectGraph ParseGoMod(string text, string projectPath)
    {
        var packages = new List<ResolvedPackage>();
        var inBlock = false;
        foreach (var raw in text.Split('\n'))
        {
            var comment = raw.IndexOf("//", StringComparison.Ordinal);
            var code = (comment >= 0 ? raw[..comment] : raw).Trim();
            var indirect = comment >= 0 && raw.Contains("indirect", StringComparison.Ordinal);
            if (code.StartsWith("require (", StringComparison.Ordinal) || code == "require (")
            {
                inBlock = true;
                continue;
            }

            if (inBlock && code == ")")
            {
                inBlock = false;
                continue;
            }

            string? body = null;
            if (inBlock)
                body = code;
            else if (code.StartsWith("require ", StringComparison.Ordinal))
                body = code["require ".Length..].Trim();
            if (string.IsNullOrWhiteSpace(body))
                continue;
            var parts = body.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;
            packages.Add(new(parts[0], parts[1], !indirect, null, [], null));
        }

        return new(projectPath, "go", null, "go.mod (selected versions; dependency groups need go mod graph, which this cut does not run)", packages, IgnoreCase: false);
    }

    /// <summary>Declared <c>PackageReference</c> versions from a project file, used when no lock file restored.</summary>
    public static ProjectGraph ParseProjectReferences(string projectText, string? centralVersions, string projectPath)
    {
        var versions = ReadVersions(centralVersions);
        foreach (var (id, version) in ReadVersions(projectText))
            versions[id] = version;
        var packages = versions.Select(pair => new ResolvedPackage(pair.Key, pair.Value, true, pair.Value, [], null)).ToList();
        return new(projectPath, "nuget", ReadTargetFramework(projectText),
            "project file (declared versions; resolved graph unavailable)", packages, IgnoreCase: true);
    }

    private readonly record struct Loaded(List<ProjectGraph> Graphs, int Restores, string? Problem = null, string? Unavailable = null);

    private readonly record struct ManifestProject(string Key, string Ecosystem, string? ProjectFile, string? LockPath, string Kind);

    private static async Task<Loaded> LoadSideAsync(ICodeHost host, CodeHostTarget target, string sha, ManifestProject project,
        IDependencyGraphRestore? restore, int restores, CancellationToken ct)
    {
        try
        {
            return project.Kind switch
            {
                "nuget" => await LoadNugetAsync(host, target, sha, project, restore, restores, ct),
                "nuget-central" => await DeclaredCentralAsync(host, target, sha, project, restores, ct),
                "npm" => await LoadNpmAsync(host, target, sha, project, restores, ct),
                "pip" => await LoadPipAsync(host, target, sha, project, restores, ct),
                "go" => await LoadTextAsync(host, target, sha, project, "go.mod", ParseGoMod, restores, ct),
                "unsupported" => new(Graphs: [], restores),
                _ => new([], restores),
            };
        }
        catch (JsonException ex)
        {
            return new([ParseFailure(project, ex.Message)], restores, "the manifest did not parse: " + ex.Message);
        }
    }

    private static async Task<Loaded> LoadNugetAsync(ICodeHost host, CodeHostTarget target, string sha, ManifestProject project,
        IDependencyGraphRestore? restore, int restores, CancellationToken ct)
    {
        var directory = Dir(project.ProjectFile ?? project.LockPath ?? project.Key);
        var lockText = await TryRead(host, target, sha, project.LockPath ?? Join(directory, "packages.lock.json"), ct);
        if (lockText is not null)
            return new(ParseNuGetLock(lockText, project.Key).ToList(), restores);

        var projectText = project.ProjectFile is null ? null : await TryRead(host, target, sha, project.ProjectFile, ct);
        if (projectText is null)
            return new([], restores);
        var central = await FindUp(host, target, sha, directory, ["Directory.Packages.props"], ct);
        if (restore is null)
            return new([ParseProjectReferences(projectText, central.GetValueOrDefault("Directory.Packages.props"), project.Key)], restores);
        if (restores >= MaxRestores)
        {
            return new([ParseProjectReferences(projectText, central.GetValueOrDefault("Directory.Packages.props"), project.Key)], restores,
                $"restore cap of {MaxRestores} reached");
        }

        var companions = await FindUp(host, target, sha, directory,
            ["Directory.Packages.props", "Directory.Build.props", "Directory.Build.targets", "global.json"], ct);
        var nuget = await FindUp(host, target, sha, directory, ["nuget.config", "NuGet.Config"], ct);
        var result = await restore.RestoreAsync(new DependencyRestoreRequest(project.Key, projectText, companions, null, true,
            nuget.Values.FirstOrDefault()), ct);
        if (result.AssetsJson is { } assets)
            return new(ParseAssets(assets, project.Key).ToList(), restores + 1);
        var declared = ParseProjectReferences(projectText, central.GetValueOrDefault("Directory.Packages.props"), project.Key);
        if (result.Unavailable)
            return new([declared], restores, Unavailable: result.Failure ?? "no restore can run on this host");
        var failure = result.Failure ?? "no project.assets.json";
        return new([declared], restores + 1, "restore failed: " + failure);
    }

    private static async Task<Loaded> DeclaredCentralAsync(ICodeHost host, CodeHostTarget target, string sha, ManifestProject project, int restores, CancellationToken ct)
    {
        var text = await TryRead(host, target, sha, project.Key, ct);
        if (text is null)
            return new([], restores);
        var versions = ReadVersions(text);
        var packages = versions.Select(pair => new ResolvedPackage(pair.Key, pair.Value, true, pair.Value, [], null)).ToList();
        return new([new(project.Key, "nuget", null, "Directory.Packages.props (declared central versions; no project file in the diff to restore)", packages, true)], restores);
    }

    private static async Task<Loaded> LoadNpmAsync(ICodeHost host, CodeHostTarget target, string sha, ManifestProject project, int restores, CancellationToken ct)
    {
        var directory = Dir(project.Key);
        var lockText = await TryRead(host, target, sha, Join(directory, "package-lock.json"), ct)
            ?? await TryRead(host, target, sha, Join(directory, "npm-shrinkwrap.json"), ct);
        if (lockText is not null)
            return new([ParsePackageLock(lockText, project.Key)], restores);
        var json = await TryRead(host, target, sha, Join(directory, "package.json"), ct);
        if (json is null)
        {
            var missed = project.LockPath ?? project.Key;
            return new([], restores, Name(missed) + " changed; this cut reads package-lock.json (pnpm and yarn locks are not parsed)");
        }

        var unsupported = project.LockPath is { } extra ? " " + Name(extra) + " changed and was not parsed." : "";
        var graph = ParsePackageJson(json, project.Key);
        return new([graph with { Source = graph.Source + unsupported }], restores);
    }

    private static async Task<Loaded> LoadPipAsync(ICodeHost host, CodeHostTarget target, string sha, ManifestProject project, int restores, CancellationToken ct)
    {
        var directory = Dir(project.Key);
        var poetry = await TryRead(host, target, sha, Join(directory, "poetry.lock"), ct);
        if (poetry is not null)
            return new([ParsePoetryLock(poetry, project.Key)], restores);
        var requirements = await TryRead(host, target, sha, Join(directory, "requirements.txt"), ct);
        if (requirements is null)
        {
            foreach (var path in new[] { project.Key, project.LockPath })
            {
                if (path is not null && Name(path).StartsWith("requirements", StringComparison.OrdinalIgnoreCase) && Name(path).EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    requirements ??= await TryRead(host, target, sha, path, ct);
            }
        }

        if (requirements is not null)
            return new([ParseRequirements(requirements, project.Key)], restores);
        if (Name(project.Key) == "Pipfile.lock" || project.LockPath is not null)
            return new([], restores, "Pipfile.lock changed; this cut reads poetry.lock and requirements.txt");
        return new([], restores, "pyproject.toml changed; no poetry.lock or requirements.txt was found to resolve");
    }

    private static async Task<Loaded> LoadTextAsync(ICodeHost host, CodeHostTarget target, string sha, ManifestProject project,
        string fileName, Func<string, string, ProjectGraph> parse, int restores, CancellationToken ct)
    {
        var text = await TryRead(host, target, sha, Join(Dir(project.Key), fileName), ct)
            ?? (Name(project.Key) == fileName ? await TryRead(host, target, sha, project.Key, ct) : null);
        return text is null ? new([], restores) : new([parse(text, project.Key)], restores);
    }

    private static ProjectGraph ParseFailure(ManifestProject project, string message) =>
        new(project.Key, project.Ecosystem, null, "unreadable (" + message + ")", [], project.Ecosystem == "nuget");

    private static async Task<string?> TryRead(ICodeHost host, CodeHostTarget target, string sha, string? path, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        try
        {
            return await host.ReadFileAsync(target, sha, path, ct);
        }
        catch (CodeHostException)
        {
            return null;
        }
    }

    private static async Task<Dictionary<string, string>> FindUp(ICodeHost host, CodeHostTarget target, string sha, string directory,
        IReadOnlyList<string> names, CancellationToken ct)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dir = directory;
        for (var i = 0; i < 8; i++)
        {
            foreach (var name in names)
            {
                if (found.ContainsKey(name))
                    continue;
                var path = Join(dir, name);
                if (await TryRead(host, target, sha, path, ct) is { } text)
                    found[name] = text;
            }

            if (dir.Length == 0)
                break;
            var slash = dir.LastIndexOf('/');
            dir = slash < 0 ? "" : dir[..slash];
        }

        return found;
    }

    private static List<ManifestProject> Group(IReadOnlyList<string> paths)
    {
        var projects = new List<ManifestProject>();
        var nugetProjects = paths.Where(IsProjectFile).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var locks = paths.Where(p => Name(p).Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase)).ToList();
        var usedLocks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in nugetProjects)
        {
            var lockPath = locks.FirstOrDefault(l => Dir(l).Equals(Dir(project), StringComparison.OrdinalIgnoreCase));
            if (lockPath is not null)
                usedLocks.Add(lockPath);
            projects.Add(new(project, "nuget", project, lockPath, "nuget"));
        }

        foreach (var lockPath in locks.Where(l => !usedLocks.Contains(l)))
            projects.Add(new(lockPath, "nuget", null, lockPath, "nuget"));
        if (nugetProjects.Count == 0 && locks.Count == 0)
        {
            foreach (var props in paths.Where(p => Name(p).Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)))
                projects.Add(new(props, "nuget", null, null, "nuget-central"));
        }

        var npmDirs = paths.Where(p => Name(p) is "package.json" or "package-lock.json" or "npm-shrinkwrap.json" or "pnpm-lock.yaml" or "yarn.lock")
            .Select(Dir).Distinct(StringComparer.Ordinal).OrderBy(d => d, StringComparer.Ordinal);
        foreach (var dir in npmDirs)
        {
            var extra = paths.FirstOrDefault(p => Dir(p) == dir && Name(p) is "pnpm-lock.yaml" or "yarn.lock");
            projects.Add(new(Join(dir, "package.json"), "npm", Join(dir, "package.json"), extra, "npm"));
        }

        var pipDirs = paths.Where(p => Name(p) is "poetry.lock" or "pyproject.toml" or "Pipfile.lock"
                || (Name(p).StartsWith("requirements", StringComparison.OrdinalIgnoreCase) && Name(p).EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
            .Select(Dir).Distinct(StringComparer.Ordinal).OrderBy(d => d, StringComparer.Ordinal);
        foreach (var dir in pipDirs)
        {
            var file = paths.First(p => Dir(p) == dir && (Name(p) is "poetry.lock" or "pyproject.toml" or "Pipfile.lock"
                || (Name(p).StartsWith("requirements", StringComparison.OrdinalIgnoreCase) && Name(p).EndsWith(".txt", StringComparison.OrdinalIgnoreCase))));
            var extra = paths.FirstOrDefault(p => Dir(p) == dir && Name(p) == "Pipfile.lock");
            projects.Add(new(file, "pip", null, extra, "pip"));
        }

        foreach (var mod in paths.Where(p => Name(p) is "go.mod" or "go.sum").Select(p => Join(Dir(p), "go.mod")).Distinct(StringComparer.Ordinal))
            projects.Add(new(mod, "go", null, null, "go"));
        return projects;
    }

    private static bool IsManifest(string path)
    {
        var name = Name(path);
        return IsProjectFile(path) || name.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
            || name is "package.json" or "package-lock.json" or "npm-shrinkwrap.json" or "pnpm-lock.yaml" or "yarn.lock"
            || name is "poetry.lock" or "pyproject.toml" or "Pipfile.lock" or "go.mod" or "go.sum"
            || (name.StartsWith("requirements", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsProjectFile(string path)
    {
        var name = Name(path);
        return name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<PackageDependency> ReadDependencies(JsonElement element, string property = "dependencies")
    {
        if (!element.TryGetProperty(property, out var dependencies) || dependencies.ValueKind != JsonValueKind.Object)
            return [];
        var list = new List<PackageDependency>();
        foreach (var dependency in dependencies.EnumerateObject())
        {
            var range = dependency.Value.ValueKind == JsonValueKind.String ? dependency.Value.GetString() : null;
            if (!string.IsNullOrEmpty(range))
                list.Add(new(dependency.Name, range));
        }

        return list;
    }

    private static List<ResolvedPackage> Dedupe(List<ResolvedPackage> packages) =>
        packages.GroupBy(p => p.Id, StringComparer.Ordinal).Select(g => g.OrderBy(p => p.Version, StringComparer.Ordinal).First() with
        {
            Direct = g.Any(p => p.Direct),
            Dependencies = g.SelectMany(p => p.Dependencies).DistinctBy(d => d.Id).ToList(),
        }).ToList();

    private static Dictionary<string, string> ReadVersions(string? xml)
    {
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(xml))
            return versions;
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(xml,
            @"<(?:PackageReference|PackageVersion)\s+[^>]*Include\s*=\s*""(?<id>[^""]+)""[^>]*Version\s*=\s*""(?<version>[^""]+)""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1)))
            versions[match.Groups["id"].Value] = match.Groups["version"].Value;
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(xml,
            @"<(?:PackageReference|PackageVersion)\s+[^>]*Include\s*=\s*""(?<id>[^""]+)""[^>]*>\s*<Version>(?<version>[^<]+)</Version>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1)))
            versions[match.Groups["id"].Value] = match.Groups["version"].Value.Trim();
        return versions;
    }

    private static string? ReadTargetFramework(string xml)
    {
        var match = System.Text.RegularExpressions.Regex.Match(xml, @"<TargetFramework>(?<tfm>[^<]+)</TargetFramework>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        return match.Success ? match.Groups["tfm"].Value.Trim() : null;
    }

    private static string? Quoted(string line)
    {
        var start = line.IndexOf('"');
        if (start < 0 || start + 1 >= line.Length)
            return null;
        var end = line.IndexOf('"', start + 1);
        return end > start ? line[(start + 1)..end] : null;
    }

    private static string? NewestLib(JsonElement files) => LibTfms(files).OrderBy(t => t, StringComparer.Ordinal).LastOrDefault();

    /// <summary>True when every <c>lib/</c> folder is a .NET Framework moniker (<c>net48</c>, <c>net472</c>).</summary>
    private static bool DesktopOnly(JsonElement files)
    {
        var tfms = LibTfms(files);
        return tfms.Count > 0 && tfms.All(tfm => System.Text.RegularExpressions.Regex.IsMatch(tfm, @"^net\d{2,3}$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
    }

    /// <summary><c>net5.0</c> and later. Those projects do not load a package that only ships <c>net48</c>.</summary>
    private static bool ModernNet(string tfm)
    {
        var match = System.Text.RegularExpressions.Regex.Match(tfm, @"^net(\d+)\.",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return match.Success && int.TryParse(match.Groups[1].Value, out var major) && major >= 5;
    }

    private static List<string> LibTfms(JsonElement files)
    {
        var tfms = new List<string>();
        foreach (var file in files.EnumerateArray())
        {
            var parts = (file.GetString() ?? "").Split('/');
            if (parts.Length >= 3 && parts[0].Equals("lib", StringComparison.OrdinalIgnoreCase) && !tfms.Contains(parts[1], StringComparer.OrdinalIgnoreCase))
                tfms.Add(parts[1]);
        }

        return tfms;
    }

    private static string ShortTfm(string key)
    {
        const string versionMark = ",Version=v";
        var at = key.IndexOf(versionMark, StringComparison.Ordinal);
        if (at < 0)
            return key;
        var version = key[(at + versionMark.Length)..];
        if (key.Contains(".NETStandard", StringComparison.Ordinal))
            return "netstandard" + version;
        if (key.Contains(".NETFramework", StringComparison.Ordinal))
            return "net" + version.Replace(".", "", StringComparison.Ordinal);
        var major = MajorOf(version);
        return major is >= 5 ? "net" + version : "netcoreapp" + version;
    }

    private static int? MajorOf(string version)
    {
        var i = 0;
        while (i < version.Length && !char.IsDigit(version[i]))
            i++;
        var start = i;
        while (i < version.Length && char.IsDigit(version[i]))
            i++;
        return start == i ? null : int.TryParse(version[start..i], out var major) ? major : null;
    }

    /// <summary>The package id at the end of a package-lock path (<c>node_modules/@scope/name</c> stays scoped).</summary>
    private static string PackageName(string path)
    {
        var parts = path.Split('/');
        var last = -1;
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] == "node_modules")
                last = i;
        }

        if (last < 0 || last + 1 >= parts.Length)
            return path;
        if (parts[last + 1].StartsWith('@') && last + 2 < parts.Length)
            return parts[last + 1] + "/" + parts[last + 2];
        return parts[last + 1];
    }

    private static string Name(string path)
    {
        var slash = path.Replace('\\', '/').LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    private static string Dir(string path)
    {
        var normalized = path.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        return slash < 0 ? "" : normalized[..slash];
    }

    private static string Join(string dir, string name) => dir.Length == 0 ? name : dir + "/" + name;

    private static int IndexOfAny(string text, params char[] chars)
    {
        var index = text.IndexOfAny(chars);
        return index < 0 ? text.Length : index;
    }

    /// <summary>Package sources a nuget.config names, after <c>clear</c>. Used by the sandbox restore.</summary>
    internal static IReadOnlyList<string> NuGetSources(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return [];
        try
        {
            var doc = XDocument.Parse(xml);
            var sources = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "packageSources");
            if (sources is null)
                return [];
            var list = new List<string>();
            foreach (var element in sources.Elements())
            {
                if (element.Name.LocalName == "clear")
                    list.Clear();
                else if (element.Name.LocalName == "add" && element.Attribute("value")?.Value is { Length: > 0 } value)
                    list.Add(value);
            }

            return list;
        }
        catch (System.Xml.XmlException)
        {
            return [];
        }
    }
}
