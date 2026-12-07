// The stopped-run seed's files: the builder (Export, behind export-nightly-stopped-run-seed), the reader, the content
// hash, the summary prefix and the timing root. Scripts call these directly; there is no PowerShell layer.
//
// Same checks, same refusal texts: the walk and every read are link-checked (HistoryLinkCache), every input is hashed
// before and after it is read, and the output must lie outside the run and timing directories. Restart credit uses
// a quiescent evidence inventory revalidated before atomic publication and again on replay. The seed's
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
        /// <summary>Tests: runs after a directory visit or after an input's text is read, before revalidation.</summary>
        public static Action<string> ReadBarrier { get; set; }

        private const string Format = "antiphon-nightly-stopped-seed-v1";
        private const string Kind = "operator-seed-from-stopped-run";
        internal const string RestartPassed = "passed";
        internal const string RestartUnobserved = "unobserved";
        internal const string RestartCreditVersion = "sealed-evidence-v1";
        private const string RestartUnverified = "unverified";
        private const int PrefixLimit = 33554432;
        private static readonly Regex Sha40 = new Regex("^[a-f0-9]{40}$");
        private static readonly Regex Sha64 = new Regex("^[a-f0-9]{64}$");
        private static readonly Regex SuiteId = new Regex("^[a-z][a-z0-9-]*$");
        private static readonly Regex ChunkId = new Regex("^[A-Za-z0-9_-]+$");
        private static readonly Regex TimingName = new Regex("^timing-.+$");
        private static readonly Regex ShortRunId = new Regex("-([A-Za-z0-9]{8})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex OwnerFile = new Regex(@"^.*owner.*\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex OrphanTrx = new Regex(@"^(antiphon|session-runner|pty-host|agents-pty|messaging|e2e|markdown-pdf|observability|server-git|resilience|git-in-process|migrations)-([A-Za-z0-9_-]+)\.trx$");
        private static readonly Regex LaunchNonce = new Regex(@"\A[0-9a-fA-F]{32}\z");
        private static readonly Regex ZonedTimestamp = new Regex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]+)?(?:Z|[+-][0-9]{2}:[0-9]{2})\z",
            RegexOptions.CultureInvariant);
        private static readonly string[] FailedOutcomes = { "Failed", "Error", "Timeout", "Aborted" };
        private static readonly string[] ClosedSummaries = { "Completed", "Passed", "Failed", "Error", "Timeout", "Aborted" };
        private static readonly string[] RanToEnd = { "Completed", "Passed", "Failed" };
        private static StringComparison PathComparison =>
            Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static string RestartStem(object chunk) =>
            PsValue.Str(PsValue.Prop(chunk, "suite")) + "-" + PsValue.Str(PsValue.Prop(chunk, "chunk"));

        internal static HashSet<string> ValidateRestartCredit(object seed)
        {
            var credit = new HashSet<string>(StringComparer.Ordinal);
            if (PsValue.Str(PsValue.Prop(seed, "restartCreditVersion")) != RestartCreditVersion) return credit;
            var seal = PsValue.Prop(seed, "restartSeal");
            var saved = PsValue.Str(PsValue.Prop(seal, "inventoryDigest"));
            var root = PsValue.Str(PsValue.Prop(seal, "runRoot"));
            var timing = PsValue.Str(PsValue.Prop(seal, "timingRoot"));
            var runId = PsValue.Str(PsValue.Prop(seed, "sourceRunId"));
            var sha = PsValue.Str(PsValue.Prop(seed, "sourceSha"));
            var chunks = PsValue.AsArray(PsValue.Prop(seed, "chunks"));
            if (!Sha64.IsMatch(saved) || !Path.IsPathFullyQualified(root)
                || !chunks.Any(chunk => PsValue.Str(PsValue.Prop(chunk, "restartEvidence")) is RestartPassed or RestartUnobserved))
                return credit;
            try
            {
                var links = new HistoryLinkCache();
                var force = HistoryNodeIdentity.ForceWindows;
                var realTiming = timing.Length == 0 ? null : ResolveTimingRoot(root, timing, runId, force);
                var inventory = new RestartEvidenceInventory(root, realTiming, links, force);
                if (!inventory.Complete) return credit;
                var (shared, byChunk) = inventory.Divide(chunks.Select(RestartStem));
                var sameGeneration = saved == inventory.Digest;
                if (!sameGeneration && shared != PsValue.Str(PsValue.Prop(seal, "sharedDigest"))) return credit;

                var freshCredit = StoppedSeed.Utc(PsValue.Prop(seal, "sealedAt")) != null
                    && StoppedRunSeal.Probe(root, runId, sha, inventory) == null;
                if (!inventory.StillCurrent()) return credit;
                foreach (var chunk in chunks)
                {
                    var stem = RestartStem(chunk);
                    if (!sameGeneration && byChunk[stem] != PsValue.Str(PsValue.Prop(chunk, "restartInventoryDigest"))) continue;
                    var evidence = PsValue.Str(PsValue.Prop(chunk, "restartEvidence"));
                    if (evidence == RestartUnobserved || (evidence == RestartPassed && freshCredit)) credit.Add(stem);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is NightlyRefusal || e is ArgumentException)
            {
                // The seed can still order failures when its source evidence is absent or unreadable.
                credit.Clear();
            }
            return credit;
        }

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
                var document = NightlyJson.ParseText(text, 1024, true) ?? throw new NightlyRefusal("seed-summary-header");
                return new Prefix { Document = document, Sha = TestPhaseRecords.Sha256Hex(prefix), Length = cut };
            }
        }

        private static string PrefixSha(string path, int length)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var prefix = new byte[length];
                var got = 0;
                while (got < length)
                {
                    var n = fs.Read(prefix, got, length - got);
                    if (n <= 0) throw new NightlyRefusal("seed-summary-tampered");
                    got += n;
                }
                return TestPhaseRecords.Sha256Hex(prefix);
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
                if (!id.Missing && id.Directory && !id.Linked) return HistoryLinkCache.FullPath(named);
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

        // ---- export ----

        /// <summary>
        /// Builds an ordering-only seed from a stopped run's retained logs and returns { Path, Digest }. The run
        /// directory is read-only; the output must be outside it and its timing directory. Source identity the owner
        /// files and summary do not carry comes from the arguments; a conflict refuses. The process link cache restarts.
        /// </summary>
        public static object Export(string runDirectory, string outputPath, string sourceRunId, string sourceCandidateId,
            string sourceSha, string timingRoot)
        {
            HistoryLinkCache.Reset();
            var export = new SeedExport(HistoryLinkCache.Current, HistoryNodeIdentity.ForceWindows, ReadBarrier)
            {
                SourceRunId = sourceRunId ?? "", SourceCandidateId = sourceCandidateId ?? "", SourceSha = sourceSha ?? "",
            };
            var path = export.Run(runDirectory, outputPath, timingRoot ?? "");
            return PsValue.Record(("Path", path), ("Digest", Sha(path)));
        }

        private sealed class SeedExport
        {
            private readonly HistoryLinkCache _links;
            private readonly bool _force;
            private readonly Action<string> _barrier;
            private readonly Dictionary<string, string> _inputs = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _chunkInputs = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly HashSet<string> _proofInputs = new HashSet<string>(StringComparer.Ordinal);
            private readonly Dictionary<(string Suite, string Chunk), List<JournalChunk>> _journalRows = new();
            private readonly HashSet<(string Suite, string Chunk)> _unprojected = new();
            private readonly HashSet<(string Suite, string Chunk)> _custodyObserved = new();
            private ILookup<string, HistoryWalkFile> _trxCandidates, _orphanTrxCandidates, _timingCandidates;
            private ILookup<(string Suite, string Chunk), object> _executed;
            private HashSet<string> _projectedTrxLeaves;
            private object _projection;
            private bool _unknownExecution, _projectionCurrent;
            private bool _decisionInputsChanged, _decisionInputUninventoried;
            private RestartEvidenceInventory _initialInventory;
            private readonly List<RcReceiptInventory> _receipts = new();
            private string _root;
            private string _timing;

            public string SourceRunId, SourceCandidateId, SourceSha;

            public SeedExport(HistoryLinkCache links, bool forceWindows, Action<string> readBarrier)
            {
                _links = links ?? new HistoryLinkCache();
                _force = forceWindows;
                _barrier = readBarrier;
            }

            public string Run(string runDirectory, string outputPath, string timingRoot)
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

                Prefix summaryPrefix = null;
                var summaryPath = Path.Combine(_root, "summary.json");
                var declaredTiming = "";
                if (File.Exists(summaryPath))
                {
                    NoLink(_links, summaryPath, _force);
                    summaryPrefix = ReadPrefix(summaryPath);
                    var summary = summaryPrefix.Document;
                    Adopt(summary, "runId", ref SourceRunId, "seed-summary-run-mismatch");
                    Adopt(summary, "sha", ref SourceSha, "seed-summary-sha-mismatch");
                    Adopt(summary, "candidateId", ref SourceCandidateId, "seed-summary-candidate-mismatch");
                    declaredTiming = PsValue.Str(PsValue.Prop(summary, "timingRoot"));
                }
                var inRunPlans = 0;
                foreach (var name in Directory.EnumerateFiles(_root))
                {
                    var file = Path.GetFileName(name);
                    if (IsPlanFile(file) || string.Equals(file, "groups-planned.json", StringComparison.Ordinal)) inRunPlans++;
                }
                if (!string.IsNullOrWhiteSpace(declaredTiming))
                {
                    if (!string.IsNullOrEmpty(timingRoot) && !string.Equals(HistoryLinkCache.FullPath(timingRoot), HistoryLinkCache.FullPath(declaredTiming), StringComparison.Ordinal))
                        throw new NightlyRefusal("seed-timing-conflict");
                    _timing = ResolveTimingRoot(_root, declaredTiming, SourceRunId, _force);
                }
                else if (!string.IsNullOrEmpty(timingRoot)) _timing = ResolveTimingRoot(_root, timingRoot, SourceRunId, _force);
                else if (inRunPlans == 0)
                {
                    var found = FindTimingSibling(_root, SourceRunId, _force);
                    if (found != null) _timing = ResolveTimingRoot(_root, found, SourceRunId, _force);
                }
                if (_timing != null && string.IsNullOrEmpty(SourceRunId))
                {
                    SourceRunId = Path.GetFileName(_timing).Substring(7);
                    _timing = ResolveTimingRoot(_root, _timing, SourceRunId, _force);
                }
                if (_timing != null && UnderRoot(output, _timing)) throw new NightlyRefusal("seed-output-inside-source");

                // The run directory and, when plans live beside it, the timing sibling: every entry link-checked.
                _initialInventory = Inventory();
                var files = _initialInventory.Files;
                var planRoot = _timing ?? _root;
                var plans = new List<HistoryWalkFile>();
                foreach (var file in files) if (string.Equals(file.DirectoryName, planRoot, StringComparison.Ordinal) && IsPlanFile(file.Name)) plans.Add(file);
                plans.Sort((a, b) => ByName(a.FullName, b.FullName));
                if (plans.Count == 0)
                    foreach (var file in files) if (string.Equals(file.DirectoryName, planRoot, StringComparison.Ordinal) && string.Equals(file.Name, "groups-planned.json", StringComparison.Ordinal)) plans.Add(file);
                if (plans.Count == 0) throw new NightlyRefusal("seed-plan-missing");

                var observed = DateTimeOffset.MinValue;
                if (summaryPrefix != null)
                    foreach (var field in new[] { "startedAt", "completedAt" }) Later(ref observed, StoppedSeed.Utc(PsValue.Prop(summaryPrefix.Document, field)));
                foreach (var ownerFile in files)
                {
                    if (!string.Equals(ownerFile.DirectoryName, _root, StringComparison.Ordinal) || !OwnerFile.IsMatch(ownerFile.Name)) continue;
                    var owner = NightlyJson.ParseText(ReadInput(ownerFile.FullName, false), 1024, true) ?? throw new NightlyRefusal("seed-owner-schema");
                    Claim(owner, "runId", ref SourceRunId);
                    Claim(owner, "candidateId", ref SourceCandidateId);
                    Claim(owner, "sha", ref SourceSha);
                    Later(ref observed, StoppedSeed.Utc(PsValue.Prop(owner, "startedAt")));
                }

                var documents = new List<object>();
                var plannedKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in plans)
                {
                    var document = NightlyJson.ParseText(ReadInput(file.FullName, false), 1024, true) ?? throw new NightlyRefusal("seed-plan-schema");
                    documents.Add(document);
                    foreach (var group in PsValue.AsArray(PsValue.Prop(document, "groups")))
                        plannedKeys.Add(PsValue.Str(PsValue.Prop(document, "suite")) + "/" + PsValue.Str(PsValue.Prop(group, "chunk")));
                }
                if (string.IsNullOrEmpty(SourceRunId)) SourceRunId = PsValue.Str(PsValue.Prop(documents[0], "runId"));
                if (string.IsNullOrEmpty(SourceSha)) SourceSha = PsValue.Str(PsValue.Prop(documents[0], "sourceDigest"));
                var plannedLeaves = documents.SelectMany(plan => PsValue.AsArray(PsValue.Prop(plan, "groups")),
                    (plan, group) => Text(plan, "suite") + "-" + Text(group, "chunk") + ".trx").ToHashSet(StringComparer.Ordinal);
                _trxCandidates = files.Where(file => plannedLeaves.Contains(file.Name)).ToLookup(file => file.Name, StringComparer.Ordinal);
                _timingCandidates = files.ToLookup(file => file.Name, StringComparer.Ordinal);
                ReadExecutionProof(files);
                ReadCustodyObservations(files);
                // A stopped run can retain a TRX whose historical group row is missing. Keep its identities
                // independently of plan lookup; missing membership elsewhere must never erase a resolvable failure. Only
                // supervisor per-chunk names at the supplied root are admitted, never nested discovery/diagnostic TRX files.
                var trxFiles = new List<HistoryWalkFile>();
                foreach (var file in files)
                    if (string.Equals(file.DirectoryName, _root, StringComparison.OrdinalIgnoreCase) && string.Equals(file.Extension, ".trx", StringComparison.Ordinal)) trxFiles.Add(file);
                _orphanTrxCandidates = trxFiles.ToLookup(file => file.Name, StringComparer.Ordinal);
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
                    documents.Add(PsValue.Record(("version", 1), ("runId", SourceRunId), ("sourceDigest", SourceSha), ("suite", orphanSuite),
                        ("groups", new object[] { group })));
                }

                var chunks = new List<OrderedDictionary>();
                var failed = new List<OrderedDictionary>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var failedKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var plan in documents)
                {
                    if (!PsValue.Eq(PsValue.Prop(plan, "version"), 1, false) || !PsValue.IsTrue(PsValue.Prop(plan, "suite"))
                        || !PsOps.IsArray(PsValue.Prop(plan, "groups"))) throw new NightlyRefusal("seed-plan-schema");
                    var planRun = PsValue.Str(PsValue.Prop(plan, "runId"));
                    var planSha = PsValue.Str(PsValue.Prop(plan, "sourceDigest"));
                    if (!string.IsNullOrEmpty(SourceRunId) && !string.Equals(planRun, SourceRunId, StringComparison.Ordinal)) throw new NightlyRefusal("seed-plan-run-mismatch");
                    if (!string.IsNullOrEmpty(SourceSha) && !string.Equals(planSha, SourceSha, StringComparison.Ordinal)) throw new NightlyRefusal("seed-plan-source-mismatch");
                    SourceRunId = planRun;
                    SourceSha = planSha;
                    foreach (var group in PsValue.AsArray(PsValue.Prop(plan, "groups")))
                    {
                        var row = ChunkRow(plan, group, seen, ref observed, out var chunkFailed);
                        foreach (var item in chunkFailed)
                        {
                            var failureKey = row["suite"] + "/" + row["chunk"] + "\0" + item["className"] + "\0" + item["method"];
                            if (failedKeys.Add(failureKey)) failed.Add(item);
                        }
                        chunks.Add(row);
                    }
                }
                if (string.IsNullOrEmpty(SourceRunId) || string.IsNullOrEmpty(SourceCandidateId) || !Sha40.IsMatch(SourceSha ?? "") || observed == DateTimeOffset.MinValue)
                    throw new NightlyRefusal("seed-source-identity-or-time-missing: supply source candidate/run/sha where owner metadata is absent");

                // Chunk-file drift marks that chunk unfinished. Plan, owner and summary-prefix drift still refuse the export.
                foreach (var path in new List<string>(_inputs.Keys))
                {
                    NoLink(_links, path, _force);
                    if (InputUnchanged(path)) continue;
                    if (_proofInputs.Contains(path))
                    {
                        _inputs.Remove(path);
                        foreach (var row in chunks)
                            if ((string)row["restartEvidence"] == RestartPassed || (string)row["restartEvidence"] == RestartUnobserved)
                                row["restartEvidence"] = RestartUnverified;
                        continue;
                    }
                    if (!_chunkInputs.TryGetValue(path, out var changedKey)) throw new NightlyRefusal("seed-source-changed");
                    _inputs.Remove(path);
                    var kind = path.EndsWith(".trx", StringComparison.Ordinal) ? "trx-changed" : "timing-changed";
                    foreach (var row in chunks)
                    {
                        if (!string.Equals(row["suite"] + "/" + row["chunk"], changedKey, StringComparison.Ordinal)) continue;
                        row["completed"] = false;
                        row["restartEvidence"] = RestartUnverified;
                        var prior = row.Contains("unfinishedReason") ? (string)row["unfinishedReason"] : "";
                        row["unfinishedReason"] = string.IsNullOrEmpty(prior) ? kind : prior + "," + kind;
                    }
                    if (kind == "trx-changed") failed.RemoveAll(item => string.Equals(item["suite"] + "/" + item["chunk"], changedKey, StringComparison.Ordinal));
                }
                if (summaryPrefix != null && !string.Equals(PrefixSha(summaryPath, summaryPrefix.Length), summaryPrefix.Sha, StringComparison.Ordinal))
                    throw new NightlyRefusal("seed-summary-tampered");

                var final = Inventory();
                var supervision = files.Any(file => file.FullName == Path.Combine(_root, StoppedRunSeal.Locator))
                    || final.Files.Any(file => file.FullName == Path.Combine(_root, StoppedRunSeal.Locator));
                var stable = !_decisionInputsChanged && _initialInventory.Digest == final.Digest && final.StillCurrent();
                if (supervision && !stable) throw new NightlyRefusal("seed-evidence-inventory-changed");
                var usable = stable && !_decisionInputUninventoried && _initialInventory.Complete && final.Complete;
                var sealReason = !usable ? "evidence-inventory-unproven" : CheckQuiescence(final);
                var now = DateTimeOffset.UtcNow;
                if (sealReason == null && now.UtcDateTime - final.NewestWrite < StoppedRunSeal.QuietWindow)
                    sealReason = "evidence-recent";
                if (sealReason != null)
                    foreach (var chunk in chunks)
                        if ((string)chunk["restartEvidence"] == RestartPassed || !usable)
                            chunk["restartEvidence"] = RestartUnverified;
                var (shared, byChunk) = final.Divide(chunks.Select(RestartStem));
                foreach (var chunk in chunks) chunk["restartInventoryDigest"] = byChunk[RestartStem(chunk)];

                var evidencePaths = new List<string>(_inputs.Keys);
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
                    { "restartCreditVersion", RestartCreditVersion },
                    { "restartSeal", new OrderedDictionary
                        {
                            { "runRoot", _root }, { "timingRoot", _timing },
                            { "sealedAt", sealReason == null ? now.ToString("o", CultureInfo.InvariantCulture) : null },
                            { "inventoryDigest", usable ? final.Digest : null }, { "sharedDigest", usable ? shared : null },
                            { "reason", sealReason },
                        }
                    },
                    { "chunks", chunks.ToArray() },
                    { "failedTests", failed.ToArray() },
                    { "evidence", evidence.ToArray() },
                };
                var envelope = new OrderedDictionary
                {
                    { "format", Format }, { "seedKind", Kind }, { "sourceRunId", SourceRunId }, { "sourceCandidateId", SourceCandidateId },
                    { "sourceSha", SourceSha }, { "createdAtUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                    { "payload", SeedJson.Text(payload, false) }, { "contentHash", "" },
                };
                envelope["contentHash"] = ContentHash(envelope);
                var parent = Path.GetDirectoryName(output);
                Directory.CreateDirectory(parent);
                NoLink(_links, parent, _force);
                var bytes = SeedJson.Bytes(envelope, true);
                var temporary = Path.Combine(parent, ".stopped-seed-" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(true);
                    }
                    if (sealReason == null && CheckQuiescence(final) != null)
                        throw new NightlyRefusal("seed-evidence-quiescence-changed");
                    if (usable && !final.StillCurrent()) throw new NightlyRefusal("seed-evidence-inventory-changed");
                    File.Move(temporary, output);
                }
                finally { File.Delete(temporary); }
                return output;
            }

            private sealed class TrxObservation
            {
                public string Path;
                public DateTimeOffset? Start, Finish, HistoryFinish;
                public string Outcome;
                public TrxIdentity[] Rows;
                public bool IncompleteCounters;
            }

            private sealed record JournalChunk(TestPhaseJournalRecord Record, object Metadata, object Terminal, bool Current);

            private RestartEvidenceInventory Inventory() => new RestartEvidenceInventory(_root, _timing, _links, _force, _barrier);

            private string CheckQuiescence(RestartEvidenceInventory inventory)
            {
                var reason = StoppedRunSeal.Probe(_root, SourceRunId, SourceSha, inventory);
                if (reason != null) return reason;
                var names = inventory.Files.Select(file => file.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var row in _journalRows.Values.SelectMany(rows => rows).Where(row => row.Terminal != null
                    && Text(row.Terminal, "runId") == SourceRunId))
                {
                    var owner = TestPhaseRecords.OwnerObservationName(row.Record.FreshSuite, row.Record.FreshChunk,
                        SourceRunId, Text(row.Terminal, "attempt"));
                    if (!names.Contains(owner)) return "run-process-unproven";
                }
                return null;
            }

            private static bool IsExecutionProof(HistoryWalkFile file) =>
                file.Name is "rc-chunk-receipts.json" or "groups-executed.json" or "groups-executed.state.json"
                || file.FullName.Split(Path.DirectorySeparatorChar).Contains("groups-executed.journal", StringComparer.Ordinal)
                    && (file.Name is "current.json" or "metadata.json" || IsJournalRecord(file));

            private static bool IsJournalRecord(HistoryWalkFile file) =>
                file.Extension == ".json" && file.Name.Length == 13 && file.Name.Take(8).All(char.IsAsciiDigit);

            private OrderedDictionary ChunkRow(object plan, object group, HashSet<string> seen, ref DateTimeOffset observed,
                out List<OrderedDictionary> chunkFailed)
            {
                var suite = Text(plan, "suite");
                var chunk = Text(group, "chunk");
                var key = suite + "/" + chunk;
                if (!SuiteId.IsMatch(suite) || !ChunkId.IsMatch(chunk)) throw new NightlyRefusal("seed-plan-identity");
                if (!seen.Add(key)) throw new NightlyRefusal("seed-plan-duplicate");
                var planned = PsValue.AsArray(PsValue.Prop(group, "classes")).Select(PsValue.Str).ToArray();
                var ids = PsValue.AsArray(PsValue.Prop(group, "plannedTestIds")).Select(PsValue.Str).ToArray();
                var classes = DispatchSchedule.OrdinalStrings(planned.Select(c => (object)NightlyClassNames.Bare(c)).ToList());
                var stem = suite + "-" + chunk;
                var attempt = Text(plan, "attempt");
                var run = Text(plan, "runId");
                var reasons = new List<string>();
                var timings = new List<(object Row, string Digest)>();
                var started = false;
                DateTimeOffset? last = null;
                foreach (var timingFile in _timingCandidates[stem + ".timing.json"])
                {
                    started = true;
                    try
                    {
                        var timing = NightlyJson.ParseText(ReadChunkInput(timingFile.FullName, key), 1024)
                            ?? throw new InvalidDataException("timing-json");
                        if (Text(timing, "suite") != suite || Text(timing, "chunk") != chunk
                            || !SameWhenPresent(timing, "sha", SourceSha) || !SameWhenPresent(timing, "sourceDigest", SourceSha))
                        {
                            AddReason(reasons, "timing-identity");
                            continue;
                        }
                        timings.Add((timing, _inputs[timingFile.FullName]));
                        if (!SameWhenPresent(timing, "runId", run) || !SameWhenPresent(timing, "attempt", attempt)) continue;
                        foreach (var field in new[] { "startedAt", "completedAt", "lastPhaseUtc" })
                            Later(ref observed, HistoryUtc(Text(timing, field)));
                        var startedAt = HistoryUtc(Text(timing, "startedAt"));
                        if (last == null || startedAt > last) last = startedAt;
                    }
                    catch (Exception e) { ChunkReadFailed("timing", Message(e), reasons); }
                }

                var candidates = new List<TrxObservation>();
                // Unplanned root TRXs still supply historical failures through the orphan membership fallback.
                var files = PsValue.IsTrue(PsValue.Prop(group, "fromTrxOnly"))
                    ? _orphanTrxCandidates[stem + ".trx"] : _trxCandidates[stem + ".trx"];
                foreach (var file in files)
                {
                    started = true;
                    if (!IsCandidatePath(file.FullName))
                    {
                        AddReason(reasons, "trx-unexpected-path");
                        continue;
                    }
                    try
                    {
                        var candidate = ReadTrxObservation(file.FullName, key, reasons);
                        if (candidate == null) continue;
                        Later(ref observed, candidate.HistoryFinish);
                        candidates.Add(candidate);
                    }
                    catch (Exception e) { ChunkReadFailed("trx", Message(e), reasons); }
                }

                candidates.Sort((a, b) => Nullable.Compare(a.Start, b.Start));
                var latest = candidates.LastOrDefault();
                var ordered = latest != null && ValidInterval(latest);
                for (var i = 0; ordered && i < candidates.Count - 1; i++)
                {
                    var earlier = candidates[i];
                    ordered = ValidInterval(earlier) && earlier.Finish < candidates[i + 1].Start;
                }
                var projections = _executed?[(suite, chunk)].ToArray() ?? Array.Empty<object>();
                var journal = _journalRows.TryGetValue((suite, chunk), out var recorded) ? recorded : new List<JournalChunk>();
                var receipts = ReceiptRows(suite, chunk).ToArray();
                var foundExecution = started || projections.Length > 0 || journal.Count > 0 || _unknownExecution
                    || _custodyObserved.Contains((suite, chunk))
                    || (_projectedTrxLeaves?.Contains(stem + ".trx") ?? false)
                    || receipts.Length > 0;
                var evidence = foundExecution ? RestartUnverified : RestartUnobserved;
                if (reasons.Count == 0 && CanEarnPass(projections, journal, receipts, candidates, timings, ids, planned, run, attempt, suite, chunk))
                    evidence = RestartPassed;

                // Timestamp order describes stopped history only. The journal above decides pass credit.
                if (candidates.Count > 1 && !ordered && evidence != RestartPassed) AddReason(reasons, "trx-ambiguous-times");
                var completed = false;
                chunkFailed = new List<OrderedDictionary>();
                if (latest != null)
                {
                    var finish = latest.HistoryFinish ?? timings.Where(timing => SameWhenPresent(timing.Row, "runId", run)
                        && SameWhenPresent(timing.Row, "attempt", attempt)).Select(timing => HistoryUtc(Text(timing.Row, "completedAt"))).Max();
                    if (finish != null) { last = finish; Later(ref observed, finish); }
                    var closed = Array.IndexOf(ClosedSummaries, latest.Outcome) >= 0;
                    var ranToEnd = Array.IndexOf(RanToEnd, latest.Outcome) >= 0;
                    if (!closed) AddReason(reasons, "trx-result-open");
                    if (classes.Length == 0)
                        classes = DispatchSchedule.OrdinalStrings(latest.Rows.Select(row => (object)NightlyClassNames.Bare(row.ClassName)).ToList());
                    if (latest.Rows.Any(row => Array.IndexOf(classes, NightlyClassNames.Bare(row.ClassName)) < 0))
                        AddReason(reasons, "trx-class-unplanned");

                    completed = closed && finish != null && latest.Rows.Length > 0 && latest.Rows.Length >= ids.Length
                        && latest.Rows.All(row => row.Outcome == "Passed" || Array.IndexOf(FailedOutcomes, row.Outcome) >= 0
                            || (ranToEnd && (row.Outcome == "NotExecuted" || row.Outcome == "Skipped")))
                        && reasons.Count == 0;

                    // A single closed legacy report can contribute a known failure to stopped history even
                    // without a complete interval. Restart owes an unrun chunk when it cannot establish order.
                    if (evidence != RestartPassed && closed && (ordered || candidates.Count == 1)
                        && !reasons.Any(reason => reason.StartsWith("trx-", StringComparison.Ordinal)))
                    {
                        foreach (var row in latest.Rows.Where(row => Array.IndexOf(FailedOutcomes, row.Outcome) >= 0))
                        {
                            var failure = new OrderedDictionary
                            {
                                { "suite", suite }, { "chunk", chunk }, { "className", NightlyClassNames.Bare(row.ClassName) },
                                { "method", row.MethodName }, { "outcome", row.Outcome },
                            };
                            if (!ordered || _unprojected.Contains((suite, chunk)) || reasons.Any(reason => reason.StartsWith("timing-", StringComparison.Ordinal)))
                                failure["historyOnly"] = true;
                            chunkFailed.Add(failure);
                        }
                    }
                }

                var chunkRow = new OrderedDictionary
                {
                    { "suite", suite }, { "chunk", chunk }, { "classes", classes },
                    { "membershipSource", PsValue.IsTrue(PsValue.Prop(group, "fromTrxOnly")) ? "trx-without-plan-row" : "plan" },
                    { "completed", completed }, { "started", started }, { "restartEvidence", evidence },
                    { "lastRunAtUtc", last.HasValue ? last.Value.ToString("o", CultureInfo.InvariantCulture) : null },
                };
                if (reasons.Count > 0) chunkRow["unfinishedReason"] = string.Join(",", reasons);
                return chunkRow;
            }

            private static bool ValidInterval(TrxObservation trx) => trx.Start != null && trx.Finish != null && trx.Start <= trx.Finish;

            private bool IsCandidatePath(string path)
            {
                if (!UnderRoot(path, _root)) return false;
                var parts = Path.GetRelativePath(_root, path).Split(Path.DirectorySeparatorChar);
                return parts.Length == 1 || (parts.Length == 3 && parts[0] == ".watch-qual-verdicts" && LaunchNonce.IsMatch(parts[1]));
            }

            private TrxObservation ReadTrxObservation(string path, string key, List<string> reasons)
            {
                var text = ReadChunkInput(path, key);
                if (!text.Contains("</TestRun>", StringComparison.Ordinal))
                {
                    AddReason(reasons, "trx-open");
                    return null;
                }
                var xml = LoadXml(text);
                var root = xml.DocumentElement;
                if (root.LocalName != "TestRun") throw new InvalidDataException("trx-root");
                var read = NightlyTrx.Identities(xml, exact: true);
                if (read.Error.Length > 0) throw new InvalidDataException(read.Error);
                var times = root.ChildNodes.OfType<XmlElement>().Where(node => node.LocalName == "Times").SingleOrDefault();
                var summary = root.ChildNodes.OfType<XmlElement>().Where(node => node.LocalName == "ResultSummary").SingleOrDefault();
                var counters = summary?.ChildNodes.OfType<XmlElement>().SingleOrDefault(node => node.LocalName == "Counters");
                var finish = times?.GetAttribute("finish");
                return new TrxObservation
                {
                    Path = path, Start = ExplicitUtc(times?.GetAttribute("start")), Finish = ExplicitUtc(finish),
                    HistoryFinish = HistoryUtc(finish), Outcome = summary?.GetAttribute("outcome"), Rows = read.Rows,
                    IncompleteCounters = counters != null && (new[] { "failed", "error", "timeout", "aborted", "notExecuted" }
                        .Any(name => counters.HasAttribute(name) && counters.GetAttribute(name) != "0")
                        || new[] { "total", "executed", "passed" }.Any(name => counters.HasAttribute(name)
                            && counters.GetAttribute(name) != read.Rows.Length.ToString(CultureInfo.InvariantCulture))),
                };
            }

            private bool MatchesPath(string path, TrxObservation candidate)
            {
                if (!Path.IsPathFullyQualified(path))
                    return path == Path.GetRelativePath(_root, candidate.Path).Replace(Path.DirectorySeparatorChar, '/');
                return string.Equals(path, candidate.Path, PathComparison);
            }

            private static DateTimeOffset? ExplicitUtc(string value)
            {
                if (string.IsNullOrEmpty(value) || !ZonedTimestamp.IsMatch(value)) return null;
                try { return XmlConvert.ToDateTimeOffset(value).ToUniversalTime(); }
                catch (Exception e) when (e is FormatException || e is ArgumentException) { return null; }
            }

            private static DateTimeOffset? HistoryUtc(string value) =>
                DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
                    ? time.ToUniversalTime() : null;

            private static string Text(object record, string name) => PsValue.Str(PsValue.Prop(record, name));

            private static bool SameWhenPresent(object record, string name, string expected)
            {
                var value = Text(record, name);
                return value.Length == 0 || value == expected;
            }

            private string ReadChunkInput(string path, string key)
            {
                _chunkInputs[path] = key;
                return ReadInput(path, true);
            }

            private string ReadProofInput(string path)
            {
                _proofInputs.Add(path);
                return ReadInput(path, true);
            }

            private bool InputUnchanged(string path)
            {
                try { return string.Equals(Sha(path), _inputs[path], StringComparison.Ordinal); }
                catch (Exception e) when ((_chunkInputs.ContainsKey(path) || _proofInputs.Contains(path))
                    && (e is IOException || e is UnauthorizedAccessException)) { return false; }
            }

            // A failed timing write or a stop before journal publication can leave process custody
            // as the only record that this chunk was observed in the current run.
            private void ReadCustodyObservations(HistoryWalkFile[] files)
            {
                foreach (var file in files.Where(file => file.Name == "active-chunk.json" || StoppedRunSeal.IsNativeOwner(file)))
                {
                    try
                    {
                        var record = NightlyJson.ParseText(ReadProofInput(file.FullName), 1024);
                        var suite = Text(record, "suite");
                        var chunk = Text(record, "chunk");
                        if (SuiteId.IsMatch(suite) && ChunkId.IsMatch(chunk)) _custodyObserved.Add((suite, chunk));
                        else _unknownExecution = true;
                    }
                    catch (Exception e) when (UnusableProof(e)) { _unknownExecution = true; }
                }
            }

            private void ReadExecutionProof(HistoryWalkFile[] files)
            {
                foreach (var file in files.Where(file => file.Name == "rc-chunk-receipts.json"))
                {
                    try
                    {
                        var inventory = RcChunkReceipt.ReadBytes(Encoding.UTF8.GetBytes(ReadProofInput(file.FullName)));
                        _unknownExecution |= inventory.Refusal.Length > 0;
                        _receipts.Add(inventory);
                    }
                    catch (Exception e) when (UnusableProof(e)) { _unknownExecution = true; }
                }

                var timing = _timing ?? (ChunkPresent(Path.Combine(_root, "groups-executed.json")) ? _root : Path.Combine(_root, "timing"));
                var flat = Path.Combine(timing, "groups-executed.json");
                var journal = TestPhaseJournal.JournalRoot(timing);
                var current = Path.Combine(journal, "current.json");
                var statePath = Path.Combine(timing, "groups-executed.state.json");

                if (ChunkPresent(flat))
                {
                    try
                    {
                        _projection = NightlyJson.ParseText(ReadProofInput(flat), 1024);
                        var chunks = PsValue.Prop(_projection, "chunks");
                        if (!PsValue.Eq(PsValue.Prop(_projection, "version"), 1, false) || !PsOps.IsArray(chunks))
                            _unknownExecution = true;
                        else
                        {
                            var rows = PsValue.AsArray(chunks);
                            _executed = rows.ToLookup(row => (Text(row, "suite"), Text(row, "chunk")));
                            _projectedTrxLeaves = rows.Select(row => Path.GetFileName(Text(row, "trx").Replace('\\', '/')))
                                .ToHashSet(StringComparer.Ordinal);
                        }
                    }
                    catch (Exception e) when (UnusableProof(e)) { _unknownExecution = true; }
                }

                if (ChunkPresent(current))
                {
                    try
                    {
                        var pointer = NightlyJson.ParseText(ReadProofInput(current), 1024);
                        var generation = Text(pointer, "generation");
                        if (!PsValue.Eq(PsValue.Prop(pointer, "version"), 1, false)
                            || !string.Equals(Text(pointer, "timingRoot"), timing, PathComparison) || !LaunchNonce.IsMatch(generation))
                        {
                            _unknownExecution = true;
                            return;
                        }

                        var head = ReadJournal(journal, generation, timing, Text(pointer, "metadataDigest"), true);
                        // Record the executed tail before trusting the flat projection. A crash can leave it one append behind.
                        var state = ChunkPresent(statePath) ? NightlyJson.ParseText(ReadProofInput(statePath), 1024) : null;
                        var published = Text(state, "generation") == generation && _executed != null
                            && int.TryParse(Text(state, "sequence"), NumberStyles.None, CultureInfo.InvariantCulture, out var projectedSequence)
                            ? projectedSequence : 0;
                        foreach (var record in head.Records.Where(record => record.Sequence > published))
                            _unprojected.Add((record.FreshSuite, record.FreshChunk));

                        _projectionCurrent = head.Complete && head.Records.Length > 0 && head.Records.Length == published
                            && PsValue.Eq(PsValue.Prop(state, "version"), 1, false)
                            && PsValue.Prop(state, "publicationComplete") is true && !PsValue.IsTrue(PsValue.Prop(state, "unresolved"))
                            && PsValue.AsArray(PsValue.Prop(state, "quality")).Length == 0
                            && string.Equals(Text(state, "root"), timing, PathComparison)
                            && _inputs.TryGetValue(flat, out var projectionDigest) && Text(state, "projectionDigest") == projectionDigest;

                        var visited = new HashSet<string>(StringComparer.Ordinal) { generation };
                        var parent = head.Parent;
                        while (parent.Length > 0)
                        {
                            if (!LaunchNonce.IsMatch(parent) || !visited.Add(parent))
                            {
                                _unknownExecution = true;
                                break;
                            }
                            parent = ReadJournal(journal, parent, timing, null, false).Parent;
                        }
                    }
                    catch (Exception e) when (UnusableProof(e)) { _unknownExecution = true; }
                }

                // Gaps in a sequence or unrecognised execution proof can conceal a failure.
                _unknownExecution |= files.Any(file => IsExecutionProof(file) && !_inputs.ContainsKey(file.FullName));
            }

            private (string Parent, TestPhaseJournalRecord[] Records, bool Complete) ReadJournal(string journal, string generation,
                string timing, string expectedMetadataDigest, bool current)
            {
                var generationDir = Path.Combine(journal, generation);
                var metadataPath = Path.Combine(generationDir, "metadata.json");
                var metadata = NightlyJson.ParseText(ReadProofInput(metadataPath), 1024);
                var trusted = Text(metadata, "generation") == generation && PsValue.Eq(PsValue.Prop(metadata, "version"), 1, false)
                    && !PsValue.IsTrue(PsValue.Prop(metadata, "unresolved"))
                    && (!current || expectedMetadataDigest == _inputs[metadataPath]);
                var records = new List<object>();
                var prefix = TestPhaseJournalRead.ReadPrefix(generationDir, 1, false, records, ReadProofInput);
                _unknownExecution |= !trusted || prefix.Corrupt;

                var journalRecords = records.Cast<TestPhaseJournalRecord>().ToArray();
                foreach (var record in journalRecords)
                {
                    if (record.Generation != generation || !string.Equals(record.TimingRoot, timing, PathComparison)
                        || string.IsNullOrEmpty(record.FreshSuite) || string.IsNullOrEmpty(record.FreshChunk))
                    {
                        _unknownExecution = true;
                        continue;
                    }

                    var key = (record.FreshSuite, record.FreshChunk);
                    if (!_journalRows.TryGetValue(key, out var chunk)) _journalRows[key] = chunk = new List<JournalChunk>();
                    var terminal = record.Kind == "chunk" ? NightlyJson.ParseText(record.FreshJson, 1024) : null;
                    chunk.Add(new JournalChunk(record, metadata, terminal, current));
                }
                return (Text(metadata, "parentGeneration"), journalRecords, trusted && !prefix.Corrupt);
            }

            /// <summary>
            /// Only a terminal runner PASS for the stopped pin, run, attempt, suite and chunk can earn fresh credit.
            /// The receipt must bind an exact all-passing TRX by path and digest. Any conflicting evidence vetoes credit
            /// unless it is bound to a proven earlier attempt of the same run. Wall clocks never decide pass credit.
            /// </summary>
            private bool CanEarnPass(object[] projections, List<JournalChunk> journal, IDictionary[] receipts,
                List<TrxObservation> candidates, List<(object Row, string Digest)> timings, string[] ids, string[] planned,
                string run, string attempt, string suite, string chunk)
            {
                if (_unknownExecution || !_projectionCurrent || projections.Length != 1) return false;
                var authority = journal.LastOrDefault(row => row.Current);
                if (authority == null || !JournalIdentity(authority, run, attempt, suite, chunk)
                    || Text(authority.Terminal, "result") != "PASS" || PsValue.Prop(authority.Terminal, "coverageComplete") is not true
                    || PsValue.Prop(authority.Terminal, "testsPassed") is not true) return false;

                var projected = projections[0];
                var path = Text(authority.Terminal, "trx");
                var digest = Text(authority.Terminal, "trxDigest");
                // A new generation can inherit the container header. The terminal row and its generation own the attempt.
                if (Text(_projection, "runId") != authority.Record.HeaderRun || Text(_projection, "attempt") != authority.Record.HeaderAttempt
                    || Text(projected, "runId") != run || Text(projected, "attempt") != attempt
                    || PsValue.IsTrue(PsValue.Prop(projected, "trxMissing")) || PsValue.IsTrue(PsValue.Prop(authority.Terminal, "trxMissing"))
                    || !PassWhenPresent(projected) || PsValue.Prop(projected, "coverageComplete") is not true
                    || PsValue.Prop(projected, "testsPassed") is not true
                    || path != Text(projected, "trx") || digest != Text(projected, "trxDigest")) return false;

                var bound = candidates.SingleOrDefault(candidate => MatchesTrx(authority, candidate));
                if (bound == null || !ValidInterval(bound) || bound.IncompleteCounters || bound.Outcome is not ("Completed" or "Passed")
                    || bound.Rows.Any(row => row.Outcome != "Passed")) return false;

                var earlier = journal.Where(row => !ReferenceEquals(row, authority)).ToArray();
                if (earlier.Any(row => !EarlierAttempt(row, run, attempt, suite, chunk))) return false;
                if (candidates.Any(candidate => candidate != bound && !earlier.Any(row => MatchesTrx(row, candidate)))) return false;
                var timingDigest = Text(authority.Terminal, "timingDigest");
                if (timingDigest.Length > 0 && !timings.Any(timing => timing.Digest == timingDigest)) return false;
                if (timings.Any(timing => timing.Digest == timingDigest
                    ? !TimingConfirms(timing.Row, bound, run, attempt)
                    : !earlier.Any(row => timing.Digest == Text(row.Terminal, "timingDigest")))) return false;
                if (receipts.Any(receipt => !ReceiptConfirms(receipt, bound, run, attempt, suite)
                    && !earlier.Any(row => Text(receipt, "runId") == run && Text(receipt, "attempt") == Text(row.Terminal, "attempt")
                        && Text(receipt, "sha") == SourceSha && Text(receipt, "trxDigest") == Text(row.Terminal, "trxDigest")
                        && candidates.Any(candidate => MatchesTrx(row, candidate) && MatchesPath(Text(receipt, "trx"), candidate))))) return false;

                return ExactRoster(bound, ids, planned, run, attempt, suite, chunk);
            }

            private bool JournalIdentity(JournalChunk row, string run, string attempt, string suite, string chunk) =>
                run.Length > 0 && attempt.Length > 0 && Text(row.Metadata, "source") == SourceSha
                && Text(row.Metadata, "runId") == run && Text(row.Metadata, "attempt") == attempt && SameWhenPresent(row.Metadata, "suite", suite)
                && Text(row.Terminal, "sourceSha") == SourceSha && Text(row.Terminal, "runId") == run && Text(row.Terminal, "attempt") == attempt
                && Text(row.Terminal, "suite") == suite && Text(row.Terminal, "chunk") == chunk;

            private bool EarlierAttempt(JournalChunk row, string run, string attempt, string suite, string chunk) =>
                !row.Current && JournalIdentity(row, run, Text(row.Terminal, "attempt"), suite, chunk)
                && Text(row.Terminal, "result") is "PASS" or "FAIL"
                && int.TryParse(Text(row.Terminal, "attempt"), NumberStyles.None, CultureInfo.InvariantCulture, out var prior)
                && int.TryParse(attempt, NumberStyles.None, CultureInfo.InvariantCulture, out var current) && prior > 0 && prior < current;

            private bool MatchesTrx(JournalChunk row, TrxObservation trx) =>
                Text(row.Terminal, "trx") == Path.GetRelativePath(_root, trx.Path).Replace(Path.DirectorySeparatorChar, '/')
                && Text(row.Terminal, "trxDigest") == _inputs[trx.Path];

            private static bool PassWhenPresent(object evidence) =>
                Text(evidence, "result").Length == 0 || string.Equals(Text(evidence, "result"), "pass", StringComparison.OrdinalIgnoreCase);

            private bool TimingConfirms(object timing, TrxObservation bound, string run, string attempt) =>
                SameWhenPresent(timing, "runId", run) && SameWhenPresent(timing, "attempt", attempt)
                && Text(timing, "lastPhase") == "complete" && Text(timing, "why").Length == 0 && PassWhenPresent(timing)
                && !PsValue.IsTrue(PsValue.Prop(timing, "trxMissing")) && MatchesPath(Text(timing, "trx"), bound);

            private IEnumerable<IDictionary> ReceiptRows(string suite, string chunk) => _receipts
                .SelectMany(inventory => inventory.Rows).Where(row => Text(row, "chunk") == suite + "/" + chunk
                    || (Text(row, "id") == suite && Text(row, "chunk") == chunk));

            private bool ReceiptConfirms(IDictionary receipt, TrxObservation bound, string run, string attempt, string suite) =>
                string.Equals(Text(receipt, "result"), "pass", StringComparison.OrdinalIgnoreCase)
                && Text(receipt, "id") == suite && Text(receipt, "disposition") == "executed" && Text(receipt, "runId") == run
                && Text(receipt, "attempt") == attempt && Text(receipt, "sha") == SourceSha
                && !PsValue.IsTrue(PsValue.Prop(receipt, "timedOut")) && !PsValue.IsTrue(PsValue.Prop(receipt, "skipped"))
                && Text(receipt, "hangCapture").Length == 0 && Text(receipt, "detail").Length == 0
                && (!receipt.Contains("coverageComplete") || PsValue.Prop(receipt, "coverageComplete") is true)
                && (!receipt.Contains("testsPassed") || PsValue.Prop(receipt, "testsPassed") is true)
                && MatchesPath(Text(receipt, "trx"), bound) && Text(receipt, "trxDigest") == _inputs[bound.Path];

            private bool ExactRoster(TrxObservation latest, string[] ids, string[] planned, string run, string attempt, string suite, string chunk)
            {
                if (ids.Length == 0 || ids.Length != latest.Rows.Length || ids.Any(string.IsNullOrWhiteSpace)) return false;
                var expected = ids.ToHashSet(StringComparer.Ordinal);
                if (expected.Count != ids.Length) return false;
                // A manifest supplies discovery UIDs and may also give qualified class names.
                var plannedClasses = planned.ToHashSet(StringComparer.Ordinal);
                if (plannedClasses.Count > 0 && latest.Rows.Any(row => !plannedClasses.Contains(row.ClassName)
                    && !plannedClasses.Contains(NightlyClassNames.Bare(row.ClassName)))) return false;
                if (expected.SetEquals(latest.Rows.Select(row => row.TestId))) return true;

                var key = suite + "/" + chunk;
                var relevant = _receipts.Where(inventory => inventory.Sha == SourceSha && inventory.Refusal.Length == 0)
                    .SelectMany(inventory => inventory.Rows)
                    .Where(row => Text(row, "id") == suite && Text(row, "chunk") == key).ToArray();
                if (relevant.Length != 1) return false;
                var receipt = relevant[0];
                if (Text(receipt, "disposition") != "executed" || Text(receipt, "runId") != run || Text(receipt, "attempt") != attempt
                    || Text(receipt, "sha") != SourceSha || !MatchesPath(Text(receipt, "trx"), latest)
                    || Text(receipt, "trxDigest") != _inputs[latest.Path]) return false;
                try
                {
                    var diagnosticPath = Text(receipt, "executionDiagnostic");
                    if (diagnosticPath.Length == 0) return false;
                    var path = Path.GetFullPath(diagnosticPath, _root);
                    if (!UnderRoot(path, _root) && (_timing == null || !UnderRoot(path, _timing))) return false;
                    var diagnostic = ReadProofInput(path);
                    if (Text(receipt, "executionDiagnosticDigest") != _inputs[path]) return false;
                    var nodes = PsValue.AsArray(PsValue.Prop(NightlyDiagnosticLog.ReadText(diagnostic, "execution", path), "Nodes"));
                    if (nodes.Length != ids.Length || !expected.SetEquals(nodes.Select(node => Text(node, "Uid")))
                        || nodes.Any(node => NightlyClassNames.NormalizedOutcome(Text(node, "State")) != "Passed")) return false;

                    var observed = latest.Rows.Select(row => (row.ClassName, row.MethodName));
                    var mapped = nodes.Select(node => (ClassName: Text(node, "ClassName"), MethodName: Text(node, "Method")));
                    return observed.OrderBy(m => m.ClassName, StringComparer.Ordinal).ThenBy(m => m.MethodName, StringComparer.Ordinal)
                        .SequenceEqual(mapped.OrderBy(m => m.ClassName, StringComparer.Ordinal).ThenBy(m => m.MethodName, StringComparer.Ordinal));
                }
                catch (Exception e) when (UnusableProof(e)) { return false; }
            }

            private static bool UnusableProof(Exception e) =>
                (e is NightlyRefusal || e is IOException || e is UnauthorizedAccessException || e is JsonException
                    || e is ArgumentException || e is InvalidOperationException || e is FormatException || e is InvalidCastException)
                && Message(e) != "evidence-link";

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
            private string ReadInput(string path, bool tolerate)
            {
                var full = HistoryLinkCache.FullPath(path);
                if (!UnderRoot(full, _root) && !(_timing != null && UnderRoot(full, _timing))) throw new NightlyRefusal("seed-input-outside-source");
                NoLink(_links, full, _force);
                string digest, text;
                try
                {
                    digest = Sha(full);
                    var inventoried = _initialInventory.InputDigest(full);
                    if (inventoried == null) _decisionInputUninventoried = true;
                    else if (inventoried != digest) _decisionInputsChanged = true;
                    var bytes = File.ReadAllBytes(full);
                    if (!string.Equals(TestPhaseRecords.Sha256Hex(bytes), digest, StringComparison.Ordinal)) throw new NightlyRefusal("seed-source-changed");
                    using (var reader = new StreamReader(new MemoryStream(bytes))) text = reader.ReadToEnd();
                    _barrier?.Invoke(full);
                    NoLink(_links, full, _force);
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
                return text;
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

            // A summary value fills an identity the caller left empty, and refuses one that differs.
            private static void Adopt(object summary, string field, ref string current, string mismatch)
            {
                var value = PsValue.Prop(summary, field);
                if (!PsValue.IsTrue(value)) return;
                var text = PsValue.Str(value);
                if (!string.IsNullOrEmpty(current) && !string.Equals(current, text, StringComparison.Ordinal)) throw new NightlyRefusal(mismatch);
                if (string.IsNullOrEmpty(current)) current = text;
            }

            private static void Claim(object owner, string field, ref string current)
            {
                var value = PsValue.Str(PsValue.Prop(owner, field));
                if (string.IsNullOrEmpty(value)) return;
                if (!string.IsNullOrEmpty(current) && !string.Equals(current, value, StringComparison.Ordinal)) throw new NightlyRefusal("seed-owner-identity-mismatch");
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
