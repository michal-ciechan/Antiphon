#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml;

namespace Antiphon.Nightly
{
    // Evidence                                      Verdict / summary reason
    // No current inputs                              Untouched (carry eligible)
    // Conflicting ownership, or inconsistent seal    UNRUN / attempt-ambiguous
    // Changed file or candidate membership           UNRUN / evidence-changed
    // Open attempt or active execution               UNRUN / launch-incomplete
    // Later launch without a result                  UNRUN / launch-without-current-trx
    // Bound terminal timeout / failure               FAILED / current-timeout or current-failure
    // Attributable closed TRX with failing rows      FAILED (including short TRXs)
    // Attributable green, missing discovery/count    UNRUN / discovery-unverified or short-trx
    // Incremental green, no matching journal row     UNRUN / incremental-result-not-journaled
    // Exact, current, closed green                   PASSED (apply impact afterwards)
    internal sealed class ChunkEvidenceResolver
    {
        internal const string Untouched = "untouched", Unrun = "unrun", Failed = "failed", Passed = "passed";
        private static readonly string[] Failures = { "Failed", "Error", "Timeout", "Aborted" };
        private static readonly string[] RanToEnd = { "Completed", "Passed", "Failed" };

        internal sealed record Verdict(string State, string Reason = "", string Unfinished = "", bool Portable = false,
            DateTimeOffset? Last = null, double? Seconds = null, string[] Classes = null, TrxIdentity[] Methods = null,
            bool Completed = false, DateTimeOffset? Observed = null);

        private sealed record Result(string Path, string Digest, DateTimeOffset? Start, DateTimeOffset? Finish,
            string Outcome, TrxIdentity[] Rows, bool Complete, string Unfinished);
        private sealed record Binding(string Path, string Digest, string Attempt, bool Failed, bool Complete);

        private readonly string root, timingRoot, runId, sourceSha;
        private readonly DateTimeOffset? runStart, runEnd;
        private readonly Func<string, string, (string Text, string Digest)> read;
        private readonly Dictionary<string, string[]> alternates;
        private readonly Dictionary<string, List<Binding>> bindings = new(StringComparer.Ordinal);
        private readonly Dictionary<string, JsonElement> journal;
        private readonly Dictionary<string, string> incremental;
        private readonly bool incrementalRun;
        private readonly List<JsonElement> active = new();

        internal ChunkEvidenceResolver(string root, string timingRoot, string runId, string sourceSha,
            DateTimeOffset? runStart, DateTimeOffset? runEnd, IEnumerable<HistoryWalkFile> files,
            Func<string, string, (string Text, string Digest)> read)
        {
            this.root = root;
            this.timingRoot = timingRoot;
            this.runId = runId;
            this.sourceSha = sourceSha;
            this.runStart = runStart;
            this.runEnd = runEnd ?? DateTimeOffset.UtcNow;
            this.read = read;
            alternates = IndexAlternates(root, files);
            foreach (var directory in EvidenceDirectories(root, timingRoot))
            {
                if (directory != Path.Combine(root, "timing"))
                    active.Add(ReadJson(Path.Combine(directory, "active-chunk.json"), null));
                IndexManifest(directory);
            }
            if (runEnd.HasValue) IndexSummary();
            var planPath = Path.Combine(root, "incremental-plan.json");
            var plan = ReadJson(planPath, null, out var planDigest);
            var expectedDigest = read(planPath + ".sha256", null).Text?.Trim();
            var journalText = read(Path.Combine(root, "incremental-launches.jsonl"), null).Text;
            incrementalRun = plan.ValueKind != JsonValueKind.Undefined || expectedDigest != null || journalText != null
                || Path.GetFileName(root).StartsWith("incremental-tests-", StringComparison.Ordinal);
            journal = JournalRows(journalText);
            if (planDigest != null && planDigest == expectedDigest && Text(plan, "format") == RcIncrementalCut.PlanFormat
                && Text(plan, "candidateSha") == sourceSha)
                incremental = Items(plan, "entries").Where(row => Text(row, "decision") == "execute")
                    .GroupBy(row => Text(row, "chunk"), StringComparer.Ordinal)
                    .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => Text(group.Single(), "contentDigest"), StringComparer.Ordinal);
        }

