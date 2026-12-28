#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;

namespace Antiphon.Nightly;

/// <summary>Read-only RC class inventory and platform placement.</summary>
public static class ReleasePlacementReport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed record Cost(int Nodes, double Seconds, string Basis, double? MergeWallSeconds);
    private sealed record CostFile(Dictionary<string, Cost> Classes);
    private sealed record RunChunk(string Id, string? Chunk);
    private sealed record RunSummary(string Sha, string Platform, string CoverageScope, bool Succeeded,
        bool CoverageComplete, bool TestsPassed, string PolicyHash, RunChunk[] Suites);
    private sealed record ProjectSources(string[] Paths, string[] References);
    private sealed record Discovered(string Name, PlacementMethod[] Methods, string[] CaseIds);
    private sealed record Totals(int Classes, int Cases, int ReleaseCases, int SourceOnlyClasses,
        int ClassesWithKnownMinutes, double KnownMinutes, int PricedClasses, double PricedMinutes);
    private sealed record SuiteSummary(string Suite, string Inventory, Totals Total, Dictionary<string, Totals> Platforms,
        Totals NeedsLinuxProof);

    public static void Write(string root, string? discoveryDirectory, string? linuxRun, bool json, TextWriter output)
    {
        var commit = TestSelectionGit.Run(root, ["rev-parse", "HEAD"]).Stdout.Trim();
        if (TestSelectionGit.Run(root, ["diff", "--name-only", "HEAD", "--"]).Stdout.Length != 0)
            throw new NightlyRefusal("release placement requires a clean tracked checkout");
        var tracked = TestSelectionGit.Run(root, ["ls-files", "-z"]).Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var policy = NightlyPolicy.Read(root, "").Object;
        var profile = NightlyPolicy.Profile(policy, "rc");
        var exclusions = profile.Exclusions.ToLookup(row => row.Suite, StringComparer.OrdinalIgnoreCase);
        var index = ImpactedDerivedIndex.Parse(File.ReadAllText(Path.Combine(root, "tests", "derived-impact-index.json")));
        var productEdges = index.Edges.Where(pair => IsProductSource(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var (path, cap) in index.Capped)
        {
            if (IsProductSource(path) && cap.OwedClasses is { Count: > 0 })
                productEdges.TryAdd(path, cap.OwedClasses.ToList());
        }

        var sources = tracked.Where(path => IsTestSource(path) || productEdges.ContainsKey(path))
            .ToDictionary(path => path, path => File.ReadAllText(Path.Combine(root, path)), StringComparer.Ordinal);
        var projects = Projects(root, tracked, sources.Keys.Where(IsTestSource).ToArray());
        var owners = projects.SelectMany(pair => pair.Value.Paths.Select(path => (path, pair.Key)))
            .ToLookup(pair => pair.path, pair => pair.Key, StringComparer.Ordinal);
        var dependencies = projects.Keys.ToDictionary(project => project, project => Dependencies(project, projects), StringComparer.Ordinal);
        bool CanReference(string caller, string helper) =>
            owners[caller].Any(project => owners[helper].Any(dependencies[project].Contains));
        var scanned = ReleasePlacementSources.Scan(sources, productEdges, CanReference);
        var byFile = scanned.SelectMany(type => type.Paths.Select(path => (path, type.Class)))
            .ToLookup(pair => pair.path, pair => pair.Class, StringComparer.Ordinal);
        var costPath = Path.Combine(root, "scripts", "lib", "nightly-class-costs.json");
        var costs = Read<CostFile>(costPath).Classes;
        RunSummary? run = null;
        if (linuxRun != null)
        {
            run = Read<RunSummary>(Path.Combine(linuxRun, "summary.json"));
            if (run.Platform != "linux" || run.CoverageScope != "Full" || !run.Succeeded ||
                !run.CoverageComplete || !run.TestsPassed || run.PolicyHash != policy.ComputedHash)
                throw new NightlyRefusal("Linux evidence requires a complete green full run with the current policy");
            if (discoveryDirectory == null && run.Sha == commit)
                discoveryDirectory = linuxRun;
        }

        var rows = new List<PlacementRow>();
        var summaries = new List<SuiteSummary>();
        var chunks = (run?.Suites ?? []).Where(chunk => chunk.Chunk != null)
            .ToLookup(chunk => chunk.Id, chunk => chunk.Chunk!, StringComparer.Ordinal);
        foreach (var suite in policy.Suites.Values.OrderBy(suite => suite.Id, StringComparer.Ordinal))
        {
            var discovered = Discovery(discoveryDirectory, suite, root);
            var linuxDiscovery = linuxRun == discoveryDirectory ? discovered : Discovery(linuxRun, suite);
            var green = linuxRun == null || linuxDiscovery.Count == 0 ? [] : LinuxGreen(linuxRun, suite, chunks[suite.Id], linuxDiscovery);
            var greenNames = green.ToHashSet(StringComparer.Ordinal);
            var suiteRows = new List<PlacementRow>();
            if (!string.IsNullOrWhiteSpace(suite.Project))
            {
                var paths = projects[suite.Project].Paths;
                var sourceClasses = paths.SelectMany(path => byFile[path]).Distinct().ToDictionary(type => type.Name, StringComparer.Ordinal);
                var inRelease = profile.RequiredSuites.Contains(suite.Id, StringComparer.OrdinalIgnoreCase);
                var policyRows = exclusions[suite.Id].ToArray();
                foreach (var name in sourceClasses.Keys.Union(discovered.Keys).OrderBy(name => name, StringComparer.Ordinal))
                {
                    sourceClasses.TryGetValue(name, out var source);
                    discovered.TryGetValue(name, out var compiled);
                    var methods = compiled?.Methods ?? source!.Methods;
                    if (compiled != null && source != null)
                    {
                        var sourceMethods = source.Methods.ToLookup(method => method.Name, StringComparer.Ordinal);
                        methods = methods.Select(method => method with
                        {
                            LinuxOnly = method.LinuxOnly || sourceMethods[method.Name].Any(marker => marker.LinuxOnly),
                            WindowsOnly = method.WindowsOnly || sourceMethods[method.Name].Any(marker => marker.WindowsOnly),
                        }).ToArray();
                        var discoveredNames = methods.Select(method => method.Name).ToHashSet(StringComparer.Ordinal);
                        var missing = source.Methods.Where(method => !discoveredNames.Contains(method.Name)).ToArray();
                        if (missing.Length != 0)
                        {
                            methods = methods.Concat(missing).ToArray();
                            compiled = null;
                        }
                    }

                    var linuxPassed = compiled != null && greenNames.Contains(name)
                        && compiled.CaseIds.SequenceEqual(linuxDiscovery[name].CaseIds, StringComparer.Ordinal);
                    var count = methods.Sum(method => method.Cases);
                    costs.TryGetValue(name, out var cost);
                    var known = cost?.Nodes == count ? cost.MergeWallSeconds
                        ?? (cost.Basis is "measured" or "trx" ? cost.Seconds : (double?)null) : null;
                    var type = new PlacementClass(name, methods, source?.WindowsSignal, HasSource: source != null);
                    suiteRows.Add(ReleaseTestPlacement.Place(suite.Id, type, policyRows, inRelease,
                        compiled != null, linuxPassed, known / 60, cost?.Seconds / 60));
                }
            }

            rows.AddRange(suiteRows);
            summaries.Add(new SuiteSummary(suite.Id,
                string.IsNullOrWhiteSpace(suite.Assembly) ? "no managed class inventory"
                    : discovered.Count == 0 ? "source" : "compiled discovery with source fallback",
                Sum(suiteRows), suiteRows.GroupBy(row => row.Platform).ToDictionary(group => group.Key, group => Sum(group)),
                Sum(suiteRows.Where(row => row.NeedsLinuxProof))));
        }

        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new { sourceHead = commit, linuxEvidenceSha = run?.Sha, classes = rows, suites = summaries }, Json));
            return;
        }

        output.WriteLine($"RC class placement for {commit}. Linux evidence: {run?.Sha ?? "none"}.");
        foreach (var row in rows)
        {
            var countBy = row.Compiled ? "compiled cases" : "source cases";
            var signal = row.WindowsSignal ?? "none";
            output.WriteLine(FormattableString.Invariant(
                $"{row.Suite} {row.Class} {row.Platform} {row.Cases} {countBy} | {row.Reason} | Windows signal: {signal}"));
        }
        foreach (var suite in summaries)
        {
            output.WriteLine($"{suite.Suite} ({suite.Inventory}) {Format(suite.Total)}");
            foreach (var (platform, sum) in suite.Platforms.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                output.WriteLine($"  {platform} {Format(sum)}");
            if (suite.NeedsLinuxProof.Classes != 0)
                output.WriteLine($"  awaiting Linux proof {Format(suite.NeedsLinuxProof)}");
        }
    }

    private static Totals Sum(IEnumerable<PlacementRow> rows)
    {
        var values = rows.ToArray();
        return new Totals(values.Length, values.Sum(row => row.Cases), values.Sum(row => row.ReleaseCases),
            values.Count(row => !row.Compiled), values.Count(row => row.KnownMinutes != null), values.Sum(row => row.KnownMinutes ?? 0),
            values.Count(row => row.PricedMinutes != null), values.Sum(row => row.PricedMinutes ?? 0));
    }

    private static string Format(Totals sum) => FormattableString.Invariant(
        $"{sum.Classes} classes, {sum.Cases} cases ({sum.ReleaseCases} RC), {sum.KnownMinutes:F2} known minutes across {sum.ClassesWithKnownMinutes} timed classes");

    private static Dictionary<string, Discovered> Discovery(string? directory, PolicySuite suite, string? root = null)
    {
        if (directory == null || string.IsNullOrWhiteSpace(suite.Assembly))
            return new(StringComparer.Ordinal);
        var path = Path.Combine(directory, suite.Id + "-profile.discovery.json");
        if (!File.Exists(path))
            return new(StringComparer.Ordinal);
        var document = NightlyDiagnosticLog.ReadDiscovery(path);
        var markers = root == null || string.IsNullOrWhiteSpace(suite.Project)
            ? null : LocalMarkers(root, suite, PsValue.Str(PsValue.Prop(document, "AssemblyHash")));
        var nodes = PsValue.AsArray(PsValue.Prop(document, "Nodes"));
        return nodes.GroupBy(node => NightlyClassNames.Bare(PsValue.Str(PsValue.Prop(node, "ClassName"))), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Discovered(group.Key,
                group.GroupBy(node => PsValue.Str(PsValue.Prop(node, "Method")), StringComparer.Ordinal)
                    .Select(method =>
                    {
                        var identity = group.Key + "." + method.Key;
                        return new PlacementMethod(method.Key, method.Count(), markers?.LinuxOnly.Contains(identity) == true,
                            markers?.WindowsOnly.Contains(identity) == true);
                    }).ToArray(),
                group.Select(node => PsValue.Str(PsValue.Prop(node, "Uid"))).OrderBy(uid => uid, StringComparer.Ordinal).ToArray()),
                StringComparer.Ordinal);
    }

    private static LinuxTestsMarkers? LocalMarkers(string root, PolicySuite suite, string discoveryHash)
    {
        var project = Path.Combine(root, suite.Project);
        foreach (var configuration in new[] { "Debug", "Release" })
        {
            var assembly = Path.Combine(Path.GetDirectoryName(project)!, "bin", configuration, "net9.0", suite.Assembly + ".dll");
            if (File.Exists(assembly) && NightlyDiagnosticLog.AssemblyHash(assembly) == discoveryHash)
                return LinuxTestsMarkers.Read(assembly);
        }
        return null;
    }

    private static string[] LinuxGreen(string linuxRun, PolicySuite suite, IEnumerable<string> chunks, Dictionary<string, Discovered> discovery)
    {
        var results = chunks.Select(chunk =>
        {
            var name = suite.Id + "-" + chunk + ".trx";
            if (Path.GetFileName(name) != name)
                throw new NightlyRefusal("invalid Linux run chunk name");
            var path = Path.Combine(linuxRun, name);
            return File.Exists(path) ? NightlyTrx.ReadIdentities(path) : [];
        }).SelectMany(rows => rows).ToLookup(row => NightlyClassNames.Bare(row.ClassName), StringComparer.Ordinal);
        return discovery.Values.Where(type =>
        {
            var observed = results[type.Name].ToArray();
            var methods = observed.GroupBy(row => row.MethodName, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            return observed.Length == type.CaseIds.Length
                && observed.Select(row => row.TestId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == observed.Length
                && observed.All(row => row.Outcome == "Passed")
                && type.Methods.All(method => methods.GetValueOrDefault(method.Name) == method.Cases);
        }).Select(type => type.Name).ToArray();
    }

    private static Dictionary<string, ProjectSources> Projects(string root, IEnumerable<string> tracked, string[] sources)
    {
        var byDirectory = sources.ToLookup(path => path.Split('/', 3)[1], StringComparer.Ordinal);
        var projects = new Dictionary<string, ProjectSources>(StringComparer.Ordinal);
        foreach (var project in tracked.Where(path => path.StartsWith("tests/", StringComparison.Ordinal)
            && path.EndsWith(".csproj", StringComparison.Ordinal) && path.Count(c => c == '/') == 2))
        {
            var file = Path.Combine(root, project);
            var directory = Path.GetDirectoryName(file)!;
            var document = XDocument.Load(file);
            var members = byDirectory[project.Split('/')[1]].ToHashSet(StringComparer.Ordinal);
            foreach (var include in Includes(document.Descendants("Compile")))
            {
                var relative = Relative(root, directory, include);
                if (relative.Contains('*'))
                {
                    var glob = ImpactedGlob.Regex(relative);
                    members.UnionWith(sources.Where(path => glob.IsMatch(path)));
                }
                else
                {
                    members.Add(relative);
                }
            }

            var references = Includes(document.Descendants("ProjectReference").Where(element =>
                (string?)element.Attribute("ReferenceOutputAssembly") != "false" &&
                (string?)element.Element("ReferenceOutputAssembly") != "false"))
                .Select(include => Relative(root, directory, include)).ToArray();
            projects.Add(project, new ProjectSources(members.ToArray(), references));
        }
        return projects;
    }

    private static IEnumerable<string> Includes(IEnumerable<XElement> elements) => elements
        .Select(element => (string?)element.Attribute("Include")).OfType<string>().Where(path => !path.Contains('$'));

    private static string Relative(string root, string directory, string path) =>
        Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(directory, path.Replace('\\', '/')))).Replace('\\', '/');

    private static HashSet<string> Dependencies(string project, Dictionary<string, ProjectSources> projects)
    {
        var found = new HashSet<string>(StringComparer.Ordinal) { project };
        var queue = new Queue<string>(projects[project].References);
        while (queue.TryDequeue(out var dependency))
            if (projects.TryGetValue(dependency, out var input) && found.Add(dependency))
                foreach (var reference in input.References)
                    queue.Enqueue(reference);
        return found;
    }

    private static bool IsTestSource(string path) => path.StartsWith("tests/", StringComparison.Ordinal)
        && path.EndsWith(".cs", StringComparison.Ordinal) && path.Count(c => c == '/') >= 2;

    private static bool IsProductSource(string path) => !path.StartsWith("tests/", StringComparison.Ordinal)
        && Path.GetExtension(path) is ".cs" or ".ps1" or ".psm1" or ".sh" or ".cmd" or ".bat";

    private static T Read<T>(string path) where T : class => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json)
        ?? throw new NightlyRefusal("empty report input " + path);
}
