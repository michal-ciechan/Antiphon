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
// range impacts it. CARD-2741: a skip and carry row also holds "cases", the CaseDigest of the group's planned test UIDs
// (the stopped run's planned manifest); the executor skips only a chunk planning exactly those cases. A passed group whose
// cases are not known runs (unrun, reason cases-unknown), and a carry entry matches only a chunk with its cases.
//
// qualification-plan-restart (--stopped-run-directory <dir> | --seed <stopped-run seed.json>) --old-sha <sha> --new-sha <sha>
//   --output-directory <empty dir> [--carry <restart-carry.json>] [--impacted <impacted-classes json>] [--repo <dir>]
//   [--source-candidate-id <id>] [--release-root <dir>]
// The stopped run is read through export-nightly-stopped-run-seed (StoppedSeedFiles.Export, then Read): its chunks carry
// suite, chunk id, classes and completed, its failedTests the failed chunks; chunk durations come from the run directory's
// <suite>-<chunk>.trx Times (else .timing.json). Without --impacted the selector runs in-process on --repo (default: the
// current directory). Outputs in the output directory: restart-selection.json (an -ImpactSelectionPath document, mode
// restart: RcImpactSelection reads its run and skip rows), prior-failures-seed.json (the exported seed, printed with its
// SHA256 for -PriorFailuresDigest), restart-carry.json and restart-summary.txt (also printed). Exit 0 planned, 1 refused
// (one stderr line: the new SHA does not descend from the old one, the stopped run is not recognisable or is not pinned at
// --old-sha, the selection refuses), 2 usage. Unverified carry never removes work. Plain C#. ASCII only.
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
            + " --output-directory <dir> [--carry <restart-carry.json>] [--impacted <impacted-classes.json>] [--repo <dir>] [--source-candidate-id <id>] [--release-root <dir>]";

        private static readonly string[] Flags =
            { "--stopped-run-directory", "--seed", "--old-sha", "--new-sha", "--output-directory", "--carry", "--impacted", "--repo", "--source-candidate-id", "--release-root" };

        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        private sealed class Row
        {
            public string Suite = "", Chunk = "", Why = "", PassedSha = "", EvidenceReason = "", Cases = "";
            public string[] Classes = Array.Empty<string>();
            public double? Seconds;
        }

        /// <summary>One plan; rest is the argv after the command name. A malformed line throws NightlyUsageException.</summary>
        public static int Run(IReadOnlyList<string> rest, TextWriter output, TextWriter error, NightlyGit git = null) =>
            Run(rest, output, error, git, RcImpactCredit.ProvenPasses);

        internal sealed record PassProof(string SourceRunId, IReadOnlyDictionary<(string Suite, string Cases), RcRestartChunk> Inherited,
            Action<string, string, string> VerifyFresh);
        internal delegate PassProof LoadPasses(string repo, string release, string log, object seed);

        internal static int Run(IReadOnlyList<string> rest, TextWriter output, TextWriter error, NightlyGit git, LoadPasses load)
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
                Directory.CreateDirectory(outDir);
                object seed;
                IReadOnlyDictionary<string, double> durations = null;
                IReadOnlyDictionary<string, string> cases = null;
                try
                {
                    var supplied = seedPath.Length == 0 ? null : StoppedSeedFiles.Read(seedPath, "");
                    if (runDirectory.Length > 0)
                    {
                        seedPath = Path.Combine(outDir, SeedFile);
                        var candidate = flags.Value("--source-candidate-id", "");
                        StoppedSeedFiles.Export(runDirectory, seedPath, "", candidate, "", "", out durations, out cases);
                        seed = StoppedSeedFiles.Read(seedPath, "");
                        if (supplied != null && new[] { "sourceRunId", "sourceCandidateId", "sourceSha" }
                            .Any(field => !string.Equals(PsValue.Str(PsValue.Prop(seed, field)), PsValue.Str(PsValue.Prop(supplied, field)), StringComparison.Ordinal)))
                            throw new NightlyRefusal("restart-seed-source-mismatch");
                    }
                    else seed = supplied;
                }
                catch (NightlyRefusal e) { throw new NightlyRefusal("restart-stopped-run-unrecognised: " + e.Message); }
                var pin = PsValue.Str(PsValue.Prop(seed, "sourceSha"));
                if (!string.Equals(pin, oldSha, StringComparison.OrdinalIgnoreCase))
                    throw new NightlyRefusal("restart-pin-mismatch: the stopped run is pinned at " + pin + ", not --old-sha " + oldSha);

                // Load one attempt even on the first restart. A broken attempt cannot prove
                // any skips. A bad terminal result withholds just that group's fresh pass.
                PassProof proof = null;
                if (runDirectory.Length > 0 && !impact.Whole)
                {
                    try { proof = load(repo, flags.Value("--release-root", ""), runDirectory, seed); }
                    catch (Exception e) when (e is not OutOfMemoryException) { proof = null; }
                }
                var carry = flags.Has("--carry") && proof != null ? ReadCarry(flags.Value("--carry", ""), oldSha, proof) : null;
                bool Fresh(string suite, string chunk, string digest)
                {
                    if (proof == null) return false;
                    try { proof.VerifyFresh(suite, chunk, digest); return true; }
                    catch (Exception e) when (e is not OutOfMemoryException) { return false; }
                }
                var rows = Classify(seed, impact, carry, oldSha, runDirectory.Length > 0, cases, Fresh);
                foreach (var row in rows)
                    if (durations != null && durations.TryGetValue(row.Suite + "/" + row.Chunk, out var seconds)) row.Seconds = seconds;
                Write(output, outDir, seed, seedPath, impact, rows, oldSha, newSha);
                return 0;
            }
            catch (Exception e) when (e is NightlyRefusal || e is IOException || e is UnauthorizedAccessException)
            {
                error.WriteLine(Command + ": " + e.Message);
                return 1;
            }
        }

        // The stopped run's chunks: failed (any failed test), passed (completed, no failure) and unrun (the rest).
        private static List<Row> Classify(object seed, RcImpactPlan impact,
            IReadOnlyDictionary<(string Suite, string Cases), RcRestartChunk> carry, string oldSha, bool rawEvidence,
            IReadOnlyDictionary<string, string> cases, Func<string, string, string, bool> fresh)
        {
            var failed = new HashSet<string>(PsValue.AsArray(PsValue.Prop(seed, "failedTests"))
                .Select(t => PsValue.Str(PsValue.Prop(t, "suite")) + "/" + PsValue.Str(PsValue.Prop(t, "chunk"))), StringComparer.Ordinal);
            var impacted = new HashSet<string>(impact.Entries.Select(e => RcImpactSelection.SimpleName(e.Class)), StringComparer.Ordinal);
            var rows = new List<Row>();
            foreach (var chunk in PsValue.AsArray(PsValue.Prop(seed, "chunks")))
            {
                var row = new Row
                {
                    Suite = PsValue.Str(PsValue.Prop(chunk, "suite")), Chunk = PsValue.Str(PsValue.Prop(chunk, "chunk")),
                    Classes = PsValue.AsArray(PsValue.Prop(chunk, "classes")).Select(PsValue.Str).Where(c => c.Length > 0).ToArray(),
                };
                var key = row.Suite + "/" + row.Chunk;
                bool Hit(string[] classes) => impact.Whole || impact.WholeSuites.Contains(row.Suite)
                    || classes.Length == 0 || RcImpactSelectedClass.Holds(impacted, classes);
                row.Cases = cases != null && cases.TryGetValue(key, out var digest) ? digest : "";
                var evidence = PsValue.Prop(chunk, "verdict");
                var state = PsValue.Str(PsValue.Prop(evidence, "state"));
                var complete = PsValue.IsTrue(PsValue.Prop(chunk, "completed"));
                var started = PsValue.IsTrue(PsValue.Prop(chunk, "started"));
                row.EvidenceReason = PsValue.Str(PsValue.Prop(evidence, "reason"));
                if (state == ChunkEvidenceResolver.Failed || failed.Contains(key)) row.Why = "failed";
                else if (state == ChunkEvidenceResolver.Passed || rawEvidence && state.Length == 0 && complete)
                {
                    if (Hit(row.Classes)) row.Why = "impacted";
                    else if (row.Cases.Length == 0) (row.Why, row.EvidenceReason) = ("unrun", "cases-unknown");
                    else if (!fresh(row.Suite, row.Chunk, row.Cases)) (row.Why, row.EvidenceReason) = ("unrun", "pass-unverified");
                    else row.PassedSha = oldSha;
                }
                else if (state == ChunkEvidenceResolver.Unrun)
                    row.Why = "unrun";
                else
                {
                    var carried = carry?.GetValueOrDefault((row.Suite, row.Cases));
                    if (!rawEvidence && state.Length == 0)
                    {
                        row.Why = "unrun";
                        if (complete || started || carried != null) row.EvidenceReason = "seed-credit-unverified";
                    }
                    else if (carried == null || started || row.Classes.Length > 0 &&
                        !new HashSet<string>(carried.Classes, StringComparer.Ordinal).SetEquals(row.Classes)) row.Why = "unrun";
                    else if (Hit(carried.Classes)) row.Why = "impacted";
                    else
                    {
                        row.Classes = carried.Classes;
                        row.PassedSha = carried.PassedSha;
                    }
                }
                rows.Add(row);
            }
            return rows;
        }

        // --carry can request a subset of the skips proved by the stopped attempt. A second
        // request for the same case set invalidates that key regardless of order or content.
        private static Dictionary<(string, string), RcRestartChunk> ReadCarry(string path, string oldSha, PassProof proof)
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject carry || Text(carry["format"]) != CarryFormat
                    || Text(carry["sha"]) != oldSha || carry["chunks"] is not JsonArray { Count: > 0 } chunks) return null;
                if (proof.SourceRunId != Text(carry["sourceRunId"])) return null;
                var accepted = new Dictionary<(string, string), RcRestartChunk>();
                foreach (var item in chunks.OfType<JsonObject>())
                {
                    var key = (Text(item["suite"]), Text(item["cases"]));
                    if (!proof.Inherited.TryGetValue(key, out var pass)) continue;
                    if (!accepted.TryAdd(key, pass) || Text(item["chunk"]) != pass.Chunk || Text(item["passedSha"]) != pass.PassedSha
                        || item["classes"] is not JsonArray classes || !classes.Select(Text).SequenceEqual(pass.Classes))
                        accepted[key] = null;
                }
                return accepted;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        }

        internal static (string Selection, string Carry) Replay(object seed, RcImpactPlan impact,
            PassProof proof, RcRestartSet requested,
            string oldSha, string newSha, IReadOnlyDictionary<string, string> cases)
        {
            // Declining either kind of credit is safe. Verify every claimed fresh pass
            // here, including in the read-only preflight before dispatch.
            var declined = requested.Run.Where(row => row.Unrun).Select(row => (row.Suite, row.Chunk)).ToHashSet();
            var carry = proof.Inherited.ToDictionary();
            foreach (var (suite, chunk) in declined)
                if (cases.TryGetValue(suite + "/" + chunk, out var digest)) carry.Remove((suite, digest));
            bool Fresh(string suite, string chunk, string digest)
            {
                if (declined.Contains((suite, chunk))) return false;
                proof.VerifyFresh(suite, chunk, digest);
                return true;
            }
            var rendered = Render(seed, Classify(seed, impact, carry, oldSha, rawEvidence: true, cases, Fresh), impact, oldSha, newSha);
            return (rendered.Selection, rendered.Carry);
        }

        private static (string Selection, string Carry, List<Row> Run, List<Row> Skip) Render(object seed, List<Row> rows, RcImpactPlan impact, string oldSha, string newSha)
        {
            string[] order = { "failed", "unrun", "impacted" };
            var run = order.SelectMany(why => rows.Where(r => r.Why == why)).ToList();
            var skip = rows.Where(r => r.Why.Length == 0).ToList();
            JsonArray Rows(IEnumerable<Row> list, bool skipped) => new JsonArray(list.Select(r =>
            {
                var o = new JsonObject { ["suite"] = r.Suite, ["chunk"] = r.Chunk, ["classes"] = new JsonArray(r.Classes.Select(c => (JsonNode)c).ToArray()) };
                o[skipped ? "passedSha" : "why"] = skipped ? r.PassedSha : r.Why;
                if (skipped) o["cases"] = r.Cases;
                return (JsonNode)o;
            }).ToArray());
            var runId = PsValue.Str(PsValue.Prop(seed, "sourceRunId"));
            var selection = new JsonObject
            {
                ["ok"] = true, ["mode"] = "restart", ["schema"] = 1, ["complete"] = true, ["oldSha"] = oldSha, ["newSha"] = newSha,
                ["sourceRunId"] = runId, ["classes"] = new JsonArray(), ["filters"] = new JsonArray(), ["owed"] = new JsonArray(),
                ["restart"] = new JsonObject { ["run"] = Rows(run, false), ["skip"] = Rows(skip, true) },
            };
            if (impact.WholeSuites.Length > 0) selection["wholeSuites"] = new JsonArray(impact.WholeSuites.Select(s => (JsonNode)s).ToArray());
            // Bind current obligations as well as old case identities. A regrouped class must run even if its UIDs match a skip.
            if (impact.DeclaredOwners)
            {
                selection["ownership"] = RcImpactSelection.Ownership;
                selection["classes"] = new JsonArray(impact.Entries.Select(e => (JsonNode)new JsonObject
                    { ["class"] = e.Class, ["project"] = e.Project }).ToArray());
            }
            var carry = new JsonObject { ["format"] = CarryFormat, ["sha"] = newSha, ["sourceRunId"] = runId, ["chunks"] = Rows(skip, true) };
            var indented = new JsonSerializerOptions { WriteIndented = true };
            return (selection.ToJsonString(indented), carry.ToJsonString(indented), run, skip);
        }

        private static void Write(TextWriter output, string outDir, object seed, string seedPath, RcImpactPlan impact, List<Row> rows, string oldSha, string newSha)
        {
            var (selection, carry, run, skip) = Render(seed, rows, impact, oldSha, newSha);
            var runId = PsValue.Str(PsValue.Prop(seed, "sourceRunId"));
            var candidate = PsValue.Str(PsValue.Prop(seed, "sourceCandidateId"));
            var selectionPath = Path.Combine(outDir, SelectionFile);
            var carryPath = Path.Combine(outDir, CarryFile);
            File.WriteAllText(selectionPath, selection, Utf8);
            File.WriteAllText(carryPath, carry, Utf8);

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
            lines.InsertRange(2, run.Where(row => row.EvidenceReason.Length > 0)
                .OrderBy(row => row.Suite, StringComparer.Ordinal).ThenBy(row => row.Chunk, StringComparer.Ordinal)
                .Select(row => "EVIDENCE " + row.Suite + "/" + row.Chunk + " verdict=" + row.Why.ToUpperInvariant()
                    + " reason=" + row.EvidenceReason));
            File.WriteAllText(Path.Combine(outDir, SummaryFile), string.Join("\n", lines) + "\n", Utf8);
            foreach (var line in lines) output.WriteLine(line);
        }

        private static string Resolve(NightlyGit git, string repo, string reference)
        {
            var result = git(repo, new[] { "rev-parse", "--verify", "--quiet", reference + "^{commit}" });
            var sha = result.Output.Trim();
            if (result.ExitCode != 0 || sha.Length != 40) throw new NightlyRefusal("restart-sha-unknown: " + reference);
            return sha.ToLowerInvariant();
        }

        // impacted-classes --range old..new --release-uncapped --json, in-process on the repository.
        internal static string Impacted(string repo, string oldSha, string newSha, IReadOnlyDictionary<string, string> inputs = null, NightlyGit git = null)
        {
            var options = ImpactedClassesOptions.Parse(new[] { "--range", oldSha + ".." + newSha, "--release-uncapped", "--json", "--repo", repo }, repo, repo);
            options.PinnedInputs = inputs;
            options.RangeGit = git;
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
