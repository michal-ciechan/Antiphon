// The stopped-run seed's files: the builder (Export, behind export-nightly-stopped-run-seed), the reader, the content
// hash, the summary reader and the timing root. Scripts call these directly; there is no PowerShell layer.
//
// Same checks, same refusal texts: the walk and every read are link-checked (HistoryLinkCache), every input is hashed
// and checked again before the seed is written (chunk-file drift withholds credit; plan, owner and summary drift
// refuses), and the output must lie outside the run and timing directories. The seed's
// JSON is written by System.Text.Json, so its layout is not ConvertTo-Json's; its content hash is the same projection
// (Newtonsoft's escaping of seven strings), so seeds written before still verify. The records are PsValue records
// (PSObjects under PowerShell, PlainObjects for a plain caller such as the in-process tests).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace Antiphon.Nightly
{
    /// <summary>
    /// The stopped-run seed's files. Each method is one call from a script; a refusal is thrown as NightlyRefusal (its
    /// message the reason). Link checks go through the process's HistoryLinkCache.
    /// </summary>
    public static class StoppedSeedFiles
    {
        /// <summary>Tests: runs after each export input's text is read (given its full path) and before its digest is taken again.</summary>
        public static Action<string> ReadBarrier { get; set; }

        private const string Format = "antiphon-nightly-stopped-seed-v1";
        private const string Kind = "operator-seed-from-stopped-run";
        private const int PrefixLimit = 33554432;
        private static readonly Regex Sha40 = new Regex("^[a-f0-9]{40}$");
        private static readonly Regex Sha64 = new Regex("^[a-f0-9]{64}$");
        private static readonly Regex SuiteId = new Regex("^[a-z][a-z0-9-]*$");
        private static readonly Regex ChunkId = new Regex("^[A-Za-z0-9_-]+$");
        private static readonly Regex TimingName = new Regex("^timing-.+$");
        private static readonly Regex ShortRunId = new Regex("-([A-Za-z0-9]{8})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex OwnerFile = new Regex(@"^.*owner.*\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex OrphanTrx = new Regex(@"^(antiphon|session-runner|pty-host|agents-pty|messaging|e2e|markdown-pdf|observability|server-git|resilience|git-in-process|migrations)-([A-Za-z0-9_-]+)\.trx$");
        private static readonly string[] FailedOutcomes = { "Failed", "Error", "Timeout", "Aborted" };
        private static readonly string[] ClosedSummaries = { "Completed", "Passed", "Failed", "Error", "Timeout", "Aborted" };
        private static readonly string[] RanToEnd = { "Completed", "Passed", "Failed" };
        private static StringComparison PathComparison =>
            Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        // ---- hash, read ----

        /// <summary>
        /// The seed content hash: SHA-256 of the compact JSON array of format, seedKind, sourceRunId,
        /// sourceCandidateId, sourceSha, createdAtUtc (UTC, round-trip) and payload, strings escaped as Newtonsoft does.
        /// </summary>
        public static string ContentHash(object envelope)
        {
            var stamp = StoppedSeed.Utc(PsValue.Prop(envelope, "createdAtUtc"));
            if (stamp == null) throw new NightlyRefusal("seed-timestamp-missing");
            var parts = new[]
            {
                PsValue.Str(PsValue.Prop(envelope, "format")), PsValue.Str(PsValue.Prop(envelope, "seedKind")),
                PsValue.Str(PsValue.Prop(envelope, "sourceRunId")), PsValue.Str(PsValue.Prop(envelope, "sourceCandidateId")),
                PsValue.Str(PsValue.Prop(envelope, "sourceSha")), stamp.Value.ToString("o", CultureInfo.InvariantCulture),
                PsValue.Str(PsValue.Prop(envelope, "payload")),
            };
            var sb = new StringBuilder(256 + parts[6].Length);
            sb.Append('[');
            for (var i = 0; i < parts.Length; i++)
            {
                if (i > 0) sb.Append(',');
                TestPhaseRecords.AppendJsonString(sb, parts[i]);
            }
            sb.Append(']');
            return TestPhaseRecords.Sha256Text(sb.ToString());
        }

        /// <summary>
        /// Reads a seed: the payload with its envelope identity (seedKind, sourceRunId, sourceCandidateId, sourceSha,
        /// createdAtUtc), one member per failed suite and class, and no unresolved rows. expectedDigest, when given, is
        /// the file's required SHA-256.
        /// </summary>
        public static object Read(string path, string expectedDigest) =>
            ReadContent(path, expectedDigest, HistoryLinkCache.Current, HistoryNodeIdentity.ForceWindows);

        internal static object ReadContent(string path, string expectedDigest, HistoryLinkCache links, bool forceWindows)
        {
            NoLink(links, path, forceWindows);
            var digest = Sha(path);
            if (!string.IsNullOrEmpty(expectedDigest) && !string.Equals(digest, expectedDigest, StringComparison.Ordinal)) throw new NightlyRefusal("history-digest-mismatch");
            var envelope = NightlyJson.ParseText(File.ReadAllText(path), 1024, true) ?? throw new NightlyRefusal("seed-schema");
            var payload = PsValue.Prop(envelope, "payload");
            if (!PsOps.StrEqValue(PsValue.Prop(envelope, "format"), Format) || !PsOps.StrEqValue(PsValue.Prop(envelope, "seedKind"), Kind)
                || !Sha40.IsMatch(PsValue.Str(PsValue.Prop(envelope, "sourceSha")))
                || string.IsNullOrWhiteSpace(PsValue.Str(PsValue.Prop(envelope, "sourceRunId")))
                || string.IsNullOrWhiteSpace(PsValue.Str(PsValue.Prop(envelope, "sourceCandidateId")))
                || !(PsOps.Base(payload) is string payloadText)) throw new NightlyRefusal("seed-schema");
            var contentHash = PsValue.Str(PsValue.Prop(envelope, "contentHash"));
            string actualHash;
            try { actualHash = ContentHash(envelope); }
            catch (NightlyRefusal) { throw new NightlyRefusal("seed-hash-mismatch"); }
            if (!Sha64.IsMatch(contentHash) || !string.Equals(actualHash, contentHash, StringComparison.Ordinal)) throw new NightlyRefusal("seed-hash-mismatch");
            var content = NightlyJson.ParseText(payloadText, 1024, true) ?? throw new NightlyRefusal("seed-schema");
            foreach (var field in new[] { "seedKind", "sourceRunId", "sourceCandidateId", "sourceSha" })
                PsValue.SetNote(content, field, PsValue.Str(PsValue.Prop(envelope, field)));
            PsValue.SetNote(content, "createdAtUtc", PsValue.Prop(envelope, "createdAtUtc"));
            StoppedSeed.AssertContent(content);
            // S1's resolver remains the single class -> new-plan chunk mapper: one member per suite and class, in the
            // order their first failure appears, observed in each failure's chunk.
            var members = new List<object>();
            var groups = new Dictionary<string, List<object>>(StringComparer.Ordinal);
            var firsts = new List<(string Key, object Test)>();
            foreach (var test in PsValue.AsArray(PsValue.Prop(content, "failedTests")))
            {
                var key = PsValue.Str(PsValue.Prop(test, "suite")) + "\0" + PsValue.Str(PsValue.Prop(test, "className"));
                if (!groups.TryGetValue(key, out var observations))
                {
                    observations = new List<object>();
                    groups[key] = observations;
                    firsts.Add((key, test));
                }
                observations.Add(PsValue.Record(("chunk", PsValue.Prop(test, "chunk"))));
            }
            foreach (var (key, test) in firsts)
                members.Add(PsValue.Record(("suite", PsValue.Prop(test, "suite")), ("className", PsValue.Prop(test, "className")),
                    ("reasons", new object[] { "stopped-run-failure" }), ("observations", groups[key].ToArray())));
            SetNote(content, "members", members.ToArray());
            SetNote(content, "unresolved", new object[0]);
            if (!string.Equals(Sha(path), digest, StringComparison.Ordinal)) throw new NightlyRefusal("seed-changed-during-read");
            return content;
        }

        // ---- summary prefix, timing root ----

        /// <summary>{ Document, Sha, Length } of a summary before its first bulk key (timingChunks, suiteTimeline, suites).</summary>
        public static object SummaryPrefix(string path)
        {
            var prefix = ReadPrefix(path);
            return PsValue.Record(("Document", prefix.Document), ("Sha", prefix.Sha), ("Length", prefix.Length));
        }

        private sealed class Prefix
        {
            public object Document;
            public string Sha;
            public int Length;
        }

        private static Prefix ReadPrefix(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var buf = new byte[65536];
                var data = new MemoryStream();
                var scanner = new HistorySummaryPrefix.Scanner();
                var cut = -1;
                while (data.Length < PrefixLimit)
                {
                    var n = fs.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    var offset = (int)data.Length;
                    data.Write(buf, 0, n);
                    cut = scanner.Feed(buf, n, offset);
                    if (cut >= 0) break;
                }
                var all = data.ToArray();
                if (cut < 0)
                {
                    if (all.Length >= PrefixLimit) throw new NightlyRefusal("seed-summary-header");
                    if (fs.Read(buf, 0, 1) > 0) throw new NightlyRefusal("seed-summary-header");
                    cut = all.Length;
                }
                var prefix = new byte[cut];
                Array.Copy(all, prefix, cut);
                var text = new UTF8Encoding(false).GetString(prefix).Trim();
                if (text.Length > 0 && text[0] == (char)0xFEFF) text = text.Substring(1);
                text = text.TrimEnd().TrimEnd(',');
                if (!text.EndsWith("}", StringComparison.Ordinal)) text += "}";
                var document = NightlyJson.ParseText(text, 1024, true);
                if (document == null) throw new NightlyRefusal("seed-summary-header");
                return new Prefix { Document = document, Sha = TestPhaseRecords.Sha256Hex(prefix), Length = cut };
            }
        }

        /// <summary>The run's timing directory: a real directory beside the run directory, named timing-&lt;run id&gt;.</summary>
        public static string TimingRoot(string runRoot, string timingPath, string runId) =>
            ResolveTimingRoot(runRoot, timingPath, runId, HistoryNodeIdentity.ForceWindows);

        private static string ResolveTimingRoot(string runRoot, string timingPath, string runId, bool forceWindows)
        {
            if (string.IsNullOrWhiteSpace(timingPath)) throw new NightlyRefusal("seed-timing-missing");
            var full = HistoryLinkCache.FullPath(timingPath);
            var id = HistoryNodeIdentity.Read(full, forceWindows);
            if (id.Missing) throw new NightlyRefusal("seed-timing-missing");
            if (id.Unreadable) throw new NightlyRefusal("evidence-unreadable");
            if (id.Linked || !id.Directory) throw new NightlyRefusal("evidence-link");
            var parent = HistoryLinkCache.FullPath(Path.GetDirectoryName(HistoryLinkCache.FullPath(runRoot)));
            var timingParent = HistoryLinkCache.FullPath(Path.GetDirectoryName(full));
            if (!timingParent.Equals(parent, PathComparison)) throw new NightlyRefusal("seed-timing-outside");
            if (!UnderRoot(full, parent)) throw new NightlyRefusal("seed-timing-outside");
            if (full.Equals(HistoryLinkCache.FullPath(runRoot), PathComparison)) throw new NightlyRefusal("seed-timing-outside");
            var name = Path.GetFileName(full);
            if (!TimingName.IsMatch(name)) throw new NightlyRefusal("seed-timing-run-mismatch");
            if (!string.IsNullOrEmpty(runId) && !string.Equals(name.Substring(7), runId, StringComparison.Ordinal)) throw new NightlyRefusal("seed-timing-run-mismatch");
            return full;
        }

        // The run's timing sibling: timing-<run id>, else the one timing-<8-character short id>* directory.
        private static string FindTimingSibling(string runRoot, string runId, bool forceWindows)
        {
            var parent = Path.GetDirectoryName(HistoryLinkCache.FullPath(runRoot));
            if (!string.IsNullOrEmpty(runId))
            {
                var named = Path.Combine(parent, "timing-" + runId);
                var id = HistoryNodeIdentity.Read(named, forceWindows);
                if (!id.Missing) return HistoryLinkCache.FullPath(named);
            }
            var match = ShortRunId.Match(Path.GetFileName(HistoryLinkCache.FullPath(runRoot)));
            if (!match.Success) return null;
            var shortId = match.Groups[1].Value;
            var sibling = new Regex("^timing-" + Regex.Escape(shortId) + "[A-Za-z0-9]*$");
            var hits = new List<string>();
            foreach (var dir in Directory.EnumerateDirectories(parent))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith("timing-" + shortId, StringComparison.Ordinal) && sibling.IsMatch(name)) hits.Add(HistoryLinkCache.FullPath(dir));
            }
            if (hits.Count > 1) throw new NightlyRefusal("seed-timing-ambiguous");
            return hits.Count == 1 ? hits[0] : null;
        }

        private static void CheckDirectoryRunId(string root, string runId)
        {
            var name = Path.GetFileName(root);
            var match = ShortRunId.Match(name);
            if (name.StartsWith("logs-", StringComparison.Ordinal) && match.Success
                && !runId.StartsWith(match.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                throw new NightlyRefusal("seed-directory-run-mismatch");
        }

        // ---- export ----

        /// <summary>
        /// Builds an ordering-only seed from a stopped run's retained logs and returns { Path, Digest }. The run
        /// directory is read-only; the output must be outside it and its timing directory. Source identity the owner
        /// files and summary do not carry comes from the arguments; a conflict refuses. The process link cache restarts.
        /// </summary>
        public static object Export(string runDirectory, string outputPath, string sourceRunId, string sourceCandidateId,
            string sourceSha, string timingRoot)
        {
            var export = new SeedExport(ReadBarrier);
            var path = export.Run(runDirectory, outputPath, timingRoot ?? "", sourceRunId, sourceCandidateId, sourceSha, null);
            return PsValue.Record(("Path", path), ("Digest", Sha(path)));
        }

        internal static IReadOnlyDictionary<string, double?> ExportRestart(string runDirectory, string outputPath,
            string sourceCandidateId, object priorSeed)
        {
            var export = new SeedExport(ReadBarrier);
            export.Run(runDirectory, outputPath, "", "", sourceCandidateId, "", priorSeed);
            return export.Durations;
        }

        private sealed class SeedExport
        {
            private readonly HistoryLinkCache _links;
            private readonly bool _force;
            private readonly Action<string> _barrier;
            private readonly Dictionary<string, string> _inputs = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly Dictionary<string, (string Key, bool Sibling)> _chunkInputs = new(StringComparer.Ordinal);
            private readonly HashSet<string> _omittedInputs = new(StringComparer.Ordinal);
            private readonly Dictionary<string, ChunkEvidence> _evidence = new(StringComparer.Ordinal);
            private readonly Dictionary<string, double?> _durations = new(StringComparer.Ordinal);
            private string _root;
            private string _timing;
            private string _sourceRunId = "", _sourceCandidateId = "", _sourceSha = "";

            internal IReadOnlyDictionary<string, double?> Durations => _durations;

            public SeedExport(Action<string> readBarrier)
            {
                HistoryLinkCache.Reset();
                _links = HistoryLinkCache.Current;
                _force = HistoryNodeIdentity.ForceWindows;
                _barrier = readBarrier;
            }

            public string Run(string runDirectory, string outputPath, string timingRoot, string requestedRunId,
                string candidateId, string requestedSha, object priorSeed)
            {
                if (string.IsNullOrWhiteSpace(runDirectory) || string.IsNullOrWhiteSpace(outputPath)) throw new NightlyRefusal("seed-path-required");
                _root = HistoryLinkCache.FullPath(runDirectory);
                if (string.IsNullOrEmpty(_root) || string.Equals(_root, Path.GetPathRoot(_root), StringComparison.Ordinal)) throw new NightlyRefusal("seed-source-root-refused");
                var output = Path.GetFullPath(outputPath);
                if (UnderRoot(output, _root)) throw new NightlyRefusal("seed-output-inside-source");
                NoLink(_links, _root, _force);
                NoLink(_links, output, _force);
                if (!Directory.Exists(_root)) throw new NightlyRefusal("seed-source-missing");
                if (File.Exists(output)) throw new NightlyRefusal("seed-output-exists");

                var summaryPath = Path.Combine(_root, "summary.json");
                var (summary, summaryHash) = ReadSummary(summaryPath);
                var observed = DateTimeOffset.MinValue;
                if (summary.Status is RestartEvidenceStatus.Complete or RestartEvidenceStatus.Torn)
                    foreach (var field in new[] { "startedAt", "completedAt" })
                        Later(ref observed, RestartObservation.Time(summary.PrefixValue(field)));

                var declaredTiming = summary.Value("timingRoot");
                if (!string.IsNullOrWhiteSpace(declaredTiming))
                {
                    if (!string.IsNullOrEmpty(timingRoot) && !string.Equals(HistoryLinkCache.FullPath(timingRoot), HistoryLinkCache.FullPath(declaredTiming), StringComparison.Ordinal))
                        throw new NightlyRefusal("seed-timing-conflict");
                    timingRoot = declaredTiming;
                }
                if (!string.IsNullOrEmpty(timingRoot))
                    _timing = ResolveTimingRoot(_root, timingRoot, summary.Value("runId"), _force);

                var rootFiles = Walk(_root);
                foreach (var file in rootFiles)
                    if (string.Equals(file.DirectoryName, _root, StringComparison.Ordinal) && OwnerFile.IsMatch(file.Name))
                        ReadOwner(file.FullName, ref observed);

                // Resolve the directory without the seed. Legacy run roots can bind through a unique short-id sibling.
                var rootPlans = ReadPlans(rootFiles, _root);
                if (_timing == null)
                {
                    var directoryId = _sourceRunId.Length > 0 ? _sourceRunId : summary.Status == RestartEvidenceStatus.Complete ? summary.Value("runId") : "";
                    var found = FindTimingSibling(_root, directoryId, _force);
                    if (found == null && directoryId.Length == 0 && !string.IsNullOrEmpty(requestedRunId))
                        found = FindTimingSibling(_root, requestedRunId, _force);
                    if (found != null) _timing = ResolveTimingRoot(_root, found, directoryId, _force);
                }
                if (_timing != null)
                {
                    if (UnderRoot(output, _timing)) throw new NightlyRefusal("seed-output-inside-source");
                    Claim(Path.GetFileName(_timing).Substring(7), ref _sourceRunId, "seed-timing-run-mismatch");
                }
                var timingPlans = _timing == null ? new List<object>() : ReadPlans(Walk(_timing), _timing);
                var documents = (!string.IsNullOrEmpty(timingRoot) || rootPlans.Count == 0) && timingPlans.Count != 0
                    ? timingPlans : rootPlans;
                if (documents.Count == 0 && (priorSeed == null || _sourceRunId.Length == 0))
                    throw new NightlyRefusal("seed-plan-missing");
                CheckDirectoryRunId(_root, _sourceRunId);
                foreach (var (field, value) in summary.Claims) AdoptSummaryClaim(field, value);
                Claim(requestedRunId, ref _sourceRunId, "seed-run-mismatch");
                Claim(requestedSha, ref _sourceSha, "seed-plan-source-mismatch");
                Claim(PsValue.Str(PsValue.Prop(priorSeed, "sourceRunId")), ref _sourceRunId, "seed-run-mismatch");
                Claim(PsValue.Str(PsValue.Prop(priorSeed, "sourceSha")), ref _sourceSha, "seed-source-sha-mismatch");
                Claim(priorSeed == null ? candidateId : PsValue.Str(PsValue.Prop(priorSeed, "sourceCandidateId")),
                    ref _sourceCandidateId, "seed-source-candidate-mismatch");

                var plannedKeys = new HashSet<string>(documents.SelectMany(plan => PsValue.AsArray(PsValue.Prop(plan, "groups"))
                    .Select(group => PsValue.Str(PsValue.Prop(plan, "suite")) + "/" + PsValue.Str(PsValue.Prop(group, "chunk")))), StringComparer.Ordinal);
                // A stopped run can retain a TRX whose historical group row is missing. Keep its identities
                // independently of plan lookup; missing membership elsewhere must never erase a resolvable failure. Only
                // supervisor per-chunk names at the supplied root are admitted, never nested discovery/diagnostic TRX files.
                var trxFiles = new List<HistoryWalkFile>();
                foreach (var file in rootFiles)
                    if (string.Equals(file.DirectoryName, _root, StringComparison.OrdinalIgnoreCase) && string.Equals(file.Extension, ".trx", StringComparison.Ordinal)) trxFiles.Add(file);
                trxFiles.Sort((a, b) => ByName(a.Name, b.Name));
                foreach (var trxFile in trxFiles)
                {
                    var match = OrphanTrx.Match(trxFile.Name);
                    if (!match.Success) continue;
                    var orphanSuite = match.Groups[1].Value;
                    var orphanChunk = match.Groups[2].Value;
                    if (plannedKeys.Contains(orphanSuite + "/" + orphanChunk)) continue;
                    var orphanClasses = new List<object>();
                    try
                    {
                        var rows = TrxRows(ReadInput(trxFile.FullName, false));
                        foreach (var row in rows) orphanClasses.Add(NightlyClassNames.Bare(PsValue.Str(PsValue.Prop(row, "ClassName"))));
                    }
                    catch (Exception e) when (!Message(e).StartsWith("seed-", StringComparison.Ordinal)) { }
                    var group = PsValue.Record(("chunk", orphanChunk), ("classes", DispatchSchedule.OrdinalStrings(orphanClasses)),
                        ("plannedTestIds", new object[0]), ("fromTrxOnly", true));
                    documents.Add(PsValue.Record(("version", 1), ("runId", _sourceRunId), ("sourceDigest", _sourceSha), ("suite", orphanSuite),
                        ("groups", new object[] { group })));
                }

                var chunks = new List<OrderedDictionary>();
                var failed = new List<OrderedDictionary>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var failedKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var plan in documents)
                {
                    foreach (var group in PsValue.AsArray(PsValue.Prop(plan, "groups")))
                    {
                        var row = ChunkRow(group, PsValue.Str(PsValue.Prop(plan, "suite")), seen, ref observed, out var chunkFailed);
                        foreach (var item in chunkFailed)
                            if (failedKeys.Add(Key(row) + "\0" + item["className"] + "\0" + item["method"])) failed.Add(item);
                        chunks.Add(row);
                    }
                }
                foreach (var prior in Rows(priorSeed, "chunks"))
                {
                    if (seen.Contains(Key(prior))) continue;
                    var row = ChunkRow(prior, PsValue.Str(PsValue.Prop(prior, "suite")), seen, ref observed, out var chunkFailed);
                    row["membershipSource"] = "seed";
                    if (!(bool)row["started"])
                    {
                        row["started"] = PsValue.IsTrue(PsValue.Prop(prior, "started"));
                        var last = StoppedSeed.Utc(PsValue.Prop(prior, "lastRunAtUtc"));
                        row["lastRunAtUtc"] = last?.ToString("o", CultureInfo.InvariantCulture);
                    }
                    chunks.Add(row);
                    foreach (var item in chunkFailed)
                        if (failedKeys.Add(Key(row) + "\0" + item["className"] + "\0" + item["method"])) failed.Add(item);
                }
                if (_sourceRunId.Length == 0 || _sourceCandidateId.Length == 0 || !Sha40.IsMatch(_sourceSha) || observed == DateTimeOffset.MinValue)
                    throw new NightlyRefusal("seed-source-identity-or-time-missing: supply source candidate/run/sha where owner metadata is absent");

                // Chunk-file drift withholds credit. Plan, owner and summary drift refuse the export.
                foreach (var path in new List<string>(_inputs.Keys))
                {
                    if (DigestMatches(path, _inputs[path])) continue;
                    if (!_chunkInputs.TryGetValue(path, out var input)) throw new NightlyRefusal("seed-source-changed");
                    _inputs.Remove(path);
                    var trx = path.EndsWith(".trx", StringComparison.Ordinal);
                    var kind = trx ? "trx-changed" : "timing-changed";
                    var row = chunks.Find(row => Key(row) == input.Key);
                    row["completed"] = false;
                    var prior = (string)row["unfinishedReason"];
                    row["unfinishedReason"] = string.IsNullOrEmpty(prior) ? kind : prior + "," + kind;
                    var snapshot = _evidence[input.Key];
                    var changed = new RestartObservation(RestartEvidenceStatus.Unreadable, Reason: "terminal-" + kind);
                    _evidence[input.Key] = trx ? snapshot with { Trx = changed }
                        : input.Sibling ? snapshot with { SiblingTiming = changed } : snapshot with { PrimaryTiming = changed };
                    if (trx) failed.RemoveAll(item => Key(item) == input.Key);
                    _durations[input.Key] = null;
                }
                if (summaryHash != null && !DigestMatches(summaryPath, summaryHash)) throw new NightlyRefusal("seed-summary-tampered");

                ReduceChunks(chunks, failed, summary, priorSeed);
                var evidencePaths = _inputs.Keys.Where(path => !_omittedInputs.Contains(path)).ToList();
                evidencePaths.Sort(ByName);
                var evidence = new List<object>();
                foreach (var path in evidencePaths)
                {
                    var row = new OrderedDictionary { { "path", EvidencePath(path) }, { "sha256", _inputs[path] } };
                    evidence.Add(row);
                }
                var payload = new OrderedDictionary
                {
                    { "sourceObservedAtUtc", observed.ToString("o", CultureInfo.InvariantCulture) },
                    { "chunks", chunks.ToArray() },
                    { "failedTests", failed.ToArray() },
                    { "evidence", evidence.ToArray() },
                };
                var envelope = new OrderedDictionary
                {
                    { "format", Format }, { "seedKind", Kind }, { "sourceRunId", _sourceRunId }, { "sourceCandidateId", _sourceCandidateId },
                    { "sourceSha", _sourceSha }, { "createdAtUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                    { "payload", SeedJson.Text(payload, false) }, { "contentHash", "" },
                };
                envelope["contentHash"] = ContentHash(envelope);
                var parent = Path.GetDirectoryName(output);
                Directory.CreateDirectory(parent);
                NoLink(_links, parent, _force);
                var bytes = SeedJson.Bytes(envelope, true);
                using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                return output;
            }

            private HistoryWalkFile[] Walk(string root)
            {
                var walk = _links.Walk(new[] { root }, _force);
                if (walk.Refusal != null) throw new NightlyRefusal(walk.Refusal);
                return walk.Files;
            }

            private List<object> ReadPlans(HistoryWalkFile[] files, string root)
            {
                var local = files.Where(file => string.Equals(file.DirectoryName, root, StringComparison.Ordinal)).ToArray();
                var plans = local.Where(file => IsPlanFile(file.Name)).ToList();
                if (plans.Count == 0) plans.AddRange(local.Where(file => file.Name == "groups-planned.json"));
                plans.Sort((a, b) => ByName(a.FullName, b.FullName));
                var documents = new List<object>();
                foreach (var file in plans)
                {
                    var plan = NightlyJson.ParseText(ReadInput(file.FullName, false), 1024, true);
                    var run = PsValue.Str(PsValue.Prop(plan, "runId"));
                    var sha = PsValue.Str(PsValue.Prop(plan, "sourceDigest"));
                    if (!PsValue.Eq(PsValue.Prop(plan, "version"), 1, false) || !PsValue.IsTrue(PsValue.Prop(plan, "suite"))
                        || !PsOps.IsArray(PsValue.Prop(plan, "groups")) || string.IsNullOrEmpty(run) || string.IsNullOrEmpty(sha))
                        throw new NightlyRefusal("seed-plan-schema");
                    Claim(run, ref _sourceRunId, "seed-plan-run-mismatch");
                    Claim(sha, ref _sourceSha, "seed-plan-source-mismatch");
                    documents.Add(plan);
                }
                return documents;
            }

            private (RestartEvidenceJson Summary, string Hash) ReadSummary(string path)
            {
                if (!ChunkPresent(path)) return (new RestartEvidenceJson(), null);
                NoLink(_links, path, _force);
                try
                {
                    var bytes = File.ReadAllBytes(path);
                    return (RestartEvidenceJson.Read(bytes, summary: true), TestPhaseRecords.Sha256Hex(bytes));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return (RestartEvidenceJson.Unreadable(), null);
                }
            }

            private static bool DigestMatches(string path, string digest)
            {
                try { return string.Equals(Sha(path), digest, StringComparison.Ordinal); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
            }

            private static Dictionary<string, RestartObservation> SummaryObservations(RestartEvidenceJson summary, IEnumerable<string> keys)
            {
                var result = new Dictionary<string, RestartObservation>(StringComparer.Ordinal);
                if (summary.Status is not (RestartEvidenceStatus.Complete or RestartEvidenceStatus.Torn)) return result;
                var closedAt = RestartObservation.Time(summary.Value("completedAt"));
                var closed = summary.Status == RestartEvidenceStatus.Complete && closedAt.HasValue;
                var byIdentity = keys.ToLookup(key => key, StringComparer.OrdinalIgnoreCase);
                var byFile = keys.ToLookup(key => key.Replace('/', '-'), StringComparer.OrdinalIgnoreCase);
                var byChunk = keys.ToLookup(key => key.Substring(key.IndexOf('/') + 1), StringComparer.OrdinalIgnoreCase);
                foreach (var row in summary.Rows)
                {
                    var failed = Same(row.Result, "FAIL") || Same(row.Result, "TIMEOUT");
                    if (!failed && !(closed && Same(row.Result, "pass"))) continue;
                    var trx = EvidenceName(row.Trx, ".trx");
                    var log = EvidenceName(row.Log, "-tests.log");
                    var matches = byIdentity[row.Suite + "/" + row.Chunk].Concat(byFile[trx]).Concat(byFile[log]).Distinct().ToArray();
                    var attributable = matches.Length == 1
                        && (row.Suite.Length == 0 || matches[0].StartsWith(row.Suite + "/", StringComparison.OrdinalIgnoreCase))
                        && (row.Chunk.Length == 0 || matches[0].EndsWith("/" + row.Chunk, StringComparison.OrdinalIgnoreCase));
                    if (attributable)
                    {
                        // The summary writer keeps dispatch order. A subsequent attributable, closed pass belongs to a later execution.
                        if (!failed && result.TryGetValue(matches[0], out var prior) && prior.Status == RestartEvidenceStatus.Contradictory)
                            continue;
                        result[matches[0]] = new RestartObservation(failed ? RestartEvidenceStatus.Failed : RestartEvidenceStatus.Passed,
                            EndedAt: RestartObservation.Time(row.CompletedAt) ?? closedAt);
                    }
                    else if (failed)
                    {
                        var affected = matches.Length == 0 && row.Suite.Length == 0 ? byChunk[row.Chunk] : matches;
                        foreach (var key in affected)
                        {
                            if (!result.TryGetValue(key, out var prior) || prior.Status != RestartEvidenceStatus.Failed)
                                result[key] = new RestartObservation(RestartEvidenceStatus.Contradictory, Reason: "terminal-summary-identity");
                        }
                    }
                }
                return result;
            }

            private static string EvidenceName(string path, string suffix)
            {
                var name = Path.GetFileName(path.Replace('\\', '/'));
                return name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - suffix.Length) : "";
            }

            private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

            private static string Key(object row) => PsValue.Str(PsValue.Prop(row, "suite")) + "/" + PsValue.Str(PsValue.Prop(row, "chunk"));

            private static object[] Rows(object value, string field) =>
                PsValue.Prop(value, field) is { } rows ? PsValue.AsArray(rows) : Array.Empty<object>();

            private void ReduceChunks(List<OrderedDictionary> chunks, List<OrderedDictionary> failed, RestartEvidenceJson summary, object priorSeed)
            {
                var priorRows = Rows(priorSeed, "chunks").ToDictionary(Key, StringComparer.Ordinal);
                var priorFailures = Rows(priorSeed, "failedTests").ToLookup(Key, StringComparer.Ordinal);
                var summaryRows = SummaryObservations(summary, _evidence.Keys);
                var failedChunks = failed.Select(Key).ToHashSet(StringComparer.Ordinal);
                var failureKeys = failed.Select(row => Key(row) + "\0" + row["className"] + "\0" + row["method"]).ToHashSet(StringComparer.Ordinal);
                var defaultSummary = new RestartObservation(summary.Status, Reason: "terminal-summary-" + summary.Status.ToString().ToLowerInvariant());

                foreach (var row in chunks)
                {
                    var key = Key(row);
                    priorRows.TryGetValue(key, out var seedRow);
                    var seedFailures = priorFailures[key];
                    var seed = RestartObservation.FromSeed(priorSeed, seedRow, seedFailures.Any());
                    var classes = (string[])row["classes"];
                    var seedClasses = Rows(seedRow, "classes").Select(PsValue.Str);
                    var membershipAgrees = seedRow == null || classes.ToHashSet(StringComparer.Ordinal).SetEquals(seedClasses);
                    var evidence = _evidence[key] with
                    {
                        Summary = summaryRows.GetValueOrDefault(key, defaultSummary), Seed = seed, MembershipAgrees = membershipAgrees,
                    };
                    var decision = evidence.Reduce();
                    if (decision.Kind == RestartDecisionKind.Refused) throw new NightlyRefusal(decision.Reason);
                    if (!membershipAgrees) row["classes"] = classes.Union(seedClasses, StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray();

                    if (decision.Kind == RestartDecisionKind.Failed)
                    {
                        foreach (var test in seedFailures)
                        {
                            var cls = PsValue.Str(PsValue.Prop(test, "className"));
                            var method = PsValue.Str(PsValue.Prop(test, "method"));
                            if (failureKeys.Add(key + "\0" + cls + "\0" + method))
                                failed.Add(new OrderedDictionary
                                {
                                    { "suite", row["suite"] }, { "chunk", row["chunk"] }, { "className", cls },
                                    { "method", method }, { "outcome", PsValue.Str(PsValue.Prop(test, "outcome")) },
                                });
                            failedChunks.Add(key);
                        }
                        if (!failedChunks.Contains(key))
                        {
                            row["restartVerdict"] = "failed";
                            if (decision.FailedAt is { } timestamp)
                                row["restartFailureAtUtc"] = timestamp.ToString("o", CultureInfo.InvariantCulture);
                        }
                    }
                    else if (decision.Kind == RestartDecisionKind.Passed)
                    {
                        row["completed"] = true;
                    }
                    else if (!string.IsNullOrEmpty(decision.Reason))
                    {
                        row["completed"] = false;
                        row["restartVerdict"] = decision.Reason;
                    }
                }
            }

            private (RestartObservation Observation, DateTimeOffset? LastPhase) ReadTiming(
                string path, string suite, string chunk, string key, bool sibling, List<string> reasons)
            {
                if (path == null || !ChunkPresent(path)) return default;
                try
                {
                    var bytes = ReadStampedInput(path, true, File.ReadAllBytes);
                    _chunkInputs[path] = (key, sibling);
                    var record = RestartEvidenceJson.Read(bytes, summary: false);
                    foreach (var (field, runId) in record.Claims)
                        if (Same(field, "runId") && !string.Equals(runId, _sourceRunId, StringComparison.Ordinal))
                            throw new NightlyRefusal("seed-timing-run-mismatch");
                    var id = record.Value("runId");
                    var timingSuite = record.Value("suite");
                    var timingChunk = record.Value("chunk");
                    if (record.Status != RestartEvidenceStatus.Complete)
                    {
                        if (!sibling) AddReason(reasons, "timing-unreadable");
                        var status = record.Status == RestartEvidenceStatus.Torn ? RestartEvidenceStatus.Unreadable : record.Status;
                        return (new RestartObservation(status, id, "terminal-timing-unreadable"), null);
                    }
                    if (((!sibling || timingSuite.Length > 0) && !Same(timingSuite, suite))
                        || ((!sibling || timingChunk.Length > 0) && !Same(timingChunk, chunk)))
                    {
                        if (!sibling) AddReason(reasons, "timing-identity");
                        return (new RestartObservation(RestartEvidenceStatus.Contradictory, id, "terminal-timing-identity"), null);
                    }
                    var phase = record.Value("lastPhase");
                    var why = record.Value("why");
                    var started = RestartObservation.Time(record.Value("startedAt"));
                    var completed = RestartObservation.Time(record.Value("completedAt"));
                    var lastPhase = RestartObservation.Time(record.Value("lastPhaseUtc"));
                    if (Same(phase, "timeout") || Same(why, "timeout") || Same(why, "completed-but-hung"))
                        return (new RestartObservation(RestartEvidenceStatus.Failed, id, StartedAt: started, EndedAt: lastPhase ?? completed), lastPhase);
                    if (sibling) _omittedInputs.Add(path); // Keep the legacy inventory for benign mirrored records.
                    var state = Same(phase, "complete") && string.IsNullOrEmpty(why) ? RestartEvidenceStatus.Passed
                        : Same(phase, "run") || Same(phase, "running") ? RestartEvidenceStatus.Running : RestartEvidenceStatus.Complete;
                    return (new RestartObservation(state, id, StartedAt: started, EndedAt: completed), lastPhase);
                }
                catch (Exception e)
                {
                    var errors = sibling ? new List<string>() : reasons;
                    ChunkReadFailed("timing", Message(e), errors);
                    return (new RestartObservation(RestartEvidenceStatus.Unreadable, Reason: "terminal-" + errors.Last()), null);
                }
            }

            private OrderedDictionary ChunkRow(object group, string suite, HashSet<string> seen, ref DateTimeOffset observed,
                out List<OrderedDictionary> chunkFailed)
            {
                var chunk = PsValue.Str(PsValue.Prop(group, "chunk"));
                var key = suite + "/" + chunk;
                if (!SuiteId.IsMatch(suite) || !ChunkId.IsMatch(chunk)) throw new NightlyRefusal("seed-plan-identity");
                if (!seen.Add(key)) throw new NightlyRefusal("seed-plan-duplicate");
                var planned = PsValue.AsArray(PsValue.Prop(group, "classes")).Select(cls => (object)NightlyClassNames.Bare(PsValue.Str(cls))).ToList();
                var classes = DispatchSchedule.OrdinalStrings(planned);
                var stem = suite + "-" + chunk;
                var reasons = new List<string>();
                var (primary, lastPhase) = ReadTiming(Path.Combine(_root, stem + ".timing.json"), suite, chunk, key, false, reasons);
                var (sibling, _) = ReadTiming(_timing == null ? null : Path.Combine(_timing, stem + ".timing.json"), suite, chunk, key, true, reasons);
                var last = primary.StartedAt;
                Later(ref observed, last);
                Later(ref observed, primary.EndedAt);
                Later(ref observed, lastPhase);
                var started = primary.Status != RestartEvidenceStatus.Absent;
                var completed = false;
                var trx = default(RestartObservation);
                chunkFailed = new List<OrderedDictionary>();
                var trxPath = Path.Combine(_root, stem + ".trx");
                if (ChunkPresent(trxPath))
                {
                    started = true;
                    try
                    {
                        var trxText = ReadInput(trxPath, true);
                        _chunkInputs[trxPath] = (key, false);
                        if (trxText.IndexOf("</TestRun>", StringComparison.Ordinal) < 0)
                        {
                            AddReason(reasons, "trx-open");
                            trx = new RestartObservation(RestartEvidenceStatus.Torn);
                        }
                        else
                        {
                            var xml = LoadXml(trxText);
                            var rows = IdentityRows(xml);
                            if (classes.Length == 0)
                                classes = DispatchSchedule.OrdinalStrings(rows.Select(row => (object)NightlyClassNames.Bare(PsValue.Str(PsValue.Prop(row, "ClassName")))).ToList());
                            var terminal = xml.SelectSingleNode("//*[local-name()='ResultSummary']") as XmlElement;
                            var times = xml.SelectSingleNode("//*[local-name()='Times']") as XmlElement;
                            var begin = RestartObservation.Time(times?.GetAttribute("start"));
                            var finish = RestartObservation.Time(times?.GetAttribute("finish"));
                            var reportedFinish = finish ?? (primary.Status == RestartEvidenceStatus.Failed ? null : primary.EndedAt);
                            if (reportedFinish != null) { last = reportedFinish; Later(ref observed, reportedFinish); }

                            var outcome = terminal?.GetAttribute("outcome") ?? "";
                            var closed = Array.IndexOf(ClosedSummaries, outcome) >= 0;
                            var ranToEnd = Array.IndexOf(RanToEnd, outcome) >= 0;
                            // MTP writes an explicit [Skip] as NotExecuted. Missing methods still fail the planned-count check.
                            var allFinished = true;
                            foreach (var row in rows)
                            {
                                var cls = NightlyClassNames.Bare(PsValue.Str(PsValue.Prop(row, "ClassName")));
                                if (Array.IndexOf(classes, cls) < 0) throw new NightlyRefusal("seed-trx-class-unplanned");
                                var result = PsValue.Str(PsValue.Prop(row, "Outcome"));
                                if (Array.IndexOf(FailedOutcomes, result) >= 0)
                                    chunkFailed.Add(new OrderedDictionary
                                    {
                                        { "suite", suite }, { "chunk", chunk }, { "className", cls },
                                        { "method", PsValue.Str(PsValue.Prop(row, "MethodName")) }, { "outcome", result },
                                    });
                                else if (result != "Passed" && !(ranToEnd && (result == "NotExecuted" || result == "Skipped"))) allFinished = false;
                            }
                            completed = closed && reportedFinish != null && rows.Length > 0
                                && rows.Length >= Rows(group, "plannedTestIds").Length && allFinished;
                            if (!closed) AddReason(reasons, "trx-result-open");
                            var failed = chunkFailed.Count != 0 || Array.IndexOf(FailedOutcomes, outcome) >= 0;
                            trx = new RestartObservation(failed ? RestartEvidenceStatus.Failed
                                : completed ? RestartEvidenceStatus.Passed : RestartEvidenceStatus.Torn, StartedAt: begin, EndedAt: finish);
                        }
                    }
                    catch (Exception e)
                    {
                        ChunkReadFailed("trx", Message(e), reasons);
                        trx = new RestartObservation(RestartEvidenceStatus.Unreadable, Reason: reasons.Last());
                        chunkFailed.Clear();
                    }
                }
                _durations[key] = Seconds(trx) ?? (trx.Status == RestartEvidenceStatus.Unreadable ? null : Seconds(primary));
                _evidence.Add(key, new ChunkEvidence(_sourceRunId, trx, primary, sibling, default, default));
                var rowData = new OrderedDictionary
                {
                    { "suite", suite }, { "chunk", chunk }, { "classes", classes },
                    { "membershipSource", PsValue.IsTrue(PsValue.Prop(group, "fromTrxOnly")) ? "trx-without-plan-row" : "plan" },
                    { "completed", completed && !reasons.Any(reason => reason != "trx-result-open") }, { "started", started },
                    { "lastRunAtUtc", last.HasValue ? last.Value.ToString("o", CultureInfo.InvariantCulture) : null },
                };
                if (reasons.Count > 0) rowData["unfinishedReason"] = string.Join(",", reasons);
                return rowData;
            }

            private static double? Seconds(RestartObservation observation) =>
                observation.StartedAt is { } start && observation.EndedAt is { } end && end >= start ? (end - start).TotalSeconds : null;

            private static void ChunkReadFailed(string kind, string message, List<string> reasons)
            {
                if (message == "seed-source-changed") { AddReason(reasons, kind + "-changed"); return; }
                if (message == "seed-chunk-unreadable" || message == "evidence-unreadable") { AddReason(reasons, kind + "-unreadable"); return; }
                if (message.StartsWith("seed-", StringComparison.Ordinal) || message == "evidence-link") throw new NightlyRefusal(message);
                AddReason(reasons, kind + "-unreadable");
            }

            private static void AddReason(List<string> reasons, string reason)
            {
                if (!string.IsNullOrEmpty(reason) && !reasons.Contains(reason)) reasons.Add(reason);
            }

            private bool ChunkPresent(string path)
            {
                var id = HistoryNodeIdentity.Read(path, _force);
                if (id.Missing) return false;
                if (id.Linked) throw new NightlyRefusal("evidence-link");
                return true;
            }

            // Read-SeedFile: an input under the run or timing root, link-checked, hashed before and after its text is read.
            private string ReadInput(string path, bool tolerate) => ReadStampedInput(path, tolerate, File.ReadAllText);

            private T ReadStampedInput<T>(string path, bool tolerate, Func<string, T> read)
            {
                var full = HistoryLinkCache.FullPath(path);
                if (!UnderRoot(full, _root) && !(_timing != null && UnderRoot(full, _timing))) throw new NightlyRefusal("seed-input-outside-source");
                NoLink(_links, full, _force);
                string digest;
                T result;
                try
                {
                    digest = Sha(full);
                    result = read(full);
                    _barrier?.Invoke(full);
                    if (!string.Equals(Sha(full), digest, StringComparison.Ordinal)) throw new NightlyRefusal("seed-source-changed");
                }
                catch (Exception e)
                {
                    var message = Message(e);
                    if (message.StartsWith("seed-", StringComparison.Ordinal) || message == "evidence-link") throw new NightlyRefusal(message);
                    if (tolerate) throw new NightlyRefusal("seed-chunk-unreadable");
                    throw;
                }
                if (_inputs.TryGetValue(full, out var prior) && !string.Equals(prior, digest, StringComparison.Ordinal)) throw new NightlyRefusal("seed-source-changed");
                _inputs[full] = digest;
                return result;
            }

            private string EvidencePath(string full)
            {
                if (UnderRoot(full, _root)) return full.Substring(_root.Length).TrimStart('\\', '/');
                if (_timing != null && UnderRoot(full, _timing))
                {
                    var rel = full.Substring(_timing.Length).TrimStart('\\', '/');
                    var name = Path.GetFileName(_timing);
                    return rel.Length > 0 ? name + "/" + rel : name;
                }
                throw new NightlyRefusal("seed-input-outside-source");
            }

            private void ReadOwner(string path, ref DateTimeOffset observed)
            {
                var owner = NightlyJson.ParseText(ReadInput(path, false), 1024, true) ?? throw new NightlyRefusal("seed-owner-schema");
                Claim(PsValue.Str(PsValue.Prop(owner, "runId")), ref _sourceRunId, "seed-owner-identity-mismatch");
                Claim(PsValue.Str(PsValue.Prop(owner, "candidateId")), ref _sourceCandidateId, "seed-owner-identity-mismatch");
                Claim(PsValue.Str(PsValue.Prop(owner, "sha")), ref _sourceSha, "seed-owner-identity-mismatch");
                Later(ref observed, StoppedSeed.Utc(PsValue.Prop(owner, "startedAt")));
            }

            private void AdoptSummaryClaim(string field, string value)
            {
                if (Same(field, "runId")) Claim(value, ref _sourceRunId, "seed-summary-run-mismatch");
                else if (Same(field, "sha")) Claim(value, ref _sourceSha, "seed-summary-sha-mismatch");
                else if (Same(field, "candidateId")) Claim(value, ref _sourceCandidateId, "seed-summary-candidate-mismatch");
            }

            private static void Claim(string value, ref string current, string mismatch)
            {
                if (string.IsNullOrEmpty(value)) return;
                if (!string.IsNullOrEmpty(current) && !string.Equals(current, value, StringComparison.Ordinal)) throw new NightlyRefusal(mismatch);
                current = value;
            }
        }

        private static bool IsPlanFile(string name) =>
            name.StartsWith("groups-planned-", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal)
            && !string.Equals(name, "groups-planned-index.json", StringComparison.Ordinal);

        private static int ByName(string a, string b)
        {
            var c = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.CompareOrdinal(a, b);
        }

        private static void Later(ref DateTimeOffset observed, DateTimeOffset? time)
        {
            if (time.HasValue && time.Value > observed) observed = time.Value;
        }

        private static XmlDocument LoadXml(string text)
        {
            var doc = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null }))
                doc.Load(reader);
            return doc;
        }

        private static object[] IdentityRows(XmlDocument xml)
        {
            var result = NightlyTrx.IdentityRows(xml);
            var error = PsValue.Str(PsValue.Prop(result, "Error"));
            if (!string.IsNullOrEmpty(error)) throw new InvalidDataException(error);
            return PsValue.AsArray(PsValue.Prop(result, "Rows"));
        }

        private static object[] TrxRows(string text) => IdentityRows(LoadXml(text));

        internal static bool UnderRoot(string path, string root) =>
            path.Equals(root, PathComparison) || path.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, PathComparison);

        internal static void NoLink(HistoryLinkCache links, string path, bool forceWindows)
        {
            var check = links.Check(path, forceWindows);
            if (check.Refusal != null) throw new NightlyRefusal(check.Refusal);
        }

        /// <summary>Lower-case hex SHA-256 of the file (opened shared for read and write).</summary>
        internal static string Sha(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                var hash = sha.ComputeHash(stream);
                var sb = new StringBuilder(64);
                foreach (var b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        private static void SetNote(object target, string name, object value) => PsValue.SetNote(target, name, value);

        /// <summary>A failure's reason: the innermost invoked exception's message (under PowerShell, also a runtime error's record).</summary>
        internal static string Message(Exception e)
        {
            if (PsRuntime.Loaded) return PsFields.InvocationMessage(e);
            while (e is System.Reflection.TargetInvocationException && e.InnerException != null) e = e.InnerException;
            return e.Message;
        }
    }

    /// <summary>Seed and report JSON: dictionaries, custom objects (PSCustomObjects, PlainObjects), lists and scalars; dates in round-trip form.</summary>
    internal static class SeedJson
    {
        private static readonly JsonWriterOptions Compact = new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = false };
        private static readonly JsonWriterOptions Indented = new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = true };

        public static byte[] Bytes(object value, bool indented)
        {
            using (var stream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(stream, indented ? Indented : Compact)) Write(writer, value, 0);
                return stream.ToArray();
            }
        }

        public static string Text(object value, bool indented) => Encoding.UTF8.GetString(Bytes(value, indented));

        private static void Write(Utf8JsonWriter w, object value, int depth)
        {
            if (depth > 64) throw new InvalidDataException("seed-json-depth");
            if (PsValue.IsCustomObject(value))
            {
                w.WriteStartObject();
                foreach (var property in PsValue.Properties(value))
                {
                    w.WritePropertyName(property.Key);
                    Write(w, property.Value, depth + 1);
                }
                w.WriteEndObject();
                return;
            }
            value = PsValue.BaseObject(value);
            switch (value)
            {
                case null: w.WriteNullValue(); return;
                case string s: w.WriteStringValue(s); return;
                case bool b: w.WriteBooleanValue(b); return;
                case int n: w.WriteNumberValue(n); return;
                case long n: w.WriteNumberValue(n); return;
                case double n:
                    if (double.IsNaN(n) || double.IsInfinity(n)) w.WriteStringValue(n.ToString(CultureInfo.InvariantCulture));
                    else w.WriteNumberValue(n);
                    return;
                case decimal n: w.WriteNumberValue(n); return;
                case DateTime d: w.WriteStringValue(d.ToString("o", CultureInfo.InvariantCulture)); return;
                case DateTimeOffset d: w.WriteStringValue(d.ToString("o", CultureInfo.InvariantCulture)); return;
                case IDictionary dictionary:
                    w.WriteStartObject();
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        w.WritePropertyName(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "");
                        Write(w, entry.Value, depth + 1);
                    }
                    w.WriteEndObject();
                    return;
                case IEnumerable items:
                    w.WriteStartArray();
                    foreach (var item in items) Write(w, item, depth + 1);
                    w.WriteEndArray();
                    return;
                default:
                    if (value.GetType().IsPrimitive) { w.WriteRawValue(Convert.ToString(value, CultureInfo.InvariantCulture), true); return; }
                    w.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                    return;
            }
        }
    }
}
