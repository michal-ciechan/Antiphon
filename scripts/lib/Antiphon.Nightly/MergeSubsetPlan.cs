// The merge-subset checkpoint plan (CARD-2830). A generated row's minutes are the sum of its
// class-cost seconds divided by the lanes that class really gets. Above 30 minutes the row splits
// by whole methods from the start. A class with no cost is named. The limit is about twice the estimate.
// Linux-only rows stay out of a Windows plan, and Windows-only rows stay out of a Linux plan.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    public static class MergeSubsetPlan
    {
        public const int SplitAtMinutes = 30;
        public const int FixedMinutes = 8;
        public const int FixedTimeoutMinutes = 24;

        public sealed class RequestRow
        {
            public string Id;
            public string Project;
            public string Filter;
        }

        public sealed class MethodInfo
        {
            public string Name;
            public int Cases = 1;
            public bool Explicit;
            public bool LinuxOnly;
            public bool WindowsOnly;
            public int Lanes;
        }

        public sealed class ClassInfo
        {
            public string Name;
            public int Lanes = 1;
            public bool Explicit;
            public bool LinuxOnly;
            public bool WindowsOnly;
            public int Nodes;
            public double? Seconds;
            public List<MethodInfo> Methods = new List<MethodInfo>();
        }

        public sealed class PlannedRow
        {
            public string Id;
            public string Project;
            public string Filter;
            public int Min;
            public int EstimatedMinutes;
            public int TimeoutMinutes;
            public string Covers = "";
        }

        public sealed class PlanResult
        {
            public List<PlannedRow> Rows = new List<PlannedRow>();
            public List<string> Unpriced = new List<string>();
            public int Longest => Rows.Count == 0 ? 0 : Rows.Max(row => row.EstimatedMinutes);
            public int Sum => Rows.Sum(row => row.EstimatedMinutes);
        }

        public static PlanResult Fixed(IReadOnlyList<RequestRow> rows)
        {
            var result = new PlanResult();
            if (rows == null) return result;
            foreach (var row in rows)
            {
                result.Rows.Add(new PlannedRow
                {
                    Id = row.Id,
                    Project = row.Project,
                    Filter = row.Filter,
                    Min = 1,
                    EstimatedMinutes = FixedMinutes,
                    TimeoutMinutes = FixedTimeoutMinutes,
                });
            }
            return result;
        }

        public static int TimeoutFor(int estimatedMinutes) => Math.Max(15, 2 * estimatedMinutes);

        public static PlanResult Plan(IReadOnlyList<RequestRow> rows, IReadOnlyDictionary<(string Project, string Name), ClassInfo> classes, string platform)
        {
            var result = new PlanResult();
            if (rows == null) return result;
            var windows = string.Equals(platform, "windows", StringComparison.OrdinalIgnoreCase);
            foreach (var row in rows)
                Add(result, row, classes, windows);
            return result;
        }

        /// <summary>The class names a concrete filter mentions, in order. An unparsed filter contributes none.</summary>
        public static IReadOnlyList<string> ClassNames(string filter)
        {
            var parsed = Parse(filter);
            if (!parsed.Concrete) return Array.Empty<string>();
            return parsed.Slices.Select(slice => slice.Name).ToArray();
        }

        public static string Render(PlanResult plan)
        {
            var text = new StringBuilder();
            text.AppendLine("### Checkpoints");
            text.AppendLine();
            text.AppendLine("| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | TimeoutMinutes |");
            text.AppendLine("|---|---|---|---|---|---|---|---:|---:|---:|");
            foreach (var row in plan.Rows)
            {
                var filter = "`" + (row.Filter ?? "").Replace("|", "\\|") + "`";
                var build = (row.Project ?? "") + " -> bin-merge-" + ImpactedProjects.Slug(row.Project) + "/";
                var covers = (row.Covers ?? "").Replace("|", "/");
                text.Append("| ").Append(row.Id)
                    .Append(" | batch | ").Append(build)
                    .Append(" | merge-high-radius | ").Append(filter)
                    .Append(" | ").Append(covers)
                    .Append(" | 0 failed | ").Append(row.Min.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(row.EstimatedMinutes.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(row.TimeoutMinutes.ToString(CultureInfo.InvariantCulture))
                    .AppendLine(" |");
            }
            text.AppendLine();
            text.Append("rows=").Append(plan.Rows.Count.ToString(CultureInfo.InvariantCulture))
                .Append(" longest=").Append(plan.Longest.ToString(CultureInfo.InvariantCulture))
                .Append(" sum=").Append(plan.Sum.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
            foreach (var name in plan.Unpriced)
                text.Append("No class cost: ").AppendLine(name);
            return text.ToString();
        }

        private static void Add(PlanResult result, RequestRow row, IReadOnlyDictionary<(string Project, string Name), ClassInfo> classes, bool windows)
        {
            var parsed = Parse(row.Filter);
            if (!parsed.Concrete)
            {
                var minutes = UnresolvedMinutes(row);
                Note(result, row.Id);
                result.Rows.Add(Emit(row, row.Id, row.Filter, 1, minutes, "No class cost: " + row.Id));
                return;
            }

            var portions = new List<Portion>();
            var unchanged = true;
            // These exact release-companion filters are an intentional opt-in.
            var companion = row.Id.StartsWith("CP-cut-companion-", StringComparison.Ordinal)
                && row.Project == ImpactedProjects.Default
                && RcImpactCredit.AntiphonTestsCompanion.Any(name => row.Filter == RcImpactCredit.CompanionFilter(name));
            foreach (var slice in parsed.Slices)
            {
                if (!classes.TryGetValue((row.Project, slice.Name), out var info))
                    throw Difference(row, "missing class " + slice.Name);
                var selected = Select(row, slice, info);
                var methods = selected.Where(method => !Dropped(info, method, windows)
                    && (companion || !(info.Explicit || method.Explicit))).ToList();
                if (selected.Count != methods.Count) unchanged = false;
                if (methods.Count == 0) continue;
                var cases = methods.Sum(method => method.Cases);
                var perCase = (info.Seconds ?? 0) / (info.Nodes > 0 ? info.Nodes : cases);
                portions.Add(new Portion
                {
                    Name = slice.Name, Methods = methods, Cases = cases, PerCase = perCase,
                    Serial = perCase * cases, Lanes = LanesOf(info.Lanes, methods),
                    ClassLanes = info.Lanes, Unpriced = !info.Seconds.HasValue,
                });
                if (!info.Seconds.HasValue) Note(result, slice.Name);
            }
            if (portions.Count == 0) return;
            var estimate = RowMinutes(portions);
            var split = estimate > SplitAtMinutes && CanSplit(portions);
            if (!split && unchanged)
            {
                result.Rows.Add(Emit(row, row.Id, row.Filter, portions.Sum(p => p.Cases), estimate, Covers(portions)));
                return;
            }

            // A method filter can address only one class. Keep separate rows when an
            // OS exclusion turns one class of a mixed row into a method selection.
            var parts = new List<Portion>();
            foreach (var portion in portions)
            {
                if (split && !portion.Unpriced && portion.Methods.Count > 1) parts.AddRange(Pack(portion));
                else parts.Add(portion);
            }
            var first = result.Rows.Count;
            var whole = parts.Where(p => !split && p.Methods.Count == classes[(row.Project, p.Name)].Methods.Count).ToList();
            parts.RemoveAll(whole.Contains);
            var conflicts = parts.Select(part => part.Name).Distinct(StringComparer.Ordinal).ToDictionary(
                name => name, name => PrefixConflicts(classes[(row.Project, name)]), StringComparer.Ordinal);
            var methodParts = parts.SelectMany(part => FilterParts(part, conflicts[part.Name])).ToList();
            var count = methodParts.Count + (whole.Count > 0 ? 1 : 0);
            string NextId() => count == 1 ? row.Id : row.Id + "-" + (result.Rows.Count - first + 1).ToString(CultureInfo.InvariantCulture);
            if (whole.Count > 0)
                result.Rows.Add(Emit(row, NextId(), ImpactedClassesRun.ClassFilter(whole.Select(p => p.Name)),
                    whole.Sum(p => p.Cases), RowMinutes(whole), Covers(whole)));
            foreach (var (part, filter) in methodParts)
            {
                var minutes = part.Unpriced ? 1 : Minutes(part.Serial, part.Cases, part.Lanes);
                result.Rows.Add(Emit(row, NextId(), filter, part.Cases, minutes, Covers(new[] { part })));
            }
            VerifyParts(row, portions, result.Rows.Skip(first), classes);
        }

        private static NightlyRefusal Difference(RequestRow row, string detail) =>
            new($"{row.Id} {row.Project}: {detail}");

        private static HashSet<string> PrefixConflicts(ClassInfo info)
        {
            var names = info.Methods.Select(method => method.Name).Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            return names.Zip(names.Skip(1)).Where(pair => pair.Second.StartsWith(pair.First, StringComparison.Ordinal))
                .Select(pair => pair.First).ToHashSet(StringComparer.Ordinal);
        }

        // The checkpoint importer requires wildcards in OR groups. A shorter name
        // that can select its sibling needs its own exact filter.
        private static IEnumerable<(Portion Part, string Filter)> FilterParts(Portion part, HashSet<string> conflicts)
        {
            foreach (var group in part.Methods.GroupBy(method => conflicts.Contains(method.Name) ? method.Name : "", StringComparer.Ordinal))
            {
                var methods = group.ToList();
                var filter = group.Key.Length == 0
                    ? MethodFilter(part.Name, methods.Select(method => method.Name).Distinct(StringComparer.Ordinal))
                    : "/*/*/" + part.Name + "/" + group.Key;
                yield return (Finish(part, methods, methods.Sum(method => method.Cases)), filter);
            }
        }

        private static List<MethodInfo> Select(RequestRow row, Slice slice, ClassInfo info)
        {
            bool Match(string name, MethodInfo method) => slice.Prefix
                ? method.Name.StartsWith(name, StringComparison.Ordinal) : method.Name == name;
            foreach (var name in slice.Methods)
                if (!info.Methods.Any(method => Match(name, method)))
                    throw Difference(row, $"missing {slice.Name}/{name}");
            return info.Methods.Where(method => !slice.Excluded.Contains(method.Name)
                && (slice.Methods.Count == 0 || slice.Methods.Any(name => Match(name, method)))).ToList();
        }

        // Re-expand the actual emitted filters without applying OS policy again.
        // Each method carries all its argument cases. Check that the rewritten
        // filters cover each of the selected methods once.
        private static void VerifyParts(RequestRow row, List<Portion> portions, IEnumerable<PlannedRow> parts,
            IReadOnlyDictionary<(string Project, string Name), ClassInfo> classes)
        {
            var remaining = portions.SelectMany(p => p.Methods.Select(m => (p.Name, Method: m))).ToHashSet();
            string minimumError = null;
            foreach (var part in parts)
            {
                var count = 0;
                foreach (var slice in Parse(part.Filter).Slices)
                {
                    if (!classes.TryGetValue((part.Project, slice.Name), out var info))
                        throw Difference(row, $"unexpected {part.Project}/{slice.Name}");
                    foreach (var method in Select(row, slice, info))
                    {
                        if (!remaining.Remove((slice.Name, method)))
                            throw Difference(row, $"extra or duplicate {slice.Name}/{method.Name} in {part.Id}");
                        count += method.Cases;
                    }
                }
                if (count != part.Min) minimumError = $"{part.Id} minimum {part.Min} selects {count}";
            }
            if (remaining.Count != 0)
                throw Difference(row, "missing " + string.Join(", ", remaining.Select(x => x.Name + "/" + x.Method.Name)));
            if (minimumError != null) throw Difference(row, minimumError);
        }

        private static PlannedRow Emit(RequestRow row, string id, string filter, int min, int minutes, string covers) =>
            new PlannedRow
            {
                Id = id,
                Project = row.Project,
                Filter = filter,
                Min = Math.Max(1, min),
                EstimatedMinutes = minutes,
                TimeoutMinutes = TimeoutFor(minutes),
                Covers = covers ?? "",
            };

        private static int UnresolvedMinutes(RequestRow row)
        {
            if (row.Id != null && row.Id.StartsWith("CP-invariants-", StringComparison.Ordinal))
                return string.Equals(row.Project, "tests/Antiphon.Tests", StringComparison.OrdinalIgnoreCase) ? 10 : 2;
            return FixedMinutes;
        }

        private static void Note(PlanResult result, string name)
        {
            if (string.IsNullOrEmpty(name) || result.Unpriced.Contains(name)) return;
            result.Unpriced.Add(name);
        }

        private static string Covers(IEnumerable<Portion> portions)
        {
            var unpriced = portions.Where(portion => portion.Unpriced).Select(portion => portion.Name).Distinct().ToList();
            if (unpriced.Count == 0) return string.Join(", ", portions.Select(portion => portion.Name).Distinct());
            return "No class cost: " + string.Join(", ", unpriced);
        }

        private static bool CanSplit(List<Portion> portions) =>
            portions.Count > 1 || portions.Any(portion => !portion.Unpriced && portion.Methods.Count > 1);

        private static int RowMinutes(List<Portion> portions)
        {
            double wall = 0;
            var priced = false;
            foreach (var portion in portions)
            {
                if (portion.Unpriced) continue;
                priced = true;
                wall += portion.Serial / UsedLanes(portion.Lanes, portion.Cases);
            }
            if (!priced) return 1;
            return Math.Max(1, (int)Math.Ceiling(wall / 60.0));
        }

        private static int Minutes(double serial, int cases, int lanes) =>
            Math.Max(1, (int)Math.Ceiling(serial / UsedLanes(lanes, cases) / 60.0));

        private static int UsedLanes(int lanes, int cases) =>
            Math.Max(1, Math.Min(Math.Max(lanes, 1), Math.Max(cases, 1)));

        private static List<Portion> Pack(Portion portion)
        {
            var parts = new List<Portion>();
            var current = new List<MethodInfo>();
            var cases = 0;
            foreach (var method in portion.Methods)
            {
                var next = new List<MethodInfo>(current) { method };
                var nextCases = cases + Math.Max(1, method.Cases);
                if (current.Count > 0 && Minutes(portion.PerCase * nextCases, nextCases, LanesOf(portion.ClassLanes, next)) > SplitAtMinutes)
                {
                    parts.Add(Finish(portion, current, cases));
                    current = new List<MethodInfo> { method };
                    cases = Math.Max(1, method.Cases);
                }
                else
                {
                    current = next;
                    cases = nextCases;
                }
            }
            if (current.Count > 0) parts.Add(Finish(portion, current, cases));
            return parts;
        }

        private static Portion Finish(Portion source, List<MethodInfo> methods, int cases) =>
            new Portion
            {
                Name = source.Name,
                Methods = methods,
                Cases = cases,
                Serial = source.PerCase * cases,
                Lanes = LanesOf(source.ClassLanes, methods),
                PerCase = source.PerCase,
                ClassLanes = source.ClassLanes,
                Unpriced = source.Unpriced,
            };

        private static int LanesOf(int classLanes, IReadOnlyList<MethodInfo> methods)
        {
            var lanes = classLanes < 1 ? 1 : classLanes;
            if (methods != null)
            {
                foreach (var method in methods)
                    if (method.Lanes > 0) lanes = Math.Min(lanes, method.Lanes);
            }
            return Math.Max(1, lanes);
        }

        private static bool Dropped(ClassInfo info, MethodInfo method, bool windows)
        {
            return windows ? info.LinuxOnly || method.LinuxOnly : info.WindowsOnly || method.WindowsOnly;
        }

        private static string MethodFilter(string name, IEnumerable<string> methods) =>
            "/*/*/" + name + "/" + string.Join("|", methods.Select(method => "(" + method + "*)"));

        private sealed class Portion
        {
            public string Name;
            public List<MethodInfo> Methods = new List<MethodInfo>();
            public int Cases;
            public double Serial;
            public int Lanes;
            public double PerCase;
            public int ClassLanes;
            public bool Unpriced;
        }

        private sealed class Slice
        {
            public string Name;
            public bool Prefix;
            public List<string> Methods = new List<string>();
            public List<string> Excluded = new List<string>();
        }

        private sealed class Parsed
        {
            public bool Concrete;
            public List<Slice> Slices = new List<Slice>();
        }

        private static readonly Regex ClassGroup = new Regex(
            @"^/\*/\*/((?:\([A-Za-z_][A-Za-z0-9_]*\*\)(?:\|\([A-Za-z_][A-Za-z0-9_]*\*\))*))/\*$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex MethodGroup = new Regex(
            @"^/\*/\*/([A-Za-z_][A-Za-z0-9_]*)/((?:\([A-Za-z_][A-Za-z0-9_]*\*\)(?:\|\([A-Za-z_][A-Za-z0-9_]*\*\))*))$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex OneMethod = new Regex(
            @"^/\*/\*/([A-Za-z_][A-Za-z0-9_]*)/([A-Za-z_][A-Za-z0-9_]*)$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex Negated = new Regex(
            @"^/\*/\*/([A-Za-z_][A-Za-z0-9_]*)/(\(!\([A-Za-z_][A-Za-z0-9_]*\)\)(?:&\(!\([A-Za-z_][A-Za-z0-9_]*\)\))*)$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex Operand = new Regex(@"\(([A-Za-z_][A-Za-z0-9_]*)\*\)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex NegatedName = new Regex(@"\(!\(([A-Za-z_][A-Za-z0-9_]*)\)\)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static Parsed Parse(string filter)
        {
            var parsed = new Parsed();
            if (string.IsNullOrEmpty(filter)) return parsed;
            var classes = ClassGroup.Match(filter);
            if (classes.Success)
            {
                parsed.Concrete = true;
                foreach (Match match in Operand.Matches(classes.Groups[1].Value))
                    parsed.Slices.Add(new Slice { Name = match.Groups[1].Value });
                return parsed;
            }
            var methods = MethodGroup.Match(filter);
            if (methods.Success)
            {
                parsed.Concrete = true;
                parsed.Slices.Add(new Slice
                {
                    Name = methods.Groups[1].Value,
                    Prefix = true,
                    Methods = Operand.Matches(methods.Groups[2].Value).Select(match => match.Groups[1].Value).ToList(),
                });
                return parsed;
            }
            var one = OneMethod.Match(filter);
            if (one.Success)
            {
                parsed.Concrete = true;
                parsed.Slices.Add(new Slice { Name = one.Groups[1].Value, Methods = new List<string> { one.Groups[2].Value } });
                return parsed;
            }
            var negated = Negated.Match(filter);
            if (negated.Success)
            {
                parsed.Concrete = true;
                parsed.Slices.Add(new Slice
                {
                    Name = negated.Groups[1].Value,
                    Excluded = NegatedName.Matches(negated.Groups[2].Value).Select(match => match.Groups[1].Value).ToList(),
                });
                return parsed;
            }
            return parsed;
        }
    }
}
