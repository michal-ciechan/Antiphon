// Reads the class facts the merge-subset plan prices: cost-file seconds and nodes, source order of
// [Test] methods, the lanes the class really gets, and Linux-only or Windows-only marks.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Nightly
{
    public sealed class MergeSubsetCatalog
    {
        public const int WindowsLogicalProcessors = 8;

        internal MergeSubsetPlan.RequestRow[] Portable { get; }
        internal MergeSubsetPlan.RequestRow[] Windows { get; }
        internal Dictionary<(string Project, string Name), MergeSubsetPlan.ClassInfo> Classes { get; } = new();

        public static int Select(ImpactedClassesOptions options, NightlyHost host, string costPath, out MergeSubsetCatalog catalog)
        {
            MergeSubsetCatalog result = null;
            var code = ImpactedClasses.Run(options, host, (selector, portable, windows) =>
                result = new MergeSubsetCatalog(selector, portable, windows, costPath));
            catalog = result;
            return code;
        }

        public MergeSubsetPlan.PlanResult Plan(string platform) =>
            MergeSubsetPlan.Plan(platform == "windows" ? Windows : Portable, Classes, platform);

        private MergeSubsetCatalog(ImpactedClassesRun selector, List<ImpactedRow> portable, List<ImpactedRow> windows, string costPath)
        {
            static MergeSubsetPlan.RequestRow Request(ImpactedRow row) =>
                new() { Id = row.Id, Project = row.Project, Filter = row.Filter };
            Portable = portable.Select(Request).ToArray();
            Windows = portable.Concat(windows).Where(row => row.WindowsFilter != "")
                .Select(row => Request(row with { Filter = row.WindowsFilter ?? row.Filter })).ToArray();
            var repo = selector.Repo;
            var costs = ReadCosts(string.IsNullOrEmpty(costPath)
                ? Path.Combine(repo, "scripts", "lib", "nightly-class-costs.json") : costPath);
            var policy = selector.Policy;
            // Apply platform exclusions here. Apply Explicit from source even when
            // the selector requested the whole class.
            var linuxOnly = Marks(policy, "windows");
            var windowsOnly = Marks(policy, "linux");
            var lanes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var limits = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var row in Windows)
            foreach (var name in MergeSubsetPlan.ClassNames(row.Filter))
            {
                var key = (row.Project, name);
                if (Classes.ContainsKey(key)) continue;
                var info = new MergeSubsetPlan.ClassInfo { Name = name, Lanes = ProjectLanes(repo, row.Project, lanes) };
                string full = name;
                foreach (var source in selector.ClassSources(row.Project, name))
                {
                    var root = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
                    foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t.Identifier.ValueText == name))
                    {
                        var space = type.FirstAncestorOrSelf<BaseNamespaceDeclarationSyntax>();
                        if (space != null) full = space.Name + "." + name;
                        ApplyType(repo, info, type, limits);
                    }
                }
                if (info.Methods.Count == 0)
                    throw new NightlyRefusal($"{row.Id} {row.Project}: no test methods for {name}");
                Apply(info, linuxOnly.GetValueOrDefault(key), windows: false);
                Apply(info, windowsOnly.GetValueOrDefault(key), windows: true);
                if (costs.TryGet(full, name, out var nodes, out var seconds))
                {
                    info.Nodes = nodes;
                    info.Seconds = seconds;
                }
                Classes.Add(key, info);
            }
        }

        private static void ApplyType(string repo, MergeSubsetPlan.ClassInfo info, TypeDeclarationSyntax type, Dictionary<string, int> limits)
        {
            var attributes = Attributes(type.AttributeLists);
            if (Named(attributes, "NotInParallel")) info.Lanes = 1;
            if (Named(attributes, "Explicit")) info.Explicit = true;
            if (Named(attributes, "NativeLinuxOnly")) info.LinuxOnly = true;
            if (Named(attributes, "WindowsOnly")) info.WindowsOnly = true;
            var limiter = attributes.FirstOrDefault(item => AttrName(item) == "ParallelLimiter");
            if (limiter != null) info.Lanes = Math.Min(info.Lanes, Limit(repo, limiter, limits));
            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            {
                var marks = Attributes(method.AttributeLists);
                if (!Named(marks, "Test")) continue;
                var arguments = marks.Count(item => AttrName(item) == "Arguments");
                var entry = new MergeSubsetPlan.MethodInfo { Name = method.Identifier.ValueText, Cases = Math.Max(1, arguments) };
                if (Named(marks, "Explicit")) entry.Explicit = true;
                if (Named(marks, "NotInParallel")) entry.Lanes = 1;
                if (Named(marks, "NativeLinuxOnly")) entry.LinuxOnly = true;
                if (Named(marks, "WindowsOnly")) entry.WindowsOnly = true;
                var methodLimiter = marks.FirstOrDefault(item => AttrName(item) == "ParallelLimiter");
                if (methodLimiter != null) entry.Lanes = Limit(repo, methodLimiter, limits);
                info.Methods.Add(entry);
            }
        }

        private static void Apply(MergeSubsetPlan.ClassInfo info, Mark mark, bool windows)
        {
            if (mark == null) return;
            if (mark.Whole)
            {
                if (windows) info.WindowsOnly = true;
                else info.LinuxOnly = true;
                return;
            }
            foreach (var method in info.Methods)
            {
                if (!mark.Methods.Contains(method.Name)) continue;
                if (windows) method.WindowsOnly = true;
                else method.LinuxOnly = true;
            }
        }

        private static int ProjectLanes(string repo, string project, Dictionary<string, int> cache)
        {
            var key = project ?? "";
            if (cache.TryGetValue(key, out var lanes)) return lanes;
            var path = string.IsNullOrEmpty(project) ? "" : Path.Combine(repo, project.Replace('/', Path.DirectorySeparatorChar), "AssemblyHooks.cs");
            var text = !string.IsNullOrEmpty(path) && File.Exists(path) ? File.ReadAllText(path) : "";
            var scaled = Regex.Match(text, @"MaximumParallelTests\s*\?\?=\s*Math\.Max\(\s*(\d+)\s*,\s*Environment\.ProcessorCount\s*\*\s*(\d+)\s*\)");
            if (scaled.Success)
            {
                lanes = Math.Max(int.Parse(scaled.Groups[1].Value, CultureInfo.InvariantCulture),
                    WindowsLogicalProcessors * int.Parse(scaled.Groups[2].Value, CultureInfo.InvariantCulture));
            }
            else
            {
                var set = Regex.Match(text, @"MaximumParallelTests\s*(?:\?\?=|=)\s*(\d+)");
                lanes = set.Success ? int.Parse(set.Groups[1].Value, CultureInfo.InvariantCulture) : WindowsLogicalProcessors * 4;
            }
            cache[key] = lanes;
            return lanes;
        }

        private static int Limit(string repo, AttributeSyntax attribute, Dictionary<string, int> cache)
        {
            var type = "ProcessSpawnLimit";
            if (attribute.Name is GenericNameSyntax generic && generic.TypeArgumentList.Arguments.Count == 1)
            {
                var text = generic.TypeArgumentList.Arguments[0].ToString();
                var dot = text.LastIndexOf('.');
                type = dot < 0 ? text : text.Substring(dot + 1);
            }
            if (cache.TryGetValue(type, out var known)) return known;
            var limit = 1;
            var path = Path.Combine(repo, "tests");
            if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path, type + ".cs", SearchOption.AllDirectories))
                {
                    var match = Regex.Match(File.ReadAllText(file), @"int\s+Limit\s*(?:=>|=)\s*(\d+)");
                    if (!match.Success) continue;
                    limit = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    break;
                }
            }
            cache[type] = limit;
            return limit;
        }

        private static Dictionary<(string, string), Mark> Marks(ExecutionPolicy policy, string platform)
        {
            var marks = new Dictionary<(string, string), Mark>();
            foreach (var row in NightlyPolicy.ProfileExclusions(policy, "rc", null, platform))
            {
                if (row.Platform != platform) continue;
                var project = RcImpactSelection.ProjectDirectory(policy.Suites[row.Suite].Project);
                var key = (project, RcImpactSelection.SimpleName(row.Class));
                if (!marks.TryGetValue(key, out var mark)) marks[key] = mark = new Mark();
                if (row.Methods == null || row.Methods.Length == 0) mark.Whole = true;
                else foreach (var method in row.Methods) mark.Methods.Add(method);
            }
            return marks;
        }

        private static List<AttributeSyntax> Attributes(SyntaxList<AttributeListSyntax> lists) =>
            lists.SelectMany(list => list.Attributes).ToList();

        private static bool Named(IEnumerable<AttributeSyntax> attributes, string name) =>
            attributes.Any(item => AttrName(item) == name);

        private static string AttrName(AttributeSyntax attribute)
        {
            var text = attribute.Name.ToString();
            var generic = text.IndexOf('<');
            if (generic >= 0) text = text.Substring(0, generic);
            var dot = text.LastIndexOf('.');
            return (dot < 0 ? text : text.Substring(dot + 1)).Replace("Attribute", "");
        }

        private sealed class Mark
        {
            public bool Whole;
            public HashSet<string> Methods = new HashSet<string>(StringComparer.Ordinal);
        }

        private sealed class CostTable
        {
            private readonly Dictionary<string, (int Nodes, double Seconds)> _full = new Dictionary<string, (int, double)>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, (int Nodes, double Seconds)> _short = new Dictionary<string, (int, double)>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public void Add(string name, int nodes, double seconds)
            {
                _full[name] = (nodes, seconds);
                var dot = name.LastIndexOf('.');
                var shortName = dot < 0 ? name : name.Substring(dot + 1);
                if (!_short.TryAdd(shortName, (nodes, seconds))) _ambiguous.Add(shortName);
            }

            public bool TryGet(string full, string shortName, out int nodes, out double seconds)
            {
                if (_full.TryGetValue(full, out var row) || _full.TryGetValue(shortName, out row)
                    || (!_ambiguous.Contains(shortName) && _short.TryGetValue(shortName, out row)))
                {
                    nodes = row.Nodes;
                    seconds = row.Seconds;
                    return true;
                }
                nodes = 0;
                seconds = 0;
                return false;
            }
        }

        private static CostTable ReadCosts(string path)
        {
            var table = new CostTable();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return table;
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("classes", out var classes) || classes.ValueKind != JsonValueKind.Object) return table;
            foreach (var row in classes.EnumerateObject())
            {
                if (!row.Value.TryGetProperty("nodes", out var nodes) || !row.Value.TryGetProperty("seconds", out var seconds)) continue;
                if (nodes.ValueKind != JsonValueKind.Number || seconds.ValueKind != JsonValueKind.Number) continue;
                var count = nodes.GetInt32();
                var duration = seconds.GetDouble();
                // seconds is the nightly launch bound (per case, times nodes). An observed-bound row
                // can also carry the complete-class wall the merge plan should price.
                if (row.Value.TryGetProperty("basis", out var basis) && basis.ValueKind == JsonValueKind.String
                    && basis.GetString() == "observed-bound"
                    && row.Value.TryGetProperty("mergeWallSeconds", out var wall) && wall.ValueKind == JsonValueKind.Number
                    && wall.GetDouble() > 0)
                    duration = wall.GetDouble();
                if (count < 1 || !(duration > 0)) continue;
                table.Add(row.Name, count, duration);
            }
            return table;
        }
    }
}