        internal Verdict Resolve(string suite, string chunk, string attempt, string planDigest, string assemblyDigest, string[] plannedIds, string[] classes)
        {
            var key = suite + "/" + chunk;
            var stem = suite + "-" + chunk;
            var trxName = stem + ".trx";
            var rootTrx = Path.Combine(root, trxName);
            var timing = ReadJson(Path.Combine(root, stem + ".timing.json"), key);
            var rootTiming = timing;
            var sibling = timingRoot == null ? default : ReadJson(Path.Combine(timingRoot, stem + ".timing.json"), key);
            var started = Time(timing, "startedAt");
            var siblingStart = Time(sibling, "startedAt");
            if (siblingStart.HasValue && (!started.HasValue || siblingStart > started
                || siblingStart == started && Time(sibling, "lastPhaseUtc") > Time(timing, "lastPhaseUtc")))
            {
                timing = sibling;
                started = siblingStart;
            }
            var completed = Time(timing, "completedAt");
            var observed = new[] { started, completed, Time(timing, "lastPhaseUtc") }.Max();
            var marked = ReadJson(Path.Combine(root, stem + ChunkAttempt.FileSuffix), key);
            var hasMarker = marked.ValueKind != JsonValueKind.Undefined;
            var hasTiming = timing.ValueKind != JsonValueKind.Undefined;
            var candidates = new Dictionary<string, Result>(StringComparer.Ordinal);
            bool IsActive(JsonElement record) => Text(record, "state") == "Active" && Identity(record, suite, chunk, attempt)
                && Text(record, "sourceDigest") == sourceSha;
            var running = active.Where(IsActive).ToArray();
            var expectedCount = DiscoveryCount(stem, key, assemblyDigest, plannedIds);
            var myBindings = bindings.TryGetValue(key, out var entries) ? entries : new List<Binding>();
            var known = alternates.TryGetValue(trxName, out var paths) ? paths : Array.Empty<string>();
            foreach (var path in known.Append(rootTrx).Concat(myBindings.Select(b => b.Path)).Distinct(StringComparer.Ordinal))
            {
                var (text, digest) = read(path, key);
                if (text == null) continue;
                try { candidates.Add(path, ParseTrx(path, digest, text, expectedCount)); }
                catch (XmlException) { candidates.Add(path, new(path, digest, null, null, "", Array.Empty<TrxIdentity>(), false, "trx-unreadable")); }
            }

            Verdict Gap(string reason, string unfinished = null, DateTimeOffset? last = null) =>
                new(Unrun, reason, unfinished ?? reason, true, last ?? started, Observed: observed);
            Verdict Broken(string reason) => new(Failed, reason, Portable: true, Last: Time(marked, "finishedAt")
                ?? Time(timing, "lastPhaseUtc") ?? started, Observed: observed);

            if ((rootTiming.ValueKind != JsonValueKind.Undefined && !TimingIdentity(rootTiming, suite, chunk, attempt))
                || (sibling.ValueKind != JsonValueKind.Undefined && !TimingIdentity(sibling, suite, chunk, attempt)))
                return Gap("attempt-ambiguous", "timing-identity");
            if (running.Length > 0) return Gap(running.All(pointer => Text(pointer, "planDigest") == planDigest)
                ? "launch-incomplete" : "attempt-ambiguous");
            if (hasMarker && !ChunkAttempt.Binds(marked, runId, sourceSha, attempt, suite, chunk, trxName)) return Gap("attempt-ambiguous");
            if (hasMarker && Time(marked, "finishedAt") == null)
                return Gap(Has(marked, "finishedAt") ? "attempt-ambiguous" : "launch-incomplete", last: Time(marked, "startedAt"));
            var phase = Text(timing, "lastPhase");
            var timingCurrent = Identity(timing, suite, chunk, attempt);
            candidates.TryGetValue(rootTrx, out var result);
            var bound = false;
            var overridden = false;
            if (hasMarker)
            {
                var launchStart = Time(marked, "startedAt");
                var launchEnd = Time(marked, "finishedAt");
                if (started > launchStart) return Gap("launch-without-current-trx");
                if (launchStart < runStart || launchEnd > runEnd || launchEnd < launchStart) return Gap("attempt-ambiguous");
                var digest = Text(marked, "trxDigest");
                if (!ChunkAttempt.HasSeal(marked)) return Gap("attempt-ambiguous");
                if (digest.Length == 0) result = null;
                else if (result?.Digest != digest || digest == Text(marked, "baselineDigest") || result.Start < launchStart
                    || result.Finish < launchStart || result.Finish > launchEnd) return Gap("attempt-ambiguous");
                if (candidates.Values.Any(other => other.Path != rootTrx && !(other.Finish <= launchStart))) return Gap("attempt-ambiguous");
                var outcome = Text(marked, "outcome");
                if (outcome == "timeout") return Broken("current-timeout");
                if (outcome == "failed" && (result == null || result.Rows.Length == 0)) return Broken("current-failure");
                if (outcome != "passed" && outcome != "failed" && outcome != "incomplete") return Gap("attempt-ambiguous");
                if (result == null) return Gap("launch-without-current-trx", last: launchStart);
                bound = true;
            }
            else
            {
                var boundRows = myBindings.Where(b => b.Attempt == attempt).GroupBy(b => (b.Path, b.Digest)).Select(group => group.First()).ToArray();
                if (boundRows.Length > 1) return Gap("attempt-ambiguous");
                if (boundRows.Length == 1)
                {
                    var b = boundRows[0];
                    if (!candidates.TryGetValue(b.Path, out var selected) || b.Digest != selected.Digest
                        || candidates.Values.Any(other => other.Path != b.Path && !(other.Finish <= selected.Start)))
                        return Gap("attempt-ambiguous");
                    result = selected;
                    bound = true;
                    overridden = b.Path != rootTrx || candidates.Count != 1;
                }
                else if (candidates.Count > (result == null ? 0 : 1)) return Gap("attempt-ambiguous");
                if (phase == "timeout" && timingCurrent && started.HasValue && (result == null || started > result.Finish))
                    return Broken("current-timeout");
            }
            if (!hasMarker && (phase == "launch" || phase == "crash" || Text(timing, "why") == "launch-failed"))
                return timingCurrent && started.HasValue ? Broken("current-failure") : Gap("launch-incomplete");
            if (!hasMarker && myBindings.Count > 0 && !bound) return Gap("attempt-ambiguous");
            if (result == null)
                return hasTiming || incrementalRun && journal.ContainsKey(key)
                    ? Gap("launch-without-current-trx") : new(Untouched);
            if (started.HasValue && (started > result.Finish || started > result.Start)) return Gap("launch-without-current-trx");
            if (!hasMarker && !bound && phase == "run" && !completed.HasValue) return Gap("launch-incomplete");
            if (classes.Length == 0)
                classes = DispatchSchedule.OrdinalStrings(result.Rows.Select(row => (object)NightlyClassNames.Bare(row.ClassName)).ToList());
            if (result.Rows.Any(row => !classes.Contains(NightlyClassNames.Bare(row.ClassName), StringComparer.Ordinal)))
                throw new NightlyRefusal("seed-trx-class-unplanned");
            // A uniquely attributable open result can identify owed classes, but supplies no terminal methods or credit.
            if (result.Unfinished.Length > 0) return Gap(result.Unfinished, last: result.Finish) with { Classes = classes };
            var finish = result.Finish ?? (bound ? completed : null);
            if (finish == null || runStart == null && started == null || finish < runStart || result.Start < runStart
                || finish > runEnd || finish < result.Start) return Gap("attempt-ambiguous", last: finish);
            var seconds = Span(result.Start, result.Finish) ?? Span(started, completed);
            var methods = result.Rows.Where(row => Failures.Contains(row.Outcome)).ToArray();
            var manifestFailure = !hasMarker && bound && myBindings.Any(b => b.Path == result.Path && b.Digest == result.Digest && b.Failed);
            var sealedFailure = hasMarker && Text(marked, "outcome") == "failed";
            if (methods.Length > 0 || Failures.Contains(result.Outcome) || manifestFailure || sealedFailure)
            {
                var changed = hasMarker || overridden || !result.Complete || methods.Length == 0;
                return new(Failed, changed ? "current-failure" : "", Portable: changed, Last: finish, Seconds: seconds,
                    Classes: classes, Methods: methods, Completed: result.Complete || expectedCount == 0 && methods.Length > 0, Observed: observed);
            }
            if (expectedCount == 0) return Gap("discovery-unverified", last: finish) with { Classes = classes };
            if (!result.Complete || (hasMarker && Text(marked, "outcome") != "passed")
                || !hasMarker && bound && myBindings.Any(b => b.Path == result.Path && b.Digest == result.Digest && !b.Complete))
                return Gap("short-trx", last: finish);
            if (incrementalRun && (incremental == null || !incremental.TryGetValue(key, out var content) || !journal.TryGetValue(key, out var row)
                || Text(row, "contentDigest") != content || !JournalMatches(row, runId, sourceSha, attempt, key, result.Digest, Text(marked, "launchId"))
                || Text(row, "result") != "pass" || !ReceiptPath(row, root, result.Path)))
                return Gap("incremental-result-not-journaled", last: finish);
            return new(Passed, Portable: hasMarker || overridden || incrementalRun, Last: finish, Seconds: seconds, Classes: classes,
                Completed: true, Observed: observed);
        }

