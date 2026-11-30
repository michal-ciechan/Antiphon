// Task 17f33138 (gap 3 of docs/investigations/2026-11-30-continuous-master-rc-impact-flow.md): -SelectionMode Impact, the
// impact-only rc qualification. An Impact run executes the prior failures first, then the classes the release-mode
// impacted-classes selector names for <last trusted rc sha>..<this rc sha>. It is qualification-only: its state carries
// coverageScope Impact and gateCredit false, so ReleaseGateCredit.Verdict never credits it (full-credit-scope-required) and
// a tag or publish still needs an exact-SHA Full run. The selector is consumed through IRcImpactSelector; production reads
// its JSON from the file named by --impact-selection-path (RcImpactSelectionFile). A selected set's treenode filter can pass
// the Windows command line limit (32,767), so Batch splits every oversized row into filters under FilterLimit, each operand
// exactly once. Not wired yet: the dispatch of the selected rows (the executor) - until it is, an Impact request refuses
// impact-executor-unavailable before anything runs. Plain C#. ASCII only.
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

    /// <summary>A validated impact selection: its rows already batched under the filter limit.</summary>
    public sealed class RcImpactPlan
    {
        public string[] Classes { get; set; } = Array.Empty<string>();
        public IReadOnlyList<RcImpactRow> Rows { get; set; } = Array.Empty<RcImpactRow>();
        public IReadOnlyList<RcImpactRow> WindowsRows { get; set; } = Array.Empty<RcImpactRow>();
        /// <summary>Each selected class with its test project ("" when the selector did not name one: any project).</summary>
        public IReadOnlyList<RcImpactRow> Entries { get; set; } = Array.Empty<RcImpactRow>();
        /// <summary>The selector could not name the complete set (complete false): every selected suite runs whole.</summary>
        public bool Whole { get; set; }
        public string[] IncompleteReasons { get; set; } = Array.Empty<string>();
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
        public const string SelectionIncomplete = "impact-selection-incomplete";
        public const string SelectionOwed = "impact-selection-owed";
        public const string OperandTooLong = "impact-filter-operand-too-long";
        public const string ExecutorUnavailable = "impact-executor-unavailable";

        // /*/*/(A*)|(B*)/* (a class group) or /*/*/Class/(m*)|(n*) (a method group), as impacted-classes writes them.
        private static readonly Regex RowShape = new Regex(
            @"^(?<prefix>/\*/\*/(?:[A-Za-z_][A-Za-z0-9_.`]*/)?)(?<ops>\([A-Za-z_][A-Za-z0-9_.`]*\*\)(?:\|\([A-Za-z_][A-Za-z0-9_.`]*\*\))*)(?<suffix>/\*)?$",
            RegexOptions.CultureInvariant);

        /// <summary>The mode is Impact (ordinal ignoring case).</summary>
        public static bool Is(string mode) => string.Equals(mode, Mode, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The selector's document as a plan: filters and windowsFilters ({project, treenodeFilter}) batched under limit,
        /// classes kept. A document that is not one JSON object, a row of another shape, an explicit complete false or a
        /// Full fallback (impact-selection-incomplete) and any owed path (impact-selection-owed: the release mode must
        /// select every owed class) refuse.
        /// </summary>
        public static RcImpactPlan Plan(IRcImpactSelector selector, int limit = FilterLimit)
        {
            if (selector == null) throw new NightlyRefusal(SelectionRequired);
            JsonObject document;
            try { document = JsonNode.Parse(selector.Read() ?? "") as JsonObject; }
            catch (System.Text.Json.JsonException) { document = null; }
            if (document == null) throw new NightlyRefusal(SelectionInvalid);
            if ((document["complete"] is JsonValue complete && complete.TryGetValue<bool>(out var done) && !done)
                || string.Equals(Text(document["fallback"]), "Full", StringComparison.OrdinalIgnoreCase))
                throw new NightlyRefusal(SelectionIncomplete);
            if (document["owed"] is JsonArray owed && owed.Count > 0) throw new NightlyRefusal(SelectionOwed);
            return new RcImpactPlan
            {
                Classes = (document["classes"] as JsonArray ?? new JsonArray()).Select(Text).Where(c => c.Length > 0).ToArray(),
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
        /// The run marker: an Impact run's state names its mode, carries coverageScope Impact and gateCredit false, whatever
        /// the executor's summary said, so the release-gate verdict refuses it. Any other mode leaves the state unchanged.
        /// </summary>
        public static void Mark(IDictionary state, string selectionMode)
        {
            if (state == null || !Is(selectionMode)) return;
            state["selectionMode"] = Mode;
            state["coverageScope"] = CoverageScope;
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
