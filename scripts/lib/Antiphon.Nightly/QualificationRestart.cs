// Task 6ea4dc38: qualification-plan-restart, the restart planner of a continuous rc qualification (operator 2026-11-30: "as
// soon as master move, stop after next chunk, and recut restart which should always be a subset of failed then unrun but
// changed, ignoring passed"). When master moves past a live run's pin, the run is stopped after its chunk and a recut at
// the new SHA runs only:
//   1. the chunks that failed in the stopped run (first: they are also the -PriorFailuresPath seed),
//   2. the chunks that did not run to the end (never started, torn, unreadable),
//   3. the passed chunks whose classes impacted-classes --range <old>..<new> --release-uncapped names (a chunk naming no
//      class, or a selection that is not complete, counts as impacted),
// and skips every passed chunk the range does not impact. A skipped chunk is carried (restart-carry.json, with the SHA it
// passed at): the next restart passes --carry, and a carried chunk that its recut did not run stays skipped until a later
// range impacts it.
//
// qualification-plan-restart (--stopped-run-directory <dir> | --seed <stopped-run seed.json>) --old-sha <sha> --new-sha <sha>
//   --output-directory <empty dir> [--carry <restart-carry.json>] [--impacted <impacted-classes json>] [--repo <dir>]
//   [--source-candidate-id <id>]
// The stopped run is read through export-nightly-stopped-run-seed (StoppedSeedFiles.Export, then Read): its chunks carry
// suite, chunk id, classes and completed, its failedTests the failed chunks; chunk durations come from the run directory's
// <suite>-<chunk>.trx Times (else .timing.json). Without --impacted the selector runs in-process on --repo (default: the
// current directory). Outputs in the output directory: restart-selection.json (an -ImpactSelectionPath document, mode
// restart: RcImpactSelection reads its run and skip rows), prior-failures-seed.json (the exported seed, printed with its
// SHA256 for -PriorFailuresDigest), restart-carry.json and restart-summary.txt (also printed). Exit 0 planned, 1 refused
// (one stderr line: the new SHA does not descend from the old one, the stopped run is not recognisable or is not pinned at
// --old-sha, the carry belongs to another pin, the selection refuses), 2 usage. Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;

namespace Antiphon.Nightly
{
    /// <summary>The qualification-plan-restart command.</summary>
    public static class QualificationRestart
    {
        public const string Command = "qualification-plan-restart";
        public const string SelectionFile = "restart-selection.json";
        public const string CarryFile = "restart-carry.json";
        public const string SeedFile = "prior-failures-seed.json";
        public const string SummaryFile = "restart-summary.txt";
        public const string CarryFormat = "antiphon-qualification-restart-carry-v1";

        public const string Usage = Command + " (--stopped-run-directory <dir> | --seed <seed.json>) --old-sha <sha> --new-sha <sha>"
            + " --output-directory <dir> [--carry <restart-carry.json>] [--impacted <impacted-classes.json>] [--repo <dir>] [--source-candidate-id <id>]";

        private static readonly string[] Flags =
            { "--stopped-run-directory", "--seed", "--old-sha", "--new-sha", "--output-directory", "--carry", "--impacted", "--repo", "--source-candidate-id" };

        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        private sealed class Row
        {
            public string Suite = "", Chunk = "", Why = "", PassedSha = "", UnrunReason = "";
            public string[] Classes = Array.Empty<string>();
            public double? Seconds;
        }