        private void IndexManifest(string directory)
        {
            var flat = Path.Combine(directory, "groups-executed.json");
            var manifest = ReadJson(flat, null, out var digest);
            if (digest == null || Text(manifest, "runId") != runId) return;
            var journalRoot = TestPhaseJournal.JournalRoot(directory);
            var current = ReadJson(Path.Combine(journalRoot, "current.json"), null);
            var generation = Text(current, "generation");
            if (!Guid.TryParseExact(generation, "N", out _) || Text(current, "timingRoot") != directory) return;
            var gen = Path.Combine(journalRoot, generation);
            var metadata = ReadJson(Path.Combine(gen, "metadata.json"), null, out var metadataDigest);
            var state = ReadJson(Path.Combine(directory, "groups-executed.state.json"), null, out var stateDigest);
            var seal = ReadJson(Path.Combine(gen, "seal.json"), null);
            if (Text(metadata, "generation") != generation || Text(state, "generation") != generation || Text(seal, "generation") != generation
                || Text(current, "metadataDigest") != metadataDigest || Text(metadata, "runId") != runId || Text(metadata, "source") != sourceSha
                || Text(metadata, "attempt") != Text(manifest, "attempt") || Text(state, "root") != directory
                || !True(state, "publicationComplete") || Text(seal, "terminal").Length == 0 || Text(seal, "stateDigest") != stateDigest
                || Text(state, "projectionDigest") != digest || Text(seal, "projectionDigest") != digest
                || Number(state, "sequence") != Number(seal, "sequence") || !(Number(seal, "sequence") > 0)) return;
            foreach (var row in Items(manifest, "chunks"))
            {
                var suite = Text(row, "suite");
                var chunk = Text(row, "chunk");
                var relative = Text(row, "trx");
                if (Text(row, "runId") != runId || Text(row, "attempt") != Text(metadata, "attempt") || !IsDigest(Text(row, "trxDigest"))
                    || relative.Length == 0 || Path.IsPathRooted(relative) || True(row, "trxMissing")) continue;
                Bind(suite, chunk, Text(row, "attempt"), relative, Text(row, "trxDigest"), Number(row, "exitCode") is int code && code != 0,
                    True(row, "testsPassed") && True(row, "coverageComplete"));
            }
        }

