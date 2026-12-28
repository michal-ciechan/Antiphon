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
            public bool LinuxOnly;
            public bool WindowsOnly;
            public int Lanes;
        }

        public sealed class ClassInfo
        {
            public string Name;
            public int Lanes = 1;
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

        public static PlanResult Plan(IReadOnlyList<RequestRow> rows, IReadOnlyDictionary<string, ClassInfo> classes, string platform)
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

        private static void Add(PlanResult result, RequestRow row, IReadOnlyDictionary<string, ClassInfo> classes, bool windows)
        {
            var parsed = Parse(row.Filter);
            if (!parsed.Concrete)
            {
                var minutes = UnresolvedMinutes(row);
                Note(result, row.Id);
                result.Rows.Add(Emit(row, row.Id, row.Filter, 1, minutes, "No class cost: " + row.Id));
                return;
            }

            var slices = FilterPlatform(parsed.Slices, classes, windows);
            if (slices.Count == 0) return;
            var portions = Portions(slices, classes, windows);
            if (portions.Count == 0) return;
            var same = SameSelection(parsed.Slices, slices);
            var estimate = RowMinutes(portions);
            if (estimate <= SplitAtMinutes || !CanSplit(portions))
            {
                var filter = same ? row.Filter : Rebuild(slices, portions);
                var min = portions.Sum(portion => portion.Cases);
                foreach (var name in portions.Where(portion => portion.Unpriced).Select(portion => portion.Name))
                    Note(result, name);
                result.Rows.Add(Emit(row, row.Id, filter, min, estimate, Covers(portions)));
                return;
            }

            var parts = new List<Portion>();
            foreach (var portion in portions)
            {
                if (portion.Unpriced || portion.Methods.Count < 2)
                    parts.Add(portion);
                else
                    parts.AddRange(Pack(portion));
            }
            for (var i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                if (part.Unpriced) Note(result, part.Name);
                var filter = part.Methods.Count == 0
                    ? "/*/*/" + "(" + part.Name + "*)/*"
                    : MethodFilter(part.Name, part.Methods.Select(method => method.Name));
                var minutes = part.Unpriced ? 1 : Minutes(part.Serial, part.Cases, part.Lanes);
                result.Rows.Add(Emit(row, row.Id + "-" + (i + 1).ToString(CultureInfo.InvariantCulture), filter, part.Cases, minutes, Covers(new[] { part })));
            }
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
                Unpriced = false,
            };

        private static List<Portion> Portions(List<Slice> slices, IReadOnlyDictionary<string, ClassInfo> classes, bool windows)
        {
            var portions = new List<Portion>();
            foreach (var slice in slices)
            {
                ClassInfo info = null;
                if (classes != null) classes.TryGetValue(slice.Name, out info);
                var methods = MethodsOf(slice, info, windows);
                if (slice.Named && methods.Count == 0) continue;
                var unpriced = info == null || info.Seconds is not double;
                var cases = methods.Count > 0 ? methods.Sum(method => Math.Max(1, method.Cases)) : info != null && info.Nodes > 0 ? info.Nodes : 1;
                double perCase = 0;
                if (!unpriced)
                {
                    var seconds = info.Seconds.Value;
                    var denom = info.Nodes > 0 ? info.Nodes : Math.Max(1, cases);
                    perCase = seconds / denom;
                }
                portions.Add(new Portion
                {
                    Name = slice.Name,
                    Methods = methods,
                    Cases = cases,
                    Serial = unpriced ? 0 : perCase * cases,
                    Lanes = LanesOf(info == null || info.Lanes < 1 ? 1 : info.Lanes, methods),
                    PerCase = perCase,
                    ClassLanes = info == null || info.Lanes < 1 ? 1 : info.Lanes,
                    Unpriced = unpriced,
                });
            }
            return portions;
        }

        private static List<MethodInfo> MethodsOf(Slice slice, ClassInfo info, bool windows)
        {
            var known = info == null || info.Methods == null ? new List<MethodInfo>() : info.Methods;
            if (!slice.Named && slice.Excluded.Count == 0)
                return known.Where(method => !Dropped(info, method, windows)).ToList();
            if (slice.Excluded.Count > 0)
            {
                var excluded = new HashSet<string>(slice.Excluded, StringComparer.Ordinal);
                return known.Where(method => !excluded.Contains(method.Name) && !Dropped(info, method, windows)).ToList();
            }
            var selected = new List<MethodInfo>();
            foreach (var name in slice.Methods)
            {
                var method = known.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal));
                if (method == null) method = new MethodInfo { Name = name, Cases = 1 };
                if (!Dropped(info, method, windows)) selected.Add(method);
            }
            if (known.Count > 0)
            {
                var names = new HashSet<string>(selected.Select(method => method.Name), StringComparer.Ordinal);
                selected = known.Where(method => names.Contains(method.Name) && !Dropped(info, method, windows)).ToList();
            }
            return selected;
        }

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

        private static List<Slice> FilterPlatform(List<Slice> slices, IReadOnlyDictionary<string, ClassInfo> classes, bool windows)
        {
            var kept = new List<Slice>();
            foreach (var slice in slices)
            {
                ClassInfo info = null;
                if (classes != null) classes.TryGetValue(slice.Name, out info);
                if (info != null && ((windows && info.LinuxOnly) || (!windows && info.WindowsOnly))) continue;
                var copy = slice.Copy();
                if (copy.Named)
                    copy.Methods = copy.Methods.Where(name => !NamedDrop(info, name, windows)).ToList();
                if (copy.Named && copy.Methods.Count == 0) continue;
                if (!copy.Named && info != null && info.Methods != null && info.Methods.Count > 0
                    && info.Methods.Any(method => Dropped(info, method, windows)))
                {
                    copy.Named = true;
                    copy.Methods = info.Methods.Where(method => !Dropped(info, method, windows)).Select(method => method.Name).ToList();
                    if (copy.Methods.Count == 0) continue;
                }
                kept.Add(copy);
            }
            return kept;
        }

        private static bool NamedDrop(ClassInfo info, string name, bool windows)
        {
            if (info == null || info.Methods == null) return false;
            var method = info.Methods.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal));
            return method != null && Dropped(info, method, windows);
        }

        private static bool Dropped(ClassInfo info, MethodInfo method, bool windows)
        {
            if (info != null && ((windows && info.LinuxOnly) || (!windows && info.WindowsOnly))) return true;
            return method != null && ((windows && method.LinuxOnly) || (!windows && method.WindowsOnly));
        }

        private static bool SameSelection(List<Slice> original, List<Slice> filtered)
        {
            if (original.Count != filtered.Count) return false;
            for (var i = 0; i < original.Count; i++)
            {
                if (!string.Equals(original[i].Name, filtered[i].Name, StringComparison.Ordinal)) return false;
                if (original[i].Named != filtered[i].Named) return false;
                if (original[i].Excluded.Count != filtered[i].Excluded.Count) return false;
                if (original[i].Named && !original[i].Methods.SequenceEqual(filtered[i].Methods)) return false;
            }
            return true;
        }

        private static string Rebuild(List<Slice> slices, List<Portion> portions)
        {
            if (slices.Count == 1)
            {
                var slice = slices[0];
                if (!slice.Named || slice.Methods.Count == 0) return "/*/*/" + "(" + slice.Name + "*)/*";
                return MethodFilter(slice.Name, slice.Methods);
            }
            if (slices.All(slice => !slice.Named))
                return "/*/*/" + string.Join("|", slices.Select(slice => "(" + slice.Name + "*)")) + "/*";
            return MethodFilter(slices[0].Name, portions.SelectMany(portion => portion.Methods.Select(method => method.Name)));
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
            public bool Named;
            public List<string> Methods = new List<string>();
            public List<string> Excluded = new List<string>();

            public Slice Copy() => new Slice
            {
                Name = Name,
                Named = Named,
                Methods = new List<string>(Methods),
                Excluded = new List<string>(Excluded),
            };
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
                    Named = true,
                    Methods = Operand.Matches(methods.Groups[2].Value).Select(match => match.Groups[1].Value).ToList(),
                });
                return parsed;
            }
            var one = OneMethod.Match(filter);
            if (one.Success)
            {
                parsed.Concrete = true;
                parsed.Slices.Add(new Slice { Name = one.Groups[1].Value, Named = true, Methods = new List<string> { one.Groups[2].Value } });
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