        /// <summary>One plan; rest is the argv after the command name. A malformed line throws NightlyUsageException.</summary>
        public static int Run(IReadOnlyList<string> rest, TextWriter output, TextWriter error, NightlyGit git = null)
        {
            var flags = NightlyArgs.Parse(rest, Flags, Array.Empty<string>());
            var runDirectory = flags.Value("--stopped-run-directory", "");
            var seedPath = flags.Value("--seed", "");
            if (runDirectory.Length == 0 && seedPath.Length == 0) throw new NightlyUsageException(Command + " needs --stopped-run-directory or --seed");
            var oldRef = flags.Required("--old-sha");
            var newRef = flags.Required("--new-sha");
            var outDir = Path.GetFullPath(flags.Required("--output-directory"));
            var repo = Path.GetFullPath(flags.Value("--repo", Directory.GetCurrentDirectory()));
            try
            {
                git = git ?? NightlyNativeGit.Run;
                var oldSha = Resolve(git, repo, oldRef);
                var newSha = Resolve(git, repo, newRef);
                var ancestry = git(repo, new[] { "merge-base", "--is-ancestor", oldSha, newSha });
                if (ancestry.ExitCode == 1) throw new NightlyRefusal("restart-not-descendant: " + newSha + " does not descend from " + oldSha);
                if (ancestry.ExitCode != 0) throw new NightlyRefusal("restart-git-failed: " + ancestry.Output.Trim());
                if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any()) throw new NightlyRefusal("restart-output-not-empty: " + outDir);

                var impactPath = flags.Value("--impacted", "");
                var impact = RcImpactSelection.Plan(new TextSelector(impactPath.Length > 0 ? File.ReadAllText(impactPath, Encoding.UTF8) : Impacted(repo, oldSha, newSha)));
                var carry = flags.Has("--carry") ? ReadCarry(flags.Value("--carry", ""), oldSha) : new List<Row>();

                Directory.CreateDirectory(outDir);
                object seed;
                try
                {
                    seed = seedPath.Length > 0 ? StoppedSeedFiles.Read(seedPath, "") : null;
                    if (runDirectory.Length > 0)
                    {
                        // When both inputs are supplied, bind the directory to the seed's identity and export its current evidence.
                        seedPath = Path.Combine(outDir, SeedFile);
                        StoppedSeedFiles.Export(runDirectory, seedPath, PsValue.Str(PsValue.Prop(seed, "sourceRunId")),
                            seed == null ? flags.Value("--source-candidate-id", "") : PsValue.Str(PsValue.Prop(seed, "sourceCandidateId")),
                            PsValue.Str(PsValue.Prop(seed, "sourceSha")), "");
                        seed = StoppedSeedFiles.Read(seedPath, "");
                    }
                }
                catch (NightlyRefusal e) { throw new NightlyRefusal("restart-stopped-run-unrecognised: " + e.Message); }
                var pin = PsValue.Str(PsValue.Prop(seed, "sourceSha"));
                if (!string.Equals(pin, oldSha, StringComparison.OrdinalIgnoreCase))
                    throw new NightlyRefusal("restart-pin-mismatch: the stopped run is pinned at " + pin + ", not --old-sha " + oldSha);

                var rows = Classify(seed, impact, carry, oldSha);
                if (runDirectory.Length > 0) foreach (var row in rows) row.Seconds = Duration(runDirectory, row.Suite, row.Chunk);
                Write(output, outDir, seed, seedPath, impact, rows, oldSha, newSha);
                return 0;
            }
            catch (Exception e) when (e is NightlyRefusal || e is IOException || e is UnauthorizedAccessException)
            {
                error.WriteLine(Command + ": " + e.Message);
                return 1;
            }
        }

        // Restart decisions, first matching row wins. Directory exports and replay use the same seed fields.
        // TRX                Timing (primary, else bound sibling) / summary            Carry       Verdict
        // Failed method      any                                                      any         failed
        // any                bound timeout or last failure in a closed summary        any         failed
        // any                conflicting terminal identity                            any         unrun + reason
        // Completed          no terminal verdict (missing/torn summary or no failure) any         own pass credit
        // Incomplete/absent  no terminal verdict                                      matching    carry pass credit
        // Incomplete/absent  no terminal verdict                                      absent      unrun
        // Closure and attribution use the full summary regardless of member order. Impact turns pass credit into a rerun.
        private static List<Row> Classify(object seed, RcImpactPlan impact, List<Row> carry, string oldSha)
        {
            var failed = new HashSet<string>(PsValue.AsArray(PsValue.Prop(seed, "failedTests"))
                .Select(t => PsValue.Str(PsValue.Prop(t, "suite")) + "/" + PsValue.Str(PsValue.Prop(t, "chunk"))), StringComparer.Ordinal);
            var impacted = new HashSet<string>(impact.Entries.Select(e => RcImpactSelection.SimpleName(e.Class)), StringComparer.Ordinal);
            bool Hit(Row row) => impact.Whole || row.Classes.Length == 0 || row.Classes.Any(c => impacted.Contains(RcImpactSelection.SimpleName(c)));
            var rows = new List<Row>();
            foreach (var chunk in PsValue.AsArray(PsValue.Prop(seed, "chunks")))
            {
                var row = new Row
                {
                    Suite = PsValue.Str(PsValue.Prop(chunk, "suite")), Chunk = PsValue.Str(PsValue.Prop(chunk, "chunk")),
                    Classes = PsValue.AsArray(PsValue.Prop(chunk, "classes")).Select(PsValue.Str).Where(c => c.Length > 0).ToArray(),
                };
                var key = row.Suite + "/" + row.Chunk;
                var terminal = PsValue.Str(PsValue.Prop(chunk, "restartVerdict"));
                if (failed.Contains(key) || terminal == "failed") row.Why = "failed";
                else if (terminal.Length > 0)
                {
                    row.Why = "unrun";
                    row.UnrunReason = terminal;
                }
                else if (PsValue.IsTrue(PsValue.Prop(chunk, "completed")))
                {
                    if (Hit(row)) row.Why = "impacted";
                    else row.PassedSha = oldSha;
                }
                else
                {
                    var carried = CarryMatch(carry, row);
                    if (carried == null) row.Why = "unrun";
                    else if (Hit(row)) row.Why = "impacted";
                    else row.PassedSha = carried.PassedSha;
                }
                rows.Add(row);
            }
            return rows;
        }