        private void IndexSummary()
        {
            var summary = ReadJson(Path.Combine(root, "summary.json"), null);
            if (Text(summary, "runId") != runId || Text(summary, "sha") != sourceSha
                || Text(summary, "outcome") is "" or "Working" or "Running" || Time(summary, "completedAt") != runEnd) return;
            var selection = summary.TryGetProperty("selection", out var selected) ? selected : default;
            var attempt = Text(summary, "attempt");
            if (attempt.Length == 0) attempt = Text(selection, "attempt");
            foreach (var row in Items(summary, "suites"))
            {
                var rowAttempt = Text(row, "attempt");
                if (rowAttempt.Length == 0) rowAttempt = attempt;
                var id = Text(row, "runId");
                if (id.Length > 0 && id != runId || rowAttempt.Length == 0
                    || Text(row, "trx").Length == 0 || !IsDigest(Text(row, "trxDigest")) || True(row, "skipped")) continue;
                var outcome = Text(row, "result");
                Bind(Text(row, "id"), Text(row, "chunk"), rowAttempt, Text(row, "trx"), Text(row, "trxDigest"),
                    outcome is "FAIL" or "TIMEOUT", outcome == "pass" && !False(row, "coverageComplete"));
            }
        }

        private void Bind(string suite, string chunk, string attempt, string relative, string digest, bool failed, bool complete)
        {
            if (suite.Length == 0 || chunk.Length == 0 || attempt.Length == 0) return;
            string path;
            try { path = Path.GetFullPath(relative.Replace('\\', '/'), root); }
            catch (ArgumentException) { return; }
            if (!StoppedSeedFiles.UnderRoot(path, root) || Path.GetFileName(path) != suite + "-" + chunk + ".trx") return;
            var key = suite + "/" + chunk;
            if (!bindings.TryGetValue(key, out var list)) bindings.Add(key, list = new());
            list.Add(new(path, digest, attempt, failed, complete));
        }

