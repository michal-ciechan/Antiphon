// Task 17f33138 (gap 3 of docs/investigations/2026-11-30-continuous-master-rc-impact-flow.md): -SelectionMode Impact, the
// impact-only rc qualification. An Impact run executes the prior failures first, then the classes the release-mode
// impacted-classes selector names for <last trusted rc sha>..<this rc sha>. It is qualification-only: its state carries
// coverageScope Impact and gateCredit false, so ReleaseGateCredit.Verdict never credits it (full-credit-scope-required) and
// a tag or publish still needs an exact-SHA Full run. The selector is consumed through IRcImpactSelector; production reads
// its JSON from the file named by --impact-selection-path (RcImpactSelectionFile). A selected set's treenode filter can pass
// the Windows command line limit (32,767), so Batch splits every oversized row into filters under FilterLimit, each operand
// exactly once. Task 4996c6f8, the executor: SelectChunks maps the selection onto the rc schedule's chunks (each suite's
// prepared chunks, by test project and class) and NightlyDispatch.RunImpact runs the prior failures, then those chunks; an
// incomplete selection (complete false) runs every selected suite whole. Task 6ea4dc38: a restart selection (mode restart,
// from qualification-plan-restart) carries run and skip rows of a stopped run; every chunk but a skipped one runs. CARD-2741:
// a chunk is skipped by case identity (CaseDigest of its planned test UIDs), whatever its id or classes. Plain C#.
// ASCII only.
#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>One treenode filter of one test project.</summary>
    public sealed class RcImpactRow
    {
        public string Project { get; set; } = "";
        public string Filter { get; set; } = "";
    }

    /// <summary>One selected class of one test project (impacted-classes --release-uncapped: classes[].class and .project).</summary>
    public sealed class RcImpactClass
    {
        public string Project { get; set; } = "";
        public string Class { get; set; } = "";
    }

    /// <summary>A validated impact selection: its rows already batched under the filter limit.</summary>
    public sealed class RcImpactPlan
    {
        public string[] Classes { get; set; } = Array.Empty<string>();
        public IReadOnlyList<RcImpactRow> Rows { get; set; } = Array.Empty<RcImpactRow>();
        public IReadOnlyList<RcImpactRow> WindowsRows { get; set; } = Array.Empty<RcImpactRow>();
        /// <summary>Each selected class with its test project ("" when the selector did not name one: any project).</summary>
        public IReadOnlyList<RcImpactClass> Entries { get; set; } = Array.Empty<RcImpactClass>();
        /// <summary>The selector could not name the complete set (complete false): every selected suite runs whole.</summary>
        public bool Whole { get; set; }
        public string[] IncompleteReasons { get; set; } = Array.Empty<string>();
        /// <summary>Task 90a1d815: the Antiphon.sln rule that fired (the selector's solution.rule); "" when the range left the solution alone.</summary>
        public string SolutionRule { get; set; } = "";
        /// <summary>Task 6ea4dc38: a restart selection (mode restart, qualification-plan-restart); null for a class selection.</summary>
        public RcRestartSet Restart { get; set; }
    }

    /// <summary>One chunk of a stopped run: its suite, chunk id and classes (a restart selection's run or skip row).</summary>
    public sealed class RcRestartChunk
    {
        internal bool Failed { get; set; }
        public string Suite { get; set; } = "";
        public string Chunk { get; set; } = "";
        public string[] Classes { get; set; } = Array.Empty<string>();
        /// <summary>CARD-2741: a skip row's CaseDigest of the planned cases the group passed with; "" when not known.</summary>
        public string Cases { get; set; } = "";
    }

    /// <summary>A restart selection: the stopped run's chunks to run (failed, unrun, impacted) and the passed ones it skips.</summary>
    public sealed class RcRestartSet
    {
        public IReadOnlyList<RcRestartChunk> Run { get; set; } = Array.Empty<RcRestartChunk>();
        public IReadOnlyList<RcRestartChunk> Skip { get; set; } = Array.Empty<RcRestartChunk>();
    }

    /// <summary>The release-mode impacted-classes selector, as an Impact run consumes it.</summary>
    public interface IRcImpactSelector
    {
        /// <summary>The selector's JSON document (impacted-classes --json).</summary>
        string Read();
    }

    /// <summary>The selector's JSON from a file (--impact-selection-path).</summary>
    public sealed class RcImpactSelectionFile : IRcImpactSelector
    {
        private readonly string path;

        public RcImpactSelectionFile(string path) { this.path = path ?? ""; }

        public string Read()
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new NightlyRefusal(RcImpactSelection.SelectionMissing);
            return File.ReadAllText(path, Encoding.UTF8);
        }
    }

    public static class RcImpactSelection
    {
        /// <summary>The selection mode (--selection-mode Impact, -SelectionMode Impact).</summary>
        public const string Mode = "Impact";

        /// <summary>The coverage scope an Impact run records; never Full, so never release-gate credit.</summary>
        public const string CoverageScope = "Impact";

        /// <summary>The longest treenode filter one invocation gets: well under the Windows 32,767-character command line.</summary>
        public const int FilterLimit = 24000;

        public const string SelectionRequired = "impact-selection-required";
        public const string SelectionMissing = "impact-selection-missing";
        public const string SelectionInvalid = "impact-selection-invalid";
        public const string SelectionOwed = "impact-selection-owed";
        public const string OperandTooLong = "impact-filter-operand-too-long";

        // /*/*/(A*)|(B*)/* (a class group) or /*/*/Class/(m*)|(n*) (a method group), as impacted-classes writes them.
        private static readonly Regex RowShape = new Regex(
            @"^(?<prefix>/\*/\*/(?:[A-Za-z_][A-Za-z0-9_.`]*/)?)(?<ops>\([A-Za-z_][A-Za-z0-9_.`]*\*\)(?:\|\([A-Za-z_][A-Za-z0-9_.`]*\*\))*)(?<suffix>/\*)?$",
            RegexOptions.CultureInvariant);

        /// <summary>The mode is Impact (ordinal ignoring case).</summary>
        public static bool Is(string mode) => string.Equals(mode, Mode, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The selector's document as a plan: filters and windowsFilters ({project, treenodeFilter}) batched under limit,
        /// classes kept with their projects (a class is a name or a release-uncapped {class, project} entry). An explicit
        /// complete false, a Full fallback or an owed row that does not list its classes makes the plan Whole (every selected
        /// suite runs whole). A document that is not one JSON object, says ok false or holds a row of another shape refuses
        /// impact-selection-invalid; an owed path in a pre-land (capped) selection refuses impact-selection-owed (only the
        /// release-uncapped mode selects every owed class).
        /// </summary>
        public static RcImpactPlan Plan(IRcImpactSelector selector, int limit = FilterLimit)
        {
            if (selector == null) throw new NightlyRefusal(SelectionRequired);
            JsonObject document;
            try { document = JsonNode.Parse(selector.Read() ?? "") as JsonObject; }
            catch (System.Text.Json.JsonException) { document = null; }
            if (document == null || (document["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var fine) && !fine)) throw new NightlyRefusal(SelectionInvalid);
            var reasons = (document["incompleteReasons"] as JsonArray ?? new JsonArray()).Select(Text).Where(r => r.Length > 0).ToList();
            var whole = (document["complete"] is JsonValue complete && complete.TryGetValue<bool>(out var done) && !done)
                || string.Equals(Text(document["fallback"]), "Full", StringComparison.OrdinalIgnoreCase);
            var owed = document["owed"] as JsonArray ?? new JsonArray();
            if (owed.Count > 0 && !string.Equals(Text(document["mode"]), "release-uncapped", StringComparison.Ordinal)) throw new NightlyRefusal(SelectionOwed);
            foreach (var row in owed.OfType<JsonObject>().Where(row => !(row["listed"] is JsonValue listed && listed.TryGetValue<bool>(out var named) && named)))
            {
                whole = true;
                reasons.Add("owed-classes-unlisted:" + Text(row["path"]));
            }
            var entries = (document["classes"] as JsonArray ?? new JsonArray()).Select(item => item is JsonObject entry
                    ? new RcImpactClass { Project = Text(entry["project"]), Class = Text(entry["class"]) }
                    : new RcImpactClass { Class = Text(item) })
                .Where(entry => entry.Class.Length > 0).ToArray();
            return new RcImpactPlan
            {
                Restart = document["restart"] is JsonObject restart
                    ? new RcRestartSet { Run = RestartRows(restart["run"]), Skip = RestartRows(restart["skip"]) }
                    : document["restart"] == null ? null : throw new NightlyRefusal(SelectionInvalid),
                Classes = entries.Select(entry => entry.Class).Distinct(StringComparer.Ordinal).ToArray(),
                Entries = entries,
                Whole = whole,
                IncompleteReasons = whole ? reasons.Distinct(StringComparer.Ordinal).ToArray() : Array.Empty<string>(),
                SolutionRule = document["solution"] is JsonObject solution ? Text(solution["rule"]) : "",
                Rows = Batch(Rows(document["filters"]), limit),
                WindowsRows = Batch(Rows(document["windowsFilters"]), limit),
            };
        }

        /// <summary>
        /// Each row at or under limit as it is; a longer one split, in order, into rows of the same project, prefix and
        /// suffix, each under limit, every operand of the row exactly once (a repeated operand is dropped). A row that is
        /// not a class or method group refuses impact-selection-invalid; one operand that cannot fit refuses
        /// impact-filter-operand-too-long.
        /// </summary>
        public static IReadOnlyList<RcImpactRow> Batch(IEnumerable<RcImpactRow> rows, int limit = FilterLimit)
        {
            var batched = new List<RcImpactRow>();
            foreach (var row in rows ?? Enumerable.Empty<RcImpactRow>())
            {
                var filter = row?.Filter ?? "";
                var match = RowShape.Match(filter);
                if (!match.Success) throw new NightlyRefusal(SelectionInvalid);
                var prefix = match.Groups["prefix"].Value;
                var suffix = match.Groups["suffix"].Value;
                // A class group ends /*; a method group names its class and has no suffix.
                if ((prefix == "/*/*/") != (suffix == "/*")) throw new NightlyRefusal(SelectionInvalid);
                if (filter.Length <= limit)
                {
                    batched.Add(new RcImpactRow { Project = row.Project ?? "", Filter = filter });
                    continue;
                }
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var current = new StringBuilder();
                foreach (var operand in match.Groups["ops"].Value.Split('|'))
                {
                    if (!seen.Add(operand)) continue;
                    if (prefix.Length + operand.Length + suffix.Length > limit) throw new NightlyRefusal(OperandTooLong);
                    if (current.Length > 0 && prefix.Length + current.Length + 1 + operand.Length + suffix.Length > limit)
                    {
                        batched.Add(new RcImpactRow { Project = row.Project ?? "", Filter = prefix + current + suffix });
                        current.Clear();
                    }
                    if (current.Length > 0) current.Append('|');
                    current.Append(operand);
                }
                if (current.Length > 0) batched.Add(new RcImpactRow { Project = row.Project ?? "", Filter = prefix + current + suffix });
            }
            return batched;
        }

        /// <summary>
        /// The chunk mapping: of one suite's prepared chunks (in order), those the Impact run executes. A Whole plan keeps
        /// every chunk. Otherwise a chunk is kept when its id is a prior failure of the suite, or when the suite's test project
        /// (its csproj or directory) is a project of a selected class and the chunk holds that class (its classes compared by
        /// simple type name) or names no class (a chunk the plan cannot map runs with its suite's selection). A suite with no
        /// project (client, scripts) always runs. A restart selection (suiteId names the suite) keeps what
        /// RestartChunks keeps.
        /// </summary>
        public static object[] SelectChunks(RcImpactPlan plan, string suiteProject, object[] chunks, ICollection<string> priorChunkIds, string suiteId = "",
            object suite = null)
        {
            chunks = chunks ?? Array.Empty<object>();
            if (plan == null) throw new NightlyRefusal(SelectionRequired);
            if (suiteId is "client" or "scripts") return chunks;
            if (plan.Restart != null) return RestartChunks(plan.Restart, suiteId ?? "", chunks, priorChunkIds, suite);
            if (plan.Whole) return chunks;
            var project = ProjectDirectory(suiteProject);
            var names = new HashSet<string>(plan.Entries
                .Where(e => project.Length > 0 && (e.Project.Length == 0 || string.Equals(ProjectDirectory(e.Project), project, StringComparison.OrdinalIgnoreCase)))
                .Select(e => SimpleName(e.Class)), StringComparer.Ordinal);
            return chunks.Where(chunk =>
            {
                if (priorChunkIds != null && priorChunkIds.Contains(PsValue.Str(PsValue.Prop(chunk, "id")))) return true;
                if (names.Count == 0) return false;
                var held = PsValue.Prop(chunk, "classes");
                var classes = (held == null ? Array.Empty<object>() : PsValue.AsArray(held)).Select(PsValue.Str).Where(c => c.Length > 0).ToArray();
                return classes.Length == 0 || classes.Any(c => names.Contains(SimpleName(c)));
            }).ToArray();
        }

        /// <summary>
        /// Task 6ea4dc38, a restart selection (qualification-plan-restart): the recut re-plans its chunks, so its ids need not
        /// match the stopped run's. CARD-2741: of the suite's chunks every one runs except a skipped one: a chunk that is no
        /// prior failure and no run row's id, whose planned cases (CaseDigest of PlannedCases) are exactly the cases of one of
        /// the suite's skip rows. A changed, added, removed or re-split case, or a skip row without its cases, runs.
        /// </summary>
        private static object[] RestartChunks(RcRestartSet restart, string suiteId, object[] chunks, ICollection<string> priorChunkIds, object suite)
        {
            bool Mine(RcRestartChunk row) => string.Equals(row.Suite, suiteId, StringComparison.OrdinalIgnoreCase);
            var runIds = new HashSet<string>(restart.Run.Where(Mine).Select(row => row.Chunk), StringComparer.Ordinal);
            var passed = restart.Skip.Where(Mine).Select(row => row.Cases).Where(cases => cases.Length > 0).ToHashSet(StringComparer.Ordinal);
            return chunks.Where(chunk =>
            {
                var id = PsValue.Str(PsValue.Prop(chunk, "id"));
                if ((priorChunkIds != null && priorChunkIds.Contains(id)) || runIds.Contains(id)) return true;
                var cases = CaseDigest(PlannedCases(chunk, suite));
                return cases.Length == 0 || !passed.Contains(cases);
            }).ToArray();
        }

        /// <summary>
        /// The test UIDs a chunk plans, as TestPhaseManifests.WritePlanned records them: its carried nodes, else the required
        /// UIDs of its classes in the suite's discovery (every required UID for a chunk naming no class).
        /// </summary>
        internal static IEnumerable<string> PlannedCases(object chunk, object suite)
        {
            var held = PsValue.Prop(chunk, "nodes");
            var nodes = held == null ? Array.Empty<object>() : PsValue.AsArray(held);
            if (nodes.Length > 0) return nodes.Select(node => PsValue.Str(PsValue.Prop(node, "Uid")));
            if (suite == null) return Array.Empty<string>();
            var classes = PsValue.AsArray(PsValue.Prop(chunk, "classes") ?? Array.Empty<object>()).Select(PsValue.Str).Where(c => c.Length > 0).ToArray();
            var prepared = PsValue.BaseObject(suite) as NightlyPreparedSuite;
            var discovery = prepared != null ? prepared.Nodes : PsValue.Prop(suite, "nodes") is object listed ? PsValue.AsArray(listed) : null;
            return NightlyCensus.RequiredUids(discovery ?? Array.Empty<object>(), classes, prepared?.Exclusions ?? PsValue.Prop(suite, "exclusions"), true)
                .Select(PsValue.Str);
        }

        /// <summary>CARD-2741, a group's case identity: SHA-256 of its distinct test UIDs, ordinal order, one per line; "" for none.</summary>
        public static string CaseDigest(IEnumerable<string> uids)
        {
            var list = (uids ?? Enumerable.Empty<string>()).Where(uid => !string.IsNullOrEmpty(uid)).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            return list.Length == 0 ? "" : ReleaseAuthority.Sha256Text(string.Join("\n", list));
        }

        private static RcRestartChunk[] RestartRows(JsonNode node) =>
            (node as JsonArray ?? throw new NightlyRefusal(SelectionInvalid)).Select(item => item is JsonObject row && Text(row["suite"]).Length > 0 && Text(row["chunk"]).Length > 0
                ? new RcRestartChunk
                {
                    Failed = Text(row["why"]) == "failed",
                    Suite = Text(row["suite"]), Chunk = Text(row["chunk"]),
                    Classes = (row["classes"] as JsonArray ?? new JsonArray()).Select(Text).Where(c => c.Length > 0).ToArray(),
                    Cases = Text(row["cases"]),
                }
                : throw new NightlyRefusal(SelectionInvalid)).ToArray();

        // tests/X/X.csproj, tests\X\ and tests/X are the project tests/X.
        internal static string ProjectDirectory(string project)
        {
            var path = (project ?? "").Trim().Replace('\\', '/').TrimEnd('/');
            if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) path = path.Substring(0, Math.Max(0, path.LastIndexOf('/')));
            return path;
        }

        // Antiphon.Tests.Scripts.ATests, Outer+ATests and ATests`1 are ATests.
        internal static string SimpleName(string name)
        {
            var text = name ?? "";
            var cut = text.IndexOfAny(new[] { '<', '`', '(' });
            if (cut >= 0) text = text.Substring(0, cut);
            return text.Substring(text.LastIndexOfAny(new[] { '.', '+', '/' }) + 1);
        }

        /// <summary>
        /// The run marker: an Impact run's state names its mode, carries coverageScope Impact and gateCredit false, whatever
        /// the executor's summary said, so the release-gate verdict refuses it. Any other mode leaves the state unchanged.
        /// </summary>
        public static void Mark(IDictionary state, string selectionMode)
        {
            if (state == null || !Is(selectionMode)) return;
            state["selectionMode"] = Mode;
            if (PsValue.Str(state["coverageScope"]) != "PlatformDiagnostic") state["coverageScope"] = CoverageScope;
            state["gateCredit"] = false;
        }

        private static List<RcImpactRow> Rows(JsonNode node)
        {
            if (node == null) return new List<RcImpactRow>();
            if (!(node is JsonArray array)) throw new NightlyRefusal(SelectionInvalid);
            return array.Select(item => item is JsonObject o
                ? new RcImpactRow { Project = Text(o["project"]), Filter = Text(o["treenodeFilter"]) }
                : throw new NightlyRefusal(SelectionInvalid)).ToList();
        }

        private static string Text(JsonNode node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text ?? "" : "";
    }
}