        // The carried entry an unrun chunk is: one of its suite whose classes hold every class of the chunk (by simple name),
        // the same id preferred; a chunk naming no class matches only its own id.
        private static Row CarryMatch(List<Row> carry, Row row)
        {
            var mine = carry.Where(c => string.Equals(c.Suite, row.Suite, StringComparison.OrdinalIgnoreCase)).ToList();
            var same = mine.FirstOrDefault(c => string.Equals(c.Chunk, row.Chunk, StringComparison.Ordinal));
            if (row.Classes.Length == 0) return same;
            var names = new HashSet<string>(mine.SelectMany(c => c.Classes).Select(RcImpactSelection.SimpleName), StringComparer.Ordinal);
            if (!row.Classes.All(c => names.Contains(RcImpactSelection.SimpleName(c)))) return null;
            var first = RcImpactSelection.SimpleName(row.Classes[0]);
            return same ?? mine.First(c => c.Classes.Any(k => RcImpactSelection.SimpleName(k) == first));
        }

        private static List<Row> ReadCarry(string path, string oldSha)
        {
            JsonObject carry;
            try { carry = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject; }
            catch (Exception e) when (e is JsonException || e is IOException) { carry = null; }
            if (carry == null || Text(carry["format"]) != CarryFormat || !(carry["chunks"] is JsonArray chunks)) throw new NightlyRefusal("restart-carry-invalid: " + path);
            if (!string.Equals(Text(carry["sha"]), oldSha, StringComparison.OrdinalIgnoreCase))
                throw new NightlyRefusal("restart-carry-pin-mismatch: the carry is for " + Text(carry["sha"]) + ", the stopped run is pinned at " + oldSha);
            return chunks.OfType<JsonObject>().Select(c => new Row
            {
                Suite = Text(c["suite"]), Chunk = Text(c["chunk"]), PassedSha = Text(c["passedSha"]),
                Classes = (c["classes"] as JsonArray ?? new JsonArray()).Select(Text).Where(t => t.Length > 0).ToArray(),
            }).ToList();
        }