        private int DiscoveryCount(string stem, string key, string assemblyDigest, string[] plannedIds)
        {
            var expected = plannedIds.ToHashSet(StringComparer.Ordinal);
            if (expected.Count != plannedIds.Length || expected.Contains("")) return 0;
            if (!IsDigest(assemblyDigest)) return expected.Count;
            var selected = ReadJson(Path.Combine(root, stem + "-selection.discovery.json"), key);
            if (selected.ValueKind == JsonValueKind.Undefined) return expected.Count;
            if (Text(selected, "format") != NightlyDiagnosticLog.DiscoveryFormat || Text(selected, "assemblyHash") != assemblyDigest) return 0;
            var discovered = Items(selected, "nodes").Select(node => Text(node, "uid")).ToArray();
            return discovered.Length == expected.Count && expected.SetEquals(discovered) ? discovered.Length : 0;
        }

        private static Result ParseTrx(string path, string digest, string text, int planned)
        {
            if (!text.Contains("</TestRun>", StringComparison.Ordinal))
                return new(path, digest, null, null, "", Array.Empty<TrxIdentity>(), false, "trx-open");
            var xml = StoppedSeedFiles.LoadXml(text);
            var times = xml.SelectSingleNode("/*[local-name()='TestRun']/*[local-name()='Times']") as XmlElement;
            var summary = xml.SelectSingleNode("/*[local-name()='TestRun']/*[local-name()='ResultSummary']") as XmlElement;
            var counters = summary?.SelectSingleNode("./*[local-name()='Counters']") as XmlElement;
            var outcome = summary?.GetAttribute("outcome") ?? "";
            var closed = RanToEnd.Contains(outcome) || Failures.Contains(outcome);
            var rows = NightlyTrx.Identities(xml);
            var ranToEnd = RanToEnd.Contains(outcome);
            var skipped = rows.Rows.Count(row => ranToEnd && (row.Outcome == "NotExecuted" || row.Outcome == "Skipped"));
            var executed = rows.Rows.Count(row => row.Outcome == "Passed" || Failures.Contains(row.Outcome));
            bool Counter(string field, int count) => counters == null || !counters.HasAttribute(field)
                || int.TryParse(counters.GetAttribute(field), NumberStyles.None, CultureInfo.InvariantCulture, out var actual) && actual == count;
            var failed = rows.Rows.Count(row => Failures.Contains(row.Outcome));
            var complete = closed && planned > 0 && rows.Error.Length == 0 && rows.Rows.Length == planned && executed + skipped == planned
                && Counter("executed", executed) && Counter("total", planned) && Counter("failed", failed)
                && Counter("passed", executed - failed) && Counter("notExecuted", skipped);
            var identities = rows.Error.Length == 0 ? rows.Rows : Array.Empty<TrxIdentity>();
            return new(path, digest, ParseTime(times?.GetAttribute("start")), ParseTime(times?.GetAttribute("finish")), outcome, identities,
                complete, closed ? rows.Error.Length == 0 ? "" : "trx-unreadable" : "trx-result-open");
        }

        private bool TimingIdentity(JsonElement row, string suite, string chunk, string attempt) =>
            Text(row, "suite") == suite && Text(row, "chunk") == chunk
            && (Text(row, "runId").Length == 0 || Text(row, "runId") == runId)
            && (Text(row, "attempt").Length == 0 || Text(row, "attempt") == attempt);

        private bool Identity(JsonElement row, string suite, string chunk, string attempt) =>
            Text(row, "suite") == suite && Text(row, "chunk") == chunk && Text(row, "runId") == runId && Text(row, "attempt") == attempt;

