// The stopped-run seed's files: the builder (Export, behind export-nightly-stopped-run-seed), the reader, the content
// hash, the summary prefix and the timing root. Scripts call these directly; there is no PowerShell layer.
//
// Same checks, same refusal texts: the walk and every read are link-checked (HistoryLinkCache), every input is hashed
// before and after it is read and again before the seed is written (chunk-file drift marks that chunk unfinished; plan,
// owner and summary-prefix drift refuses), and the output must lie outside the run and timing directories. The seed's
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

        private static string ResolveTimingRoot(string runRoot, string timingPath, string runId, bool forceWindows, string candidateLogs = null)
        {
            if (string.IsNullOrWhiteSpace(timingPath)) throw new NightlyRefusal("seed-timing-missing");
            var full = HistoryLinkCache.FullPath(timingPath);
            var id = HistoryNodeIdentity.Read(full, forceWindows);
            if (id.Missing) throw new NightlyRefusal("seed-timing-missing");
            if (id.Unreadable) throw new NightlyRefusal("evidence-unreadable");
            if (id.Linked || !id.Directory) throw new NightlyRefusal("evidence-link");
            var parent = candidateLogs ?? HistoryLinkCache.FullPath(Path.GetDirectoryName(HistoryLinkCache.FullPath(runRoot)));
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
            string sourceSha, string timingRoot) =>
            Export(runDirectory, outputPath, sourceRunId, sourceCandidateId, sourceSha, timingRoot, out _, out _);

        internal static object Export(string runDirectory, string outputPath, string sourceRunId, string sourceCandidateId,
            string sourceSha, string timingRoot, out IReadOnlyDictionary<string, double> durations, out IReadOnlyDictionary<string, string> cases)
        {
            HistoryLinkCache.Reset();
            var export = new SeedExport(HistoryLinkCache.Current, HistoryNodeIdentity.ForceWindows, ReadBarrier)
            {
                SourceRunId = sourceRunId ?? "", SourceCandidateId = sourceCandidateId ?? "", SourceSha = sourceSha ?? "",
            };
            var path = export.Run(runDirectory, outputPath, timingRoot ?? "");
            durations = export.Durations;
            cases = export.Cases;
            return PsValue.Record(("Path", path), ("Digest", Sha(path)));
        }

        // Recompute the same evidence payload without creating a second envelope on disk.
        internal static string ReplayPayload(string run, string timing, string id, string candidate, string sha)
        {
            var export = new SeedExport(new HistoryLinkCache(), HistoryNodeIdentity.ForceWindows, null)
            {
                SourceRunId = id, SourceCandidateId = candidate, SourceSha = sha,
            };
            return export.Run(run, null, timing);
        }

        // Resolve the whole stopped attempt once, before re-entry can change any of its evidence.
        internal static HashSet<string> ReusableNative(string directory, NightlyRunOptions run)
        {
            var export = new SeedExport(new HistoryLinkCache(), HistoryNodeIdentity.ForceWindows, null)
            {
                SourceRunId = run.RunId, SourceCandidateId = run.CandidateId, SourceSha = run.ExpectedSha,
                ResumeAttempt = run.Attempt.ToString(CultureInfo.InvariantCulture),
            };
            export.Run(directory, null, run.TimingRoot);
            return export.Reusable;
        }

        private sealed class SeedExport
        {
            private readonly HistoryLinkCache _links;
            private readonly bool _force;
            private readonly Action<string> _barrier;
            private readonly Dictionary<string, string> _inputs = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _chunkInputs = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _absent = new(StringComparer.Ordinal);
            private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
            private readonly HashSet<string> _unreadable = new(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _inputIssues = new(StringComparer.Ordinal);
            public readonly Dictionary<string, double> Durations = new(StringComparer.Ordinal);
            /// <summary>CARD-2741: each planned group's RcImpactSelection.CaseDigest of its plannedTestIds, by suite/chunk.</summary>
            public readonly Dictionary<string, string> Cases = new(StringComparer.Ordinal);
            public readonly HashSet<string> Reusable = new(StringComparer.Ordinal);
            public string ResumeAttempt;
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
                if (string.IsNullOrWhiteSpace(runDirectory) || outputPath != null && string.IsNullOrWhiteSpace(outputPath)) throw new NightlyRefusal("seed-path-required");
                _root = HistoryLinkCache.FullPath(runDirectory);
                if (string.IsNullOrEmpty(_root) || string.Equals(_root, Path.GetPathRoot(_root), StringComparison.Ordinal)) throw new NightlyRefusal("seed-source-root-refused");
                var output = outputPath == null ? null : Path.GetFullPath(outputPath);
                if (output != null && UnderRoot(output, _root)) throw new NightlyRefusal("seed-output-inside-source");
                NoLink(_links, _root, _force);
                if (output != null) NoLink(_links, output, _force);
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
                else
                {
                    // A stopped executor leaves its full identity. Use it before the short-ID
                    // fallback, which cannot distinguish siblings or represent every legal ID.
                    var ownerPath = Path.Combine(_root, "owner.json");
                    if (File.Exists(ownerPath))
                    {
                        NoLink(_links, ownerPath, _force);
                        var owner = NightlyJson.ParseText(ReadInput(ownerPath, false), 1024, true) ?? throw new NightlyRefusal("seed-owner-schema");
                        Claim(owner, "runId", ref SourceRunId);
                        declaredTiming = PsValue.Str(PsValue.Prop(owner, "timingRoot"));
                    }
                }
                var boundTiming = !string.IsNullOrEmpty(timingRoot);
                if (!string.IsNullOrWhiteSpace(declaredTiming))
                {
                    if (boundTiming && !string.Equals(HistoryLinkCache.FullPath(timingRoot), HistoryLinkCache.FullPath(declaredTiming), StringComparison.Ordinal))
                        throw new NightlyRefusal("seed-timing-conflict");
                    timingRoot = declaredTiming;
                }
                else if (!boundTiming && !Directory.EnumerateFiles(_root).Select(Path.GetFileName)
                    .Any(file => IsPlanFile(file) || file == "groups-planned.json"))
                    timingRoot = FindTimingSibling(_root, SourceRunId, _force);
                if (!string.IsNullOrEmpty(timingRoot))
                {
                    var logs = ResumeAttempt != null && boundTiming ? IncrementalLogs() : null;
                    _timing = ResolveTimingRoot(_root, timingRoot, SourceRunId, _force, logs);
                    if (string.IsNullOrEmpty(SourceRunId)) SourceRunId = Path.GetFileName(_timing).Substring(7);
                }
                if (output != null && _timing != null && UnderRoot(output, _timing)) throw new NightlyRefusal("seed-output-inside-source");

                // The run directory and its admitted timing directory: every entry link-checked.
                var walk = _links.Walk(_timing != null ? new[] { _root, _timing } : new[] { _root }, _force);
                if (walk.Refusal != null) throw new NightlyRefusal(walk.Refusal);
                var files = walk.Files;
                var planRoot = _timing ?? _root;
                var plans = new List<HistoryWalkFile>();
                foreach (var file in files) if (string.Equals(file.DirectoryName, planRoot, StringComparison.Ordinal) && IsPlanFile(file.Name)) plans.Add(file);
                plans.Sort((a, b) => ByName(a.FullName, b.FullName));
                if (plans.Count == 0)
                    foreach (var file in files) if (string.Equals(file.DirectoryName, planRoot, StringComparison.Ordinal) && string.Equals(file.Name, "groups-planned.json", StringComparison.Ordinal)) plans.Add(file);

                var observed = DateTimeOffset.MinValue;
                var runStart = StoppedSeed.Utc(PsValue.Prop(summaryPrefix?.Document, "startedAt"));
                var runEnd = StoppedSeed.Utc(PsValue.Prop(summaryPrefix?.Document, "completedAt"));
                if (summaryPrefix != null)
                    foreach (var field in new[] { "startedAt", "completedAt" }) Later(ref observed, StoppedSeed.Utc(PsValue.Prop(summaryPrefix.Document, field)));
                foreach (var ownerFile in files)
                {
                    if (!string.Equals(ownerFile.DirectoryName, _root, StringComparison.Ordinal) || !OwnerFile.IsMatch(ownerFile.Name)) continue;
                    var owner = NightlyJson.ParseText(ReadInput(ownerFile.FullName, false), 1024, true) ?? throw new NightlyRefusal("seed-owner-schema");
                    Claim(owner, "runId", ref SourceRunId);
                    Claim(owner, "candidateId", ref SourceCandidateId);
                    Claim(owner, "sha", ref SourceSha);
                    var ownerStart = StoppedSeed.Utc(PsValue.Prop(owner, "startedAt"));
                    runStart ??= ownerStart;
                    Later(ref observed, ownerStart);
                }

                var documents = new List<object>();
                var plannedFiles = new HashSet<string>(StringComparer.Ordinal);
                var planDigests = new Dictionary<object, string>();
                foreach (var file in plans)
                {
                    var document = NightlyJson.ParseText(ReadInput(file.FullName, false), 1024, true) ?? throw new NightlyRefusal("seed-plan-schema");
                    documents.Add(document);
                    planDigests[document] = _inputs[file.FullName];
                    foreach (var group in PsValue.AsArray(PsValue.Prop(document, "groups")))
                        plannedFiles.Add(PsValue.Str(PsValue.Prop(document, "suite")) + "-" + PsValue.Str(PsValue.Prop(group, "chunk")) + ".trx");
                }
                if (documents.Count > 0)
                {
                    if (string.IsNullOrEmpty(SourceRunId)) SourceRunId = PsValue.Str(PsValue.Prop(documents[0], "runId"));
                    if (string.IsNullOrEmpty(SourceSha)) SourceSha = PsValue.Str(PsValue.Prop(documents[0], "sourceDigest"));
                }
                var resolver = new ChunkEvidenceResolver(_root, _timing, SourceRunId, SourceSha, runStart, runEnd, files, ReadChunkInput);
                foreach (var (suite, chunk) in resolver.FailedCommands())
                {
                    if (!SuiteId.IsMatch(suite) || !ChunkId.IsMatch(chunk) || plannedFiles.Contains(suite + "-" + chunk + ".trx")) continue;
                    var group = PsValue.Record(("chunk", chunk), ("classes", Array.Empty<string>()), ("plannedTestIds", Array.Empty<object>()),
                        ("command", true));
                    documents.Add(PsValue.Record(("version", 1), ("runId", SourceRunId), ("sourceDigest", SourceSha),
                        ("suite", suite), ("groups", new object[] { group })));
                }
                if (documents.Count == 0) throw new NightlyRefusal("seed-plan-missing");
                // A stopped run can retain a TRX whose historical group row is missing. Keep its identities
                // independently of plan lookup; missing membership elsewhere must never erase a resolvable failure. Only
                // supervisor per-chunk names at the supplied root are admitted, never nested discovery/diagnostic TRX files.
                var trxFiles = new List<HistoryWalkFile>();
                foreach (var file in files)
                    if (string.Equals(file.DirectoryName, _root, StringComparison.OrdinalIgnoreCase) && string.Equals(file.Extension, ".trx", StringComparison.Ordinal)) trxFiles.Add(file);
                trxFiles.Sort((a, b) => ByName(a.Name, b.Name));
                foreach (var trxFile in trxFiles)
                {
                    // A planned antiphon-scripts group also matches the older antiphon-<chunk> pattern.
                    // Resolve the complete producer filename before trying the orphan heuristic.
                    if (plannedFiles.Contains(trxFile.Name)) continue;
                    var match = OrphanTrx.Match(trxFile.Name);
                    if (!match.Success) continue;
                    var orphanSuite = match.Groups[1].Value;
                    var orphanChunk = match.Groups[2].Value;
                    var group = PsValue.Record(("chunk", orphanChunk), ("classes", Array.Empty<string>()),
                        ("plannedTestIds", Array.Empty<object>()), ("fromTrxOnly", true));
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
                        var suite = PsValue.Str(PsValue.Prop(plan, "suite"));
                        var chunk = PsValue.Str(PsValue.Prop(group, "chunk"));
                        var key = suite + "/" + chunk;
                        if (!SuiteId.IsMatch(suite) || !ChunkId.IsMatch(chunk)) throw new NightlyRefusal("seed-plan-identity");
                        if (!seen.Add(key)) throw new NightlyRefusal("seed-plan-duplicate");
                        var orphan = PsValue.IsTrue(PsValue.Prop(group, "fromTrxOnly"));
                        var classes = DispatchSchedule.OrdinalStrings(PsValue.AsArray(PsValue.Prop(group, "classes"))
                            .Select(cls => (object)NightlyClassNames.Bare(PsValue.Str(cls))).ToList());
                        var ids = PsValue.AsArray(PsValue.Prop(group, "plannedTestIds")).Select(PsValue.Str).ToArray();
                        Cases[key] = RcImpactSelection.CaseDigest(ids);
                        var attempt = PsValue.Str(PsValue.Prop(plan, "attempt"));
                        var verdict = resolver.Resolve(suite, chunk, attempt, planDigests.GetValueOrDefault(plan),
                            PsValue.Str(PsValue.Prop(plan, "assemblyDigest")), ids, classes);
                        if (verdict.Journaled && attempt == ResumeAttempt) Reusable.Add(key);
                        Later(ref observed, verdict.Last);
                        Later(ref observed, verdict.Observed);
                        if (verdict.Seconds.HasValue) Durations[key] = verdict.Seconds.Value;
                        var row = new OrderedDictionary
                        {
                            { "suite", suite }, { "chunk", chunk }, { "classes", verdict.Classes ?? classes },
                            { "membershipSource", orphan ? "trx-without-plan-row" : PsValue.IsTrue(PsValue.Prop(group, "command")) ? "summary" : "plan" },
                            { "completed", verdict.Completed }, { "started", verdict.State != ChunkEvidenceResolver.Untouched },
                            { "lastRunAtUtc", verdict.Last?.ToString("o", CultureInfo.InvariantCulture) },
                        };
                        if (verdict.Unfinished.Length > 0) row["unfinishedReason"] = verdict.Unfinished;
                        if (verdict.Portable) SetVerdict(row, verdict.State, verdict.Reason);
                        foreach (var item in verdict.Methods ?? Array.Empty<TrxIdentity>())
                        {
                            var cls = NightlyClassNames.Bare(item.ClassName);
                            if (failedKeys.Add(key + "\0" + cls + "\0" + item.MethodName))
                                failed.Add(new OrderedDictionary
                                {
                                    { "suite", suite }, { "chunk", chunk }, { "className", cls },
                                    { "method", item.MethodName }, { "outcome", item.Outcome },
                                });
                        }
                        chunks.Add(row);
                    }
                }
                if (ResumeAttempt == null && (string.IsNullOrEmpty(SourceRunId) || string.IsNullOrEmpty(SourceCandidateId) || !Sha40.IsMatch(SourceSha ?? "") || observed == DateTimeOffset.MinValue))
                    throw new NightlyRefusal("seed-source-identity-or-time-missing: supply source candidate/run/sha where owner metadata is absent");

                // Check read bytes, missing inputs and the historical candidate set before exposing any methods.
                foreach (var path in _inputs.Keys.ToArray())
                {
                    NoLink(_links, path, _force);
                    if (MatchesInput(path, _inputs[path])) continue;
                    if (!_chunkInputs.TryGetValue(path, out var changedKey)) throw new NightlyRefusal("seed-source-changed");
                    _inputs.Remove(path);
                    _changed.Add(changedKey);
                    RecordInputIssue(path, changedKey, "changed");
                }
                foreach (var missing in _absent)
                    if (ChunkPresent(missing.Key)) _changed.Add(missing.Value);
                var alternateDirectory = Path.Combine(_root, ".watch-qual-verdicts");
                var originalAlternates = ChunkEvidenceResolver.IndexAlternates(_root, files);
                if (ChunkPresent(alternateDirectory))
                {
                    var after = _links.Walk(new[] { alternateDirectory }, _force);
                    if (after.Refusal != null) throw new NightlyRefusal(after.Refusal);
                    var currentAlternates = ChunkEvidenceResolver.IndexAlternates(_root, after.Files);
                    foreach (var row in chunks)
                    {
                        var name = row["suite"] + "-" + row["chunk"] + ".trx";
                        var before = originalAlternates.GetValueOrDefault(name) ?? Array.Empty<string>();
                        var now = currentAlternates.GetValueOrDefault(name) ?? Array.Empty<string>();
                        if (!before.SequenceEqual(now)) _changed.Add(row["suite"] + "/" + row["chunk"]);
                    }
                }
                else if (originalAlternates.Count > 0) _changed.Add(null);
                foreach (var row in chunks)
                {
                    var key = row["suite"] + "/" + row["chunk"];
                    var changed = _changed.Contains(null) || _changed.Contains(key);
                    if (!changed && !_unreadable.Contains(null) && !_unreadable.Contains(key)) continue;
                    var reason = changed ? "evidence-changed" : "attempt-ambiguous";
                    row["completed"] = false;
                    row["started"] = true;
                    row["unfinishedReason"] = _inputIssues.GetValueOrDefault(key) ?? reason;
                    SetVerdict(row, ChunkEvidenceResolver.Unrun, reason);
                    Reusable.Remove(key);
                    Durations.Remove(key);
                    failed.RemoveAll(item => item["suite"] + "/" + item["chunk"] == key);
                }
                if (summaryPrefix != null && !string.Equals(PrefixSha(summaryPath, summaryPrefix.Length), summaryPrefix.Sha, StringComparison.Ordinal))
                    throw new NightlyRefusal("seed-summary-tampered");
                if (ResumeAttempt != null) return null;

                // Only changed evidence needs the additive replay shape. Every row has an explicit decision in that shape.
                var extended = chunks.Any(row => row.Contains("verdict"));
                if (extended)
                    foreach (var row in chunks.Where(row => !row.Contains("verdict")))
                    {
                        var hasFailure = failedKeys.Any(key => key.StartsWith(row["suite"] + "/" + row["chunk"] + "\0", StringComparison.Ordinal));
                        SetVerdict(row, hasFailure ? ChunkEvidenceResolver.Failed : (bool)row["completed"]
                            ? ChunkEvidenceResolver.Passed : ChunkEvidenceResolver.Untouched, "");
                    }

                var evidencePaths = new List<string>(_inputs.Keys);
                evidencePaths.Sort(ByName);
                var evidence = new List<object>();
                foreach (var path in evidencePaths)
                {
                    if (!extended && _chunkInputs.ContainsKey(path) && !LegacyChunkInput(path)) continue;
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
                if (output == null) return SeedJson.Text(payload, false);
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
                using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                return output;
            }

            // Only the selection binding can admit a separate candidate logs tree. A summary
            // alone cannot redirect a stopped-run export outside its usual sibling boundary.
            private string IncrementalLogs()
            {
                var execution = new DirectoryInfo(_root);
                var run = execution.Parent;
                var candidate = run?.Parent?.Parent;
                if (candidate?.Parent?.Name != "candidates" || run.Parent.Name != "attempts"
                    || run.Name != SourceRunId || execution.Name != "incremental-tests-" + ResumeAttempt
                    || !string.IsNullOrEmpty(SourceCandidateId) && candidate.Name != SourceCandidateId)
                    throw new NightlyRefusal("seed-timing-outside");
                return Path.Combine(candidate.FullName, "logs");
            }

            private static bool MatchesInput(string path, string digest)
            {
                try { return string.Equals(Sha(path), digest, StringComparison.Ordinal); }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { return false; }
            }

            private bool LegacyChunkInput(string path) => Path.GetDirectoryName(path) == _root
                && (path.EndsWith(".trx", StringComparison.Ordinal) || path.EndsWith(".timing.json", StringComparison.Ordinal));

            private static void SetVerdict(OrderedDictionary row, string state, string reason) =>
                row["verdict"] = PsValue.Record(("state", state), ("reason", reason));

            private (string Text, string Digest) ReadChunkInput(string path, string key)
            {
                if (!ChunkPresent(path))
                {
                    _absent.TryAdd(path, key);
                    return (null, null);
                }
                try
                {
                    if (path == Path.Combine(_root, "summary.json") && new FileInfo(path).Length > PrefixLimit)
                        return ("", null); // An oversized bulk summary cannot prove a terminal result.
                    var text = ReadInput(path, true);
                    _chunkInputs.TryAdd(path, key);
                    return (text, _inputs[path]);
                }
                catch (NightlyRefusal exception) when (exception.Message == "seed-source-changed" || exception.Message == "seed-chunk-unreadable"
                    || exception.Message == "evidence-unreadable")
                {
                    if (exception.Message == "seed-source-changed") _changed.Add(key);
                    else _unreadable.Add(key);
                    RecordInputIssue(path, key, exception.Message == "seed-source-changed" ? "changed" : "unreadable");
                    return (null, null);
                }
            }

            private void RecordInputIssue(string path, string key, string issue)
            {
                if (key == null) return;
                var kind = path.EndsWith(".trx", StringComparison.Ordinal) ? "trx"
                    : path.EndsWith(".timing.json", StringComparison.Ordinal) ? "timing" : "attempt";
                _inputIssues.TryAdd(key, kind + "-" + issue);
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
                    text = File.ReadAllText(full);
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

        internal static XmlDocument LoadXml(string text)
        {
            var doc = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                doc.Load(reader);
            return doc;
        }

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