        private static void Write(TextWriter output, string outDir, object seed, string seedPath, RcImpactPlan impact, List<Row> rows, string oldSha, string newSha)
        {
            string[] order = { "failed", "unrun", "impacted" };
            var run = order.SelectMany(why => rows.Where(r => r.Why == why)).ToList();
            var skip = rows.Where(r => r.Why.Length == 0).ToList();
            JsonArray Rows(IEnumerable<Row> list, bool skipped) => new JsonArray(list.Select(r =>
            {
                var o = new JsonObject { ["suite"] = r.Suite, ["chunk"] = r.Chunk, ["classes"] = new JsonArray(r.Classes.Select(c => (JsonNode)c).ToArray()) };
                o[skipped ? "passedSha" : "why"] = skipped ? r.PassedSha : r.Why;
                return (JsonNode)o;
            }).ToArray());
            var runId = PsValue.Str(PsValue.Prop(seed, "sourceRunId"));
            var candidate = PsValue.Str(PsValue.Prop(seed, "sourceCandidateId"));
            var selection = new JsonObject
            {
                ["ok"] = true, ["mode"] = "restart", ["schema"] = 1, ["complete"] = true, ["oldSha"] = oldSha, ["newSha"] = newSha,
                ["sourceRunId"] = runId, ["classes"] = new JsonArray(), ["filters"] = new JsonArray(), ["owed"] = new JsonArray(),
                ["restart"] = new JsonObject { ["run"] = Rows(run, false), ["skip"] = Rows(skip, true) },
            };
            var carry = new JsonObject { ["format"] = CarryFormat, ["sha"] = newSha, ["sourceRunId"] = runId, ["chunks"] = Rows(skip, true) };
            var indented = new JsonSerializerOptions { WriteIndented = true };
            var selectionPath = Path.Combine(outDir, SelectionFile);
            var carryPath = Path.Combine(outDir, CarryFile);
            File.WriteAllText(selectionPath, selection.ToJsonString(indented), Utf8);
            File.WriteAllText(carryPath, carry.ToJsonString(indented), Utf8);

            var known = rows.Where(r => r.Seconds.HasValue).Select(r => r.Seconds.Value).ToList();
            var mean = known.Count > 0 ? known.Average() : (double?)null;
            var measured = run.Where(r => r.Seconds.HasValue).ToList();
            var guessed = run.Count - measured.Count;
            var estimate = mean.HasValue
                ? TimeSpan.FromSeconds(measured.Sum(r => r.Seconds.Value) + guessed * mean.Value).ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture)
                    + " (" + measured.Count + " from the stopped run's TRX, " + guessed + " at its mean " + mean.Value.ToString("0", CultureInfo.InvariantCulture) + " s)"
                : "unknown (no chunk durations read)";
            var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(seedPath))).ToLowerInvariant();
            var lines = new List<string>
            {
                "RESTART stopped=" + runId + " old=" + oldSha + " new=" + newSha,
                "COUNTS failed=" + run.Count(r => r.Why == "failed") + " unrun=" + run.Count(r => r.Why == "unrun") + " impacted-passed=" + run.Count(r => r.Why == "impacted")
                    + " skipped-passed=" + skip.Count + " carried=" + skip.Count(r => !string.Equals(r.PassedSha, oldSha, StringComparison.OrdinalIgnoreCase)),
                "ESTIMATE run=" + run.Count + " chunks " + estimate,
                "IMPACT whole=" + (impact.Whole ? "true" : "false") + " classes=" + impact.Classes.Length
                    + (impact.IncompleteReasons.Length > 0 ? " reasons=" + string.Join(",", impact.IncompleteReasons) : "")
                    + (impact.SolutionRule.Length > 0 ? " solution=" + impact.SolutionRule : ""),
                "SELECTION " + selectionPath,
                "PRIOR-FAILURES " + seedPath + " SHA256 " + digest,
                "CARRY " + carryPath,
                "LAUNCH -SelectionMode Impact -ImpactSelectionPath " + selectionPath + " -PriorFailuresPath " + seedPath + " -PriorFailuresDigest " + digest
                    + " -AcceptCrossCandidateSeed -SeedSourceCandidateId " + candidate,
            };
            lines.InsertRange(2, run.Where(r => r.UnrunReason.Length > 0)
                .Select(r => "UNRUN " + r.Suite + "/" + r.Chunk + " reason=" + r.UnrunReason));
            File.WriteAllText(Path.Combine(outDir, SummaryFile), string.Join("\n", lines) + "\n", Utf8);
            foreach (var line in lines) output.WriteLine(line);
        }

        // A chunk's wall seconds: its TRX Times start..finish, else its timing record's startedAt..completedAt; null when unread.
        private static double? Duration(string runDirectory, string suite, string chunk)
        {
            try
            {
                var trx = Path.Combine(runDirectory, suite + "-" + chunk + ".trx");
                if (File.Exists(trx))
                {
                    var xml = new XmlDocument { XmlResolver = null };
                    using (var reader = XmlReader.Create(trx, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })) xml.Load(reader);
                    if (xml.SelectSingleNode("//*[local-name()='Times']") is XmlElement times && Span(times.GetAttribute("start"), times.GetAttribute("finish")) is double s) return s;
                }
                var timing = Path.Combine(runDirectory, suite + "-" + chunk + ".timing.json");
                if (File.Exists(timing) && JsonNode.Parse(File.ReadAllText(timing)) is JsonObject record) return Span(Text(record["startedAt"]), Text(record["completedAt"]));
            }
            catch (Exception e) when (e is IOException || e is XmlException || e is JsonException || e is UnauthorizedAccessException) { }
            return null;
        }

        private static double? Span(string start, string finish) =>
            DateTimeOffset.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var a)
            && DateTimeOffset.TryParse(finish, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var b) && b >= a
                ? (b - a).TotalSeconds : (double?)null;

        private static string Resolve(NightlyGit git, string repo, string reference)
        {
            var result = git(repo, new[] { "rev-parse", "--verify", "--quiet", reference + "^{commit}" });
            var sha = result.Output.Trim();
            if (result.ExitCode != 0 || sha.Length != 40) throw new NightlyRefusal("restart-sha-unknown: " + reference);
            return sha.ToLowerInvariant();
        }

        // impacted-classes --range old..new --release-uncapped --json, in-process on the repository.
        private static string Impacted(string repo, string oldSha, string newSha)
        {
            var options = ImpactedClassesOptions.Parse(new[] { "--range", oldSha + ".." + newSha, "--release-uncapped", "--json", "--repo", repo }, repo, repo);
            var output = new StringWriter();
            var error = new StringWriter();
            var code = ImpactedClasses.Run(options, NightlyHost.Production(output, error));
            if (code != 0) throw new NightlyRefusal("restart-impact-failed: impacted-classes exit " + code + " " + error.ToString().Trim().Split('\n')[0]);
            return output.ToString();
        }

        private static string Text(JsonNode node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text ?? "" : "";

        private sealed class TextSelector : IRcImpactSelector
        {
            private readonly string text;
            public TextSelector(string text) { this.text = text; }
            public string Read() => text;
        }
    }
}