        internal static void AssertPortableVerdict(object chunk)
        {
            var verdict = PsValue.Prop(chunk, "verdict");
            if (verdict == null) return;
            var state = PsValue.Str(PsValue.Prop(verdict, "state"));
            var reason = PsValue.Str(PsValue.Prop(verdict, "reason"));
            var started = PsValue.IsTrue(PsValue.Prop(chunk, "started"));
            var completed = PsValue.IsTrue(PsValue.Prop(chunk, "completed"));
            var valid = state switch
            {
                Untouched => !started && !completed && reason == "",
                Passed => started && completed && reason == "",
                Failed => started && reason is "" or "current-failure" or "current-timeout",
                Unrun => !completed && started && reason is "attempt-ambiguous" or "evidence-changed" or "launch-incomplete"
                    or "launch-without-current-trx" or "discovery-unverified" or "short-trx" or "incremental-result-not-journaled"
                    or "trx-open" or "trx-unreadable" or "trx-result-open",
                _ => false,
            };
            if (!valid || !(PsOps.Base(PsValue.Prop(verdict, "reason")) is string)) throw new NightlyRefusal("seed-schema: chunk verdict");
        }

        // Re-entry uses the same launch and result identity as stopped-read journal attribution.
        internal static bool ResumeNative(string root, NightlyRunOptions run, RcPlannedChunk chunk, RcReceiptScope scope, JsonElement receipt)
        {
            var name = chunk.Id.Replace('/', '-');
            var trxName = name + ".trx";
            var trx = Path.Combine(root, trxName);
            var markerPath = Path.Combine(root, name + ChunkAttempt.FileSuffix);
            var timingPath = Path.Combine(root, name + ".timing.json");
            var attempt = run.Attempt.ToString(CultureInfo.InvariantCulture);
            try
            {
                var links = new HistoryLinkCache();
                foreach (var path in new[] { trx, markerPath, timingPath })
                    StoppedSeedFiles.NoLink(links, path, HistoryNodeIdentity.ForceWindows);
                var digest = File.Exists(trx) ? StoppedSeedFiles.Sha(trx) : "";
                var marker = File.Exists(markerPath) ? ParseJson(File.ReadAllText(markerPath)) : default;
                var timing = File.Exists(timingPath) ? ParseJson(File.ReadAllText(timingPath)) : default;
                var launched = Time(timing, "startedAt");
                var result = Text(receipt, "result");
                if (Text(receipt, "contentDigest") != chunk.ContentDigest || result.Length == 0
                    || Text(receipt, "platform") != scope.Platform || Text(receipt, "architecture") != scope.Architecture
                    || Text(receipt, "profile") != scope.Profile
                    || digest.Length > 0 && !ReceiptPath(receipt, root, trx)) return false;
                if (marker.ValueKind != JsonValueKind.Undefined)
                {
                    var outcome = Text(marker, "outcome");
                    if (!BindsMarker() || !ChunkAttempt.HasSeal(marker) || launched > Time(marker, "startedAt")
                        || (Text(marker, "trxDigest").Length > 0 ? Text(marker, "trxDigest") != digest : result == "pass")
                        || (Text(marker, "trxDigest").Length > 0 && digest == Text(marker, "baselineDigest"))
                        || (result == "pass" ? outcome != "passed" : outcome is not ("failed" or "timeout"))) return false;
                }
                else if (digest.Length == 0 || timing.ValueKind == JsonValueKind.Null || Text(timing, "lastPhase") is "run" or "launch") return false;
                var sealedDigest = marker.ValueKind == JsonValueKind.Undefined ? digest : Text(marker, "trxDigest");
                if (!JournalMatches(receipt, run.RunId, run.ExpectedSha, attempt, chunk.Id, sealedDigest, Text(marker, "launchId"))) return false;
                if (sealedDigest.Length == 0) return true;
                var bytes = File.ReadAllBytes(trx);
                if (TestPhaseRecords.Sha256Hex(bytes) != digest) return false;
                var observed = ParseTrx(trx, digest, TestPhaseRecords.DecodeText(bytes), chunk.Cases.Length);
                return observed.Unfinished.Length == 0 && observed.Finish.HasValue && !(observed.Finish < launched) && !(observed.Start < launched)
                    && (result != "pass" || observed.Complete && observed.Rows.All(row => !Failures.Contains(row.Outcome)));

                bool BindsMarker() => ChunkAttempt.Binds(marker, run.RunId, run.ExpectedSha, attempt, chunk.Suite,
                    chunk.Id.Substring(chunk.Suite.Length + 1), trxName);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
                || exception is XmlException || exception is ArgumentException || exception is NightlyRefusal) { return false; }
        }

