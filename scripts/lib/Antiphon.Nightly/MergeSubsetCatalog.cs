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
    public static class MergeSubsetCatalog
    {
        public const int WindowsLogicalProcessors = 8;

        public static Dictionary<string, MergeSubsetPlan.ClassInfo> Load(string repo, IEnumerable<MergeSubsetPlan.RequestRow> rows, string costPath)
        {
            var costs = ReadCosts(string.IsNullOrEmpty(costPath)
                ? Path.Combine(repo, "scripts", "lib", "nightly-class-costs.json") : costPath);
            var policy = NightlyPolicy.Read(repo, null).Object;
            var onWindows = NightlyPolicy.ProfileExclusions(policy, "rc", null, "windows");
            var onLinux = NightlyPolicy.ProfileExclusions(policy, "rc", null, "linux");
            // An explicit platform is an OS mark. A row with no platform is a profile skip: a whole class
            // stays off both plans, and a method on a class that is already one OS stays on that OS.
            var linuxOnly = Marks(onWindows.Where(row => row.Platform == "windows"));
            var windowsOnly = Marks(onLinux.Where(row => row.Platform == "linux"));
            var profileSkip = Marks(onWindows.Where(row => row.Platform == null));
            var files = IndexFiles(Path.Combine(repo, "tests"));
            var lanes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var limits = new Dictionary<string, int>(StringComparer.Ordinal);
            var result = new Dictionary<string, MergeSubsetPlan.ClassInfo>(StringComparer.Ordinal);
            if (rows == null) return result;
            foreach (var row in rows)
            {
                foreach (var name in MergeSubsetPlan.ClassNames(row.Filter))
                {
                    if (result.ContainsKey(name)) continue;
                    result[name] = ReadClass(repo, row.Project, name, files, costs, linuxOnly, windowsOnly, profileSkip, lanes, limits);
                }
            }
            return result;
        }

        private static MergeSubsetPlan.ClassInfo ReadClass(string repo, string project, string name,
            Dictionary<string, List<string>> files, CostTable costs, Dictionary<string, Mark> linuxOnly,
            Dictionary<string, Mark> windowsOnly, Dictionary<string, Mark> profileSkip,
            Dictionary<string, int> lanes, Dictionary<string, int> limits)
        {
            var info = new MergeSubsetPlan.ClassInfo { Name = name, Lanes = ProjectLanes(repo, project, lanes) };
            var source = Source(repo, project, name, files);
            string full = name;
            if (source != null)
            {
                var tree = CSharpSyntaxTree.ParseText(source);
                var type = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
                    .FirstOrDefault(item => item.Identifier.Text == name);
                if (type != null)
                {
                    var space = type.FirstAncestorOrSelf<BaseNamespaceDeclarationSyntax>();
                    if (space != null) full = space.Name.ToString() + "." + name;
                    ApplyType(repo, info, type, limits);
                }
            }
            Apply(info, linuxOnly, windows: false);
            Apply(info, windowsOnly, windows: true);
            ApplyProfileSkip(info, profileSkip);
            if (costs.TryGet(full, name, out var nodes, out var seconds))
            {
                info.Nodes = nodes;
                info.Seconds = seconds;
            }
            return info;
        }

        private static void ApplyType(string repo, MergeSubsetPlan.ClassInfo info, ClassDeclarationSyntax type, Dictionary<string, int> limits)
        {
            var attributes = Attributes(type.AttributeLists);
            if (Named(attributes, "NotInParallel")) info.Lanes = 1;
            if (Named(attributes, "NativeLinuxOnly")) info.LinuxOnly = true;
            if (Named(attributes, "WindowsOnly")) info.WindowsOnly = true;
            var limiter = attributes.FirstOrDefault(item => AttrName(item) == "ParallelLimiter");
            if (limiter != null) info.Lanes = Math.Min(info.Lanes, Limit(repo, limiter, limits));
            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            {
                var marks = Attributes(method.AttributeLists);
                if (!Named(marks, "Test")) continue;
                var arguments = marks.Count(item => AttrName(item) == "Arguments");
                var entry = new MergeSubsetPlan.MethodInfo { Name = method.Identifier.Text, Cases = Math.Max(1, arguments) };
                if (Named(marks, "NotInParallel")) entry.Lanes = 1;
                if (Named(marks, "NativeLinuxOnly")) entry.LinuxOnly = true;
                if (Named(marks, "WindowsOnly")) entry.WindowsOnly = true;
                var methodLimiter = marks.FirstOrDefault(item => AttrName(item) == "ParallelLimiter");
                if (methodLimiter != null) entry.Lanes = Limit(repo, methodLimiter, limits);
                info.Methods.Add(entry);
            }
        }

        private static void ApplyProfileSkip(MergeSubsetPlan.ClassInfo info, Dictionary<string, Mark> marks)
        {
            if (!marks.TryGetValue(info.Name, out var mark)) return;
            if (mark.Whole)
            {
                info.LinuxOnly = true;
                info.WindowsOnly = true;
                return;
            }
            foreach (var method in info.Methods)
            {
                if (!mark.Methods.Contains(method.Name)) continue;
                if (info.LinuxOnly && !info.WindowsOnly) continue;
                if (info.WindowsOnly && !info.LinuxOnly) continue;
                method.LinuxOnly = true;
                method.WindowsOnly = true;
            }
        }

        private static void Apply(MergeSubsetPlan.ClassInfo info, Dictionary<string, Mark> marks, bool windows)
        {
            if (!marks.TryGetValue(info.Name, out var mark)) return;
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

        private static string Source(string repo, string project, string name, Dictionary<string, List<string>> files)
        {
            if (!files.TryGetValue(name, out var paths)) return null;
            var projectPath = string.IsNullOrEmpty(project) ? "" : Path.GetFullPath(Path.Combine(repo, project.Replace('/', Path.DirectorySeparatorChar)));
            var ordered = paths.OrderBy(path => path.StartsWith(projectPath, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(path => path, StringComparer.Ordinal);
            foreach (var path in ordered)
            {
                var text = File.ReadAllText(path);
                if (text.Contains("class " + name, StringComparison.Ordinal) || text.Contains("record " + name, StringComparison.Ordinal))
                    return text;
            }
            return File.ReadAllText(paths[0]);
        }

        private static Dictionary<string, List<string>> IndexFiles(string tests)
        {
            var files = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (!Directory.Exists(tests)) return files;
            foreach (var path in Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!files.TryGetValue(name, out var list)) files[name] = list = new List<string>();
                list.Add(path);
            }
            return files;
        }

        private static Dictionary<string, Mark> Marks(IEnumerable<ExclusionRow> rows)
        {
            var marks = new Dictionary<string, Mark>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                var name = row.Class ?? "";
                var dot = name.LastIndexOf('.');
                if (dot >= 0) name = name.Substring(dot + 1);
                if (!marks.TryGetValue(name, out var mark)) marks[name] = mark = new Mark();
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
            return dot < 0 ? text : text.Substring(dot + 1);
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
