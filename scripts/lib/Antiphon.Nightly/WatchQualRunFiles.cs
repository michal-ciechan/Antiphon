// Read-only inputs for watch-qual --follow. Paths and records are bound before the watcher writes its scratch state.
#nullable enable annotations
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using static Antiphon.Nightly.RcQualificationRecords;

namespace Antiphon.Nightly
{
    internal sealed class WatchQualRunFiles(IFileSystem files, string logDir, string heartbeatPath, string timingRoot)
    {
        private const string Dispatch = "dispatch-schedule.json";
        private const string Active = "active-chunk.json";
        private const string Identity = "supervisor-identity.json";
        private const string OwnState = "own-last-run.json";
        private const string CommissionExit = "commission-exit.txt";
        private static readonly Regex RunName = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant);
        private static readonly Regex SuiteName = new(@"\A[a-z0-9][a-z0-9-]{0,40}\z", RegexOptions.CultureInvariant);
        private static readonly Regex ChunkName = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,200}\z", RegexOptions.CultureInvariant);
        private static readonly string[] TrxFailureCounters = ["failed", "error", "timeout", "aborted"];

        private readonly string _taskDir = files.Path.GetDirectoryName(heartbeatPath)!;
        private readonly Dictionary<string, (string Stamp, ChunkObservation Observation)> _trx = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Stamp, ChunkObservation Observation)> _timings = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Stamp, Dictionary<string, double> Costs)> _plans = new(StringComparer.Ordinal);
        private (string Stamp, JsonElement Value)? _summary;

        internal sealed record Chunk(string Suite, string Id)
        {
            public string Name => Suite + "-" + Id;
            public bool IsCommand => this is { Id: "all", Suite: "client" or "scripts" };
        }

        internal sealed record Schedule(string RunId, string? Attempt, Dictionary<string, Chunk> Chunks);
        internal sealed record Heartbeat(DateTime Stamp, JsonElement? Supervisor);
        internal sealed record RunningChunk(Chunk Chunk, DateTime Started, string Generation);
        internal sealed record Terminal(int Exit, bool TestsPassed, bool CoverageComplete, string? AbortReason = null);
        internal sealed record TestFailure(string Name, string Message, int ResultIndex);
        internal sealed record ChunkResult(string Status, string? FailureDigest = null)
        {
            public static readonly ChunkResult Pending = new("pending");
        }

        internal sealed record ChunkObservation(ChunkResult Result, bool HasTrx, TestFailure[] Failures,
            RunningChunk? Running = null, string? FailureReason = null, bool AllSkipTrx = false,
            bool? AllSkipsApproved = null)
        {
            public static readonly ChunkObservation Pending = new(ChunkResult.Pending, false, []);
            public bool IsFailure => Result.Status == "failed";

            public ChunkObservation WithFailureReason(string reason)
            {
                var evidence = Failures.Length == 0 ? reason : reason + ":" + Result.FailureDigest;
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence)));
                return this with { Result = new ChunkResult("failed", digest), FailureReason = reason };
            }
        }

        internal Schedule ReadSchedule()
        {
            var path = files.Path.Combine(logDir, Dispatch);
            var record = ReadRecord(files, path, required: true);
            var runId = StringField(record, "runId");
            if (StringField(record, "format") != "antiphon-nightly-dispatch-v1" || runId == null || !RunName.IsMatch(runId)
                || Member(record, "entries") is not { ValueKind: JsonValueKind.Array } entries
                || (entries.GetArrayLength() == 0 && Member(record, "preparationComplete")?.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                throw new InvalidDataException(path + ": invalid qualification dispatch schedule (format, runId or entries).");

            var chunks = new Dictionary<string, Chunk>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries.EnumerateArray())
            {
                var chunk = ReadChunkIdentity(entry, path);
                if (!chunks.TryAdd(chunk.Name, chunk))
                    throw new InvalidDataException(path + ": duplicate scheduled chunk " + chunk.Name + ".");
            }
            return new Schedule(runId, StringField(record, "attempt"), chunks);
        }

        internal Heartbeat ReadHeartbeat(Schedule schedule)
        {
            var record = ReadRecord(files, heartbeatPath, required: true);
            var stamp = Time(Member(record, "observedAtUtc")) ?? Time(Member(record, "utc"));
            if (stamp == null) throw new InvalidDataException(heartbeatPath + ": invalid heartbeat timestamp.");
            var run = Member(record, "runId");
            if (run != null) RequireRun(record, schedule, heartbeatPath);

            var identityPath = files.Path.Combine(_taskDir, Identity);
            var identity = ReadRecord(files, identityPath);
            // The compiled supervisor heartbeat in pinned candidates omits runId. Its adjacent
            // supervisor identity supplies it. An explicit heartbeat runId always has to match.
            if (identity != null) RequireRun(identity, schedule, identityPath);
            if (run == null && identity == null)
                throw new InvalidDataException(heartbeatPath + ": runId missing and no " + Identity + " to bind it.");
            return new Heartbeat(stamp.Value, identity);
        }

        internal void VerifyTimingRoot(Schedule schedule)
        {
            var bound = false;
            foreach (var leaf in new[] { "groups-planned-index.json", Active })
            {
                var path = files.Path.Combine(timingRoot, leaf);
                var record = ReadRecord(files, path);
                if (record == null) continue;
                RequireRun(record, schedule, path);
                bound = true;
            }

            if (!bound && !JournalBindsTimingRoot(schedule))
                throw new InvalidDataException(timingRoot + ": no qualification timing record binds this root to runId " + schedule.RunId + ".");
        }

        private bool JournalBindsTimingRoot(Schedule schedule)
        {
            // The producer opens this journal before dispatch, even when no chunks are scheduled.
            var journal = TestPhaseJournal.JournalRoot(timingRoot);
            var path = files.Path.Combine(journal, "current.json");
            var pointer = ReadRecord(files, path);
            if (pointer == null) return false;
            var generation = StringField(pointer, "generation");
            if (!Guid.TryParseExact(generation, "N", out _)
                || !OperatorRcStatus.SamePath(files, StringField(pointer, "timingRoot"), timingRoot))
                throw new InvalidDataException(path + ": invalid timing journal binding.");

            path = files.Path.Combine(journal, generation!, "metadata.json");
            var metadata = ReadRecord(files, path, required: true);
            RequireRun(metadata, schedule, path);
            if (StringField(metadata, "generation") != generation)
                throw new InvalidDataException(path + ": generation differs from timing journal pointer.");
            return true;
        }

        internal bool StatePathOverlapsInputs(string path)
        {
            for (var parent = files.Path.GetDirectoryName(path); parent != null; parent = files.Path.GetDirectoryName(parent))
                if (OperatorRcStatus.SamePath(files, parent, logDir) || OperatorRcStatus.SamePath(files, parent, timingRoot))
                    return true;
            return OperatorRcStatus.SamePath(files, path, heartbeatPath)
                || new[] { Identity, OwnState, CommissionExit, "supervisor.log" }
                       .Any(leaf => OperatorRcStatus.SamePath(files, path, files.Path.Combine(_taskDir, leaf)));
        }

        internal ChunkObservation? ObserveTrx(Chunk chunk, DateTime now, int minAgeSeconds)
        {
            var path = files.Path.Combine(logDir, chunk.Name + ".trx");
            var stamp = StampIfPresent(files, path);
            if (stamp == null)
            {
                _trx.Remove(chunk.Name);
                return ChunkObservation.Pending;
            }

            if (_trx.TryGetValue(chunk.Name, out var cached) && cached.Stamp == stamp) return cached.Observation;
            if ((now - files.File.GetLastWriteTimeUtc(path)).TotalSeconds < minAgeSeconds && minAgeSeconds > 0)
                return null;

            using var stream = OpenSharedRead(files, path);
            using var xml = XmlReader.Create(stream, WatchQual.TrxReaderSettings());
            var (document, ns) = WatchQual.ReadCompleteTrx(xml);
            var failed = document.SelectNodes(WatchQual.FailedResults, ns)!.Cast<XmlElement>().ToHashSet();
            var rows = document.SelectNodes("//t:UnitTestResult", ns)!.Cast<XmlElement>().ToArray();
            var failures = rows.Select((row, index) => (Row: row, Index: index + 1))
                .Where(result => failed.Contains(result.Row))
                .Select(result => new TestFailure(result.Row.GetAttribute("testName"),
                    result.Row.SelectSingleNode("t:Output/t:ErrorInfo/t:Message", ns)?.InnerText ?? "", result.Index))
                .ToArray();

            ChunkObservation observation;
            if (failures.Length > 0)
            {
                // Retain the existing state digest for row failures. The index only locates the full result.
                var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    failures.Select(row => new { row.Name, row.Message }))));
                observation = new ChunkObservation(new ChunkResult("failed", digest), true, failures);
            }
            else
            {
                var hasPassed = rows.Any(row => row.GetAttribute("outcome") == "Passed");
                observation = new ChunkObservation(new ChunkResult(hasPassed ? "passed" : "completed"), true, []);
                var summary = (XmlElement)document.SelectSingleNode("/t:TestRun/t:ResultSummary", ns)!;
                var counters = (XmlElement?)summary.SelectSingleNode("t:Counters", ns);
                if (summary.GetAttribute("outcome") is not ("Completed" or "Passed")
                    || TrxFailureCounters.Any(name => ReadTrxCounter(counters, name) > 0))
                    observation = observation.WithFailureReason("trx-summary-failed");
                else if (!chunk.IsCommand && ReadTrxCounter(counters, "executed") == 0)
                    observation = observation.WithFailureReason("no-tests-executed");

                if (observation.IsFailure && !chunk.IsCommand && rows.Length > 0
                    && rows.All(row => row.GetAttribute("outcome") == "NotExecuted")
                    && ReadTrxCounter(counters, "executed") == 0 && ReadTrxCounter(counters, "passed") is null or 0
                    && !TrxFailureCounters.Any(name => ReadTrxCounter(counters, name) > 0))
                    observation = observation with { AllSkipTrx = true };
            }

            VerifyStamp(path, stamp);
            _trx[chunk.Name] = (stamp, observation);
            return observation;
        }

        private static int? ReadTrxCounter(XmlElement? counters, string name)
        {
            if (counters == null || !counters.HasAttribute(name)) return null;
            if (int.TryParse(counters.GetAttribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out var count)) return count;
            throw new InvalidDataException("invalid TRX counter " + name + ".");
        }

        internal ChunkObservation ObserveTiming(Schedule schedule, Chunk chunk)
        {
            var path = files.Path.Combine(logDir, chunk.Name + ".timing.json");
            var stamp = StampIfPresent(files, path);
            if (stamp == null)
            {
                _timings.Remove(chunk.Name);
                return ChunkObservation.Pending;
            }
            if (_timings.TryGetValue(chunk.Name, out var cached) && cached.Stamp == stamp) return cached.Observation;

            var timing = ReadRecord(files, path, required: true);
            if (ReadChunkIdentity(timing, path) != chunk)
                throw new InvalidDataException(path + ": timing belongs to another chunk.");
            var phase = StringField(timing, "lastPhase");
            // The producer uses these values when a command has no TRX or timing metrics are unavailable.
            // Other nonempty reasons, including launch failures and new producer reasons, report a failure.
            var reason = StringField(timing, "why") switch
            {
                null or "" or QualificationTiming.RefusedWhy => null,
                "no-trx:client" when chunk is { Suite: "client", Id: "all" } => null,
                "no-trx:scripts" when chunk is { Suite: "scripts", Id: "all" } => null,
                var failure => failure,
            };
            if (phase == null)
                throw new InvalidDataException(path + ": invalid timing phase.");
            if (phase == "complete" && Time(Member(timing, "completedAt")) == null)
                throw new InvalidDataException(path + ": invalid timing completion.");

            var observation = ChunkObservation.Pending;
            if (reason != null || phase == "timeout")
                observation = observation.WithFailureReason(reason ?? "timeout");
            else if (phase == "complete")
            {
                if (chunk.IsCommand)
                    observation = new ChunkObservation(new ChunkResult("completed"), false, []);
                var verdict = Member(timing, "allSkipVerdict");
                if (StringField(verdict, "runId") == schedule.RunId
                    && (StringField(verdict, "attempt") ?? "") == (schedule.Attempt ?? "")
                    && Member(verdict, "approved") is { } approved && IsBool(approved))
                    observation = observation with { AllSkipsApproved = approved.GetBoolean() };
            }
            else if (chunk.IsCommand && Time(Member(timing, "startedAt")) is DateTime started)
                observation = observation with { Running = new RunningChunk(chunk, started, chunk.Name) };

            VerifyStamp(path, stamp);
            _timings[chunk.Name] = (stamp, observation);
            return observation;
        }

        internal ChunkObservation? ObserveAllSkipTrx(Schedule schedule, Chunk chunk, ChunkObservation trx,
            ChunkObservation? timing, bool runCompleted)
        {
            // The TRX is written before the runner decides if every skip is approved.
            var approved = timing?.AllSkipsApproved;
            if (approved == null && !runCompleted) return null;
            if (approved ?? SummaryApprovedAllSkips(schedule, chunk))
                return new ChunkObservation(new ChunkResult("completed"), true, []);
            return trx;
        }

        private bool SummaryApprovedAllSkips(Schedule schedule, Chunk chunk)
        {
            // Older run producers only recorded the tolerated exit in the final summary.
            var path = files.Path.Combine(logDir, "summary.json");
            var summary = ReadSummary(path);
            if (summary == null) return false;
            RequireRun(summary, schedule, path);
            return Time(Member(summary, "completedAt")) != null
                && Member(summary, "suites") is { ValueKind: JsonValueKind.Array } suites
                && suites.EnumerateArray().Any(row => StringField(row, "id") == chunk.Suite
                    && StringField(row, "chunk") == chunk.Id
                    && StringField(row, "result") == "pass"
                    && Member(row, "processExitTolerated")?.ValueKind == JsonValueKind.True
                    && Member(row, "timedOut")?.ValueKind == JsonValueKind.False
                    && MatchesLegacySkipAttempt(schedule, summary, row));
        }

        private static bool MatchesLegacySkipAttempt(Schedule schedule, JsonElement? summary, JsonElement row)
        {
            var rowRun = Member(row, "runId");
            if (string.IsNullOrWhiteSpace(schedule.Attempt) || (Present(rowRun) && Str(rowRun) != schedule.RunId))
                return false;

            // A selection can store the attempt as a number, while the dispatch and stamped row use strings.
            var attempts = new[] { Member(summary, "attempt"), Member(Member(summary, "selection"), "attempt"), Member(row, "attempt") }
                .Where(Present).ToArray();
            return attempts.Length > 0 && attempts.All(attempt =>
                (IsString(attempt) || IsInteger(attempt)) && Text(attempt) == schedule.Attempt);
        }

        internal RunningChunk? ReadRunningChunk(Schedule schedule)
        {
            var path = files.Path.Combine(timingRoot, Active);
            var record = ReadRecord(files, path);
            if (record == null) return null;
            RequireRun(record, schedule, path);
            var state = StringField(record, "state");
            if (state == "Idle") return null;
            var chunk = ReadChunkIdentity(record, path);
            var generation = Member(record, "generation");
            if (state != "Active" || !IsInteger(generation) || generation!.Value.GetInt64() <= 0)
                throw new InvalidDataException(path + ": invalid active chunk state or generation.");
            // A partial schedule is replaced as preparation proceeds and may briefly trail the executor.
            if (!schedule.Chunks.ContainsKey(chunk.Name)) return null;
            var started = files.File.GetLastWriteTimeUtc(path);
            return new RunningChunk(chunk, started, generation.Value.GetRawText());
        }

        internal IReadOnlyDictionary<string, double> PlannedCosts(Schedule schedule, string suite)
        {
            var path = files.Path.Combine(timingRoot, "groups-planned-" + suite + ".json");
            var stamp = StampIfPresent(files, path);
            if (stamp == null) return new Dictionary<string, double>();
            if (_plans.TryGetValue(suite, out var cached) && cached.Stamp == stamp) return cached.Costs;

            using var document = ReadLargeRecord(path, stamp);
            var record = document.RootElement;
            RequireRun(record, schedule, path);
            if (StringField(record, "suite") != suite || Member(record, "groups") is not { ValueKind: JsonValueKind.Array } groups)
                throw new InvalidDataException(path + ": invalid suite or planned groups.");
            var costs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups.EnumerateArray())
            {
                var chunk = StringField(group, "chunk");
                if (chunk == null || !ChunkName.IsMatch(chunk)
                    || Member(group, "plannedSeconds") is not { ValueKind: JsonValueKind.Number } seconds
                    || !seconds.TryGetDouble(out var cost) || !double.IsFinite(cost) || cost < 0
                    || !costs.TryAdd(suite + "-" + chunk, cost))
                    throw new InvalidDataException(path + ": invalid or duplicate planned chunk cost.");
            }
            _plans[suite] = (stamp, costs);
            return costs;
        }

        internal Terminal? ReadTerminal(Schedule schedule, Heartbeat heartbeat, NightlyHost host)
        {
            // Probe before reading the durable copy so a normal exit cannot hide its final state.
            var supervisor = QualificationSupervision.Observe(heartbeat.Supervisor, host);
            var stopped = supervisor.Status is "absent" or "reused";
            var commission = ReadCommissionExit();
            var path = files.Path.Combine(_taskDir, OwnState);
            var state = ReadRecord(files, path);
            if (state != null)
            {
                RequireRun(state, schedule, path);
                if (Member(state, "completedAt") is { ValueKind: not JsonValueKind.Null })
                {
                    var verdict = ReadVerdict(state.Value, path, commission);
                    // A pinned supervisor publishes the child exit after the final copy. That exit
                    // also includes late failures in the run wrapper.
                    if (verdict.AbortReason != null || commission != null || stopped || heartbeat.Supervisor == null)
                        return verdict;
                    return null;
                }
            }

            path = files.Path.Combine(logDir, "summary.json");
            var summary = ReadSummary(path);
            if (summary != null)
            {
                RequireRun(summary, schedule, path);
                if (Time(Member(summary, "completedAt")) == null)
                    throw new InvalidDataException(path + ": invalid completedAt.");
                var reason = InvariantReason(summary.Value, path);
                if (reason != null) return new Terminal(0, false, false, reason);
                // The executor publishes summary before nightly-run and its report handler settle.
                if (commission != null || Member(summary, "exitCode") != null)
                    return ReadVerdict(summary.Value, path, commission);
            }

            if (commission != null) return new Terminal(0, false, false, "supervisor-exited-without-run-verdict exit=" + commission.Value.ToString(CultureInfo.InvariantCulture));
            return stopped ? new Terminal(0, false, false, "supervisor-stopped " + supervisor.Reason) : null;
        }

        private JsonElement? ReadSummary(string path)
        {
            var stamp = StampIfPresent(files, path);
            if (stamp == null) return null;
            if (_summary is { } cached && cached.Stamp == stamp) return cached.Value;
            using var document = ReadLargeRecord(path, stamp);
            var value = document.RootElement.Clone();
            _summary = (stamp, value);
            return value;
        }

        private int? ReadCommissionExit()
        {
            var path = files.Path.Combine(_taskDir, CommissionExit);
            var stamp = StampIfPresent(files, path);
            if (stamp == null) return null;
            using var stream = OpenSharedRead(files, path);
            if (stream.Length > 32) throw new InvalidDataException(path + ": invalid supervisor exit code.");
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd().Trim();
            VerifyStamp(path, stamp);
            if (!int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code))
                throw new InvalidDataException(path + ": invalid supervisor exit code.");
            return code;
        }

        private static Terminal ReadVerdict(JsonElement record, string path, int? commission)
        {
            var abort = InvariantReason(record, path);
            if (abort != null) return new Terminal(0, false, false, abort);
            var exitCode = Member(record, "exitCode");
            if (Time(Member(record, "completedAt")) == null
                || Member(record, "testsPassed") is not { } tests || !IsBool(tests)
                || Member(record, "coverageComplete") is not { } coverage || !IsBool(coverage)
                || (exitCode == null && commission == null)
                || (exitCode != null && (exitCode.Value.ValueKind != JsonValueKind.Number || !exitCode.Value.TryGetInt32(out _))))
                throw new InvalidDataException(path + ": invalid terminal qualification verdict.");
            var exit = commission ?? exitCode!.Value.GetInt32();
            return new Terminal(exit, tests.GetBoolean(), coverage.GetBoolean());
        }

        private static string? InvariantReason(JsonElement record, string path)
        {
            var reasons = Member(record, "reasons");
            if (!Present(reasons)) return null;
            if (reasons!.Value.ValueKind != JsonValueKind.Array || reasons.Value.EnumerateArray().Any(reason => !IsString(reason)))
                throw new InvalidDataException(path + ": invalid reasons array.");
            return reasons.Value.EnumerateArray().Select(reason => reason.GetString()!)
                .FirstOrDefault(reason => reason.StartsWith("repository-invariant-", StringComparison.Ordinal));
        }

        private JsonDocument ReadLargeRecord(string path, string stamp)
        {
            using var stream = OpenSharedRead(files, path);
            JsonDocument document;
            try { document = JsonDocument.Parse(stream); }
            catch (JsonException error) { throw new InvalidDataException(path + ": " + error.Message, error); }
            try
            {
                VerifyStamp(path, stamp);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException(path + ": expected a JSON object.");
                return document;
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }

        private void VerifyStamp(string path, string stamp)
        {
            if (StampIfPresent(files, path) != stamp) throw new InvalidDataException(path + ": changed while being read.");
        }

        internal static string? StampIfPresent(IFileSystem files, string path)
        {
            try { return PathStamp(files, path); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        }

        internal static JsonElement? ReadRecord(IFileSystem files, string path, bool required = false)
        {
            var read = Read(files, path);
            if (read.Ok) return read.Record;
            if (!required && read.Status == "missing") return null;
            throw new InvalidDataException(path + ": " + read.Reason + ".");
        }

        private static void RequireRun(JsonElement? record, Schedule schedule, string path)
        {
            var runId = StringField(record, "runId");
            if (runId != schedule.RunId)
                throw new InvalidDataException(path + ": expected runId " + schedule.RunId + ", got " + (runId ?? "missing or invalid") + ".");
            if (schedule.Attempt != null && StringField(record, "attempt") is { } attempt && attempt != schedule.Attempt)
                throw new InvalidDataException(path + ": attempt differs from dispatch schedule.");
        }

        private static Chunk ReadChunkIdentity(JsonElement? record, string path)
        {
            var suite = StringField(record, "suite");
            var chunk = StringField(record, "chunk");
            if (suite == null || chunk == null || !SuiteName.IsMatch(suite) || !ChunkName.IsMatch(chunk))
                throw new InvalidDataException(path + ": invalid suite or chunk identity.");
            return new Chunk(suite, chunk);
        }

        private static string? StringField(JsonElement? record, string field) => Str(Member(record, field));
    }
}