        internal static bool ReceiptPath(JsonElement row, string root, string expected)
        {
            var path = Text(row, "trx");
            if (path.Length == 0) return false;
            try
            {
                var full = Path.GetFullPath(path, root);
                return StoppedSeedFiles.UnderRoot(full, expected) && StoppedSeedFiles.UnderRoot(expected, full);
            }
            catch (ArgumentException) { return false; }
        }

        internal static bool JournalMatches(JsonElement row, string runId, string sha, string attempt, string key, string digest, string launchId) =>
            Text(row, "runId") == runId && Text(row, "sha") == sha && Text(row, "attempt") == attempt && Text(row, "chunk") == key
            && Text(row, launchId.Length == 0 ? "trxDigest" : "launchTrxDigest") == digest && Text(row, "launchId") == launchId && Text(row, "disposition") == "executed"
            && Number(row, "exitCode").HasValue
            && row.TryGetProperty("skipped", out var skipped) && skipped.ValueKind == JsonValueKind.False;

        internal static Dictionary<string, JsonElement> JournalRows(string text)
        {
            var rows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (text == null) return rows;
            var lines = text.Split('\n');
            foreach (var line in lines.Take(lines.Length - 1))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                // A torn append cannot establish which preceding row remains current.
                var row = ParseJson(line);
                if (row.ValueKind != JsonValueKind.Object || Text(row, "chunk").Length == 0) rows.Clear();
                else rows[Text(row, "chunk")] = row;
            }
            if (!string.IsNullOrWhiteSpace(lines[lines.Length - 1])) rows.Clear();
            return rows;
        }

        internal static Dictionary<string, string[]> IndexAlternates(string root, IEnumerable<HistoryWalkFile> files) => files
            .Where(file => file.Extension == ".trx" && Path.GetDirectoryName(Path.GetDirectoryName(file.DirectoryName)) == root
                && Path.GetFileName(Path.GetDirectoryName(file.DirectoryName)) == ".watch-qual-verdicts"
                && Guid.TryParseExact(Path.GetFileName(file.DirectoryName), "N", out _))
            .GroupBy(file => file.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(file => file.FullName).OrderBy(path => path, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

        private static IEnumerable<string> EvidenceDirectories(string root, string timingRoot) =>
            new[] { root, timingRoot, Path.Combine(root, "timing") }.Where(path => path != null).Distinct(StringComparer.Ordinal);

        private JsonElement ReadJson(string path, string key) => ReadJson(path, key, out _);
        private JsonElement ReadJson(string path, string key, out string digest)
        {
            var input = read(path, key);
            digest = input.Digest;
            return input.Text == null ? default : ParseJson(input.Text);
        }

        internal static JsonElement ParseJson(string text)
        {
            try { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
            catch (JsonException) { return JsonSerializer.SerializeToElement<object>(null); }
        }
        internal static string Text(JsonElement row, string field) => row.ValueKind == JsonValueKind.Object
            && row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        private static int? Number(JsonElement row, string field) => row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
        private static bool Has(JsonElement row, string field) => row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out _);
        private static bool False(JsonElement row, string field) => row.ValueKind == JsonValueKind.Object
            && row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.False;
        private static bool True(JsonElement row, string field) => row.ValueKind == JsonValueKind.Object
            && row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.True;
        private static IEnumerable<JsonElement> Items(JsonElement row, string field) => row.ValueKind == JsonValueKind.Object
            && row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : Enumerable.Empty<JsonElement>();
        internal static DateTimeOffset? Time(JsonElement row, string field) => ParseTime(Text(row, field));
        private static DateTimeOffset? ParseTime(string text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var stamp) ? stamp.ToUniversalTime() : null;
        private static double? Span(DateTimeOffset? start, DateTimeOffset? end) => end >= start ? (end - start)?.TotalSeconds : null;
        internal static bool IsDigest(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }
}
