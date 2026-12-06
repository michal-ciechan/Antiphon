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
        private const string LaunchChild = "launch-child.json";
        private static readonly string[] TrxFailureCounters = ["failed", "error", "timeout", "aborted"];

        private readonly string _taskDir = files.Path.GetDirectoryName(heartbeatPath)!;
        private readonly Dictionary<string, (string Stamp, ChunkObservation Observation)> _trx = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Stamp, Dictionary<string, double> Costs)> _plans = new(StringComparer.Ordinal);

        internal sealed record Chunk(string Suite, string Id)
        {
            public string Name => Suite + "-" + Id;
            public bool IsCommand => this is { Id: "all", Suite: "client" or "scripts" };
        }

        internal sealed record Schedule(string RunId, string? Attempt, Dictionary<string, Chunk> Chunks, bool Prepared,
            string? LaunchGeneration, string Digest);
        internal sealed record Heartbeat(DateTime Stamp, JsonElement? Supervisor);
        internal sealed record RunningChunk(Chunk Chunk, DateTime Started, string Generation);
        internal sealed record Terminal(int Exit, bool TestsPassed, bool CoverageComplete, string? AbortReason = null,
            string? UnverifiedReason = null, bool Sealed = false)
        {
            internal bool IsVerified => UnverifiedReason == null;

            internal static Terminal Unverified(string reason) => new(0, false, false, UnverifiedReason: reason);

            internal static Terminal From(WatchQualVerdict verdict) => verdict.Disposition switch
            {
                WatchQualDisposition.Unverified => Unverified(verdict.Reason),
                WatchQualDisposition.Aborted => new(0, false, false, AbortReason: verdict.Reason),
                _ => new(verdict.WrapperExit is { } wrapper && wrapper != 0 ? wrapper : verdict.ExitCode!.Value,
                    verdict.TestsPassed!.Value, verdict.CoverageComplete!.Value),
            };
        }

        internal sealed record PollEvidence(Terminal? Terminal, Dictionary<string, ChunkObservation> Chunks);
        private enum LegacyOrigin { RunSummary, SupervisorCopy }
        private sealed record LegacySnapshot(JsonElement? Record, bool IsCandidate, string? Fault = null, LegacyOrigin? Origin = null);
        private sealed record TimingObservation(bool IsTerminal, bool HasTerminalHint, bool Bound, string? FailureReason, RunningChunk? Running);
        internal sealed record SupervisorIdentity(int Pid, DateTime StartedAt)
        {
            internal static SupervisorIdentity? Read(JsonElement? record) =>
                WatchQualVerdict.Integer(Member(record, "pid")) is { } pid && pid > 0
                && Time(Member(record, "processStartedAt")) is { } started ? new(pid, started) : null;
        }

        internal sealed record VerdictSlot(WatchQualVerdict? Verdict = null, string? ClaimPath = null, string? Fault = null,
            string? Digest = null, SupervisorIdentity? Claimant = null)
        {
            internal bool HasVerdict => Verdict != null || Fault != null;
        }

        internal sealed record TestFailure(string Name, string Message, int ResultIndex);
        internal sealed record ChunkResult(string Status, string? FailureDigest = null)
        {
            public static readonly ChunkResult Pending = new("pending");
        }

        internal sealed record ChunkObservation(ChunkResult Result, bool HasTrx, TestFailure[] Failures,
            RunningChunk? Running = null, string? FailureReason = null, bool AllSkipTrx = false, string? TrxFile = null)
        {
            public static readonly ChunkObservation Pending = new(ChunkResult.Pending, false, []);
            public bool IsFailure => Result.Status == "failed";
            public bool IsUnverified => Result.Status == "unverified";

            public static ChunkObservation Unverified(string reason) =>
                new(new ChunkResult("unverified", Digest(reason)), false, [], FailureReason: reason);

            public ChunkObservation WithFailureReason(string reason, string? artifactDigest = null)
            {
                var identity = artifactDigest ?? (Failures.Length == 0 ? null : Result.FailureDigest);
                var digest = Digest(identity == null ? reason : reason + ":" + identity.ToUpperInvariant());
                return this with { Result = new ChunkResult("failed", digest), FailureReason = reason };
            }

            private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        }

        internal Schedule ReadSchedule() => ReadSchedule(files, logDir);

        internal static Schedule ReadSchedule(IFileSystem files, string logDir)
        {
            var path = files.Path.Combine(logDir, Dispatch);
            var record = ReadRecord(files, path, required: true);
            var runId = StringField(record, "runId");
            if (StringField(record, "format") != "antiphon-nightly-dispatch-v1" || runId == null || !WatchQualKey.RunName.IsMatch(runId)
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
            var launchGeneration = StringField(record, "watchQualLaunchNonce");
            if (Member(record, "watchQualLaunchNonce") != null && !Guid.TryParseExact(launchGeneration, "N", out _))
                throw new InvalidDataException(path + ": invalid launch generation.");
            return new Schedule(runId, WatchQualKey.ReadAttempt(Member(record, "attempt")), chunks,
                Member(record, "preparationComplete")?.ValueKind != JsonValueKind.False,
                launchGeneration, WatchQualVerdict.Digest(record!.Value.GetRawText()));
        }

        internal static Dictionary<string, VerdictSlot> ReadChunkSlots(IFileSystem files, string logDir, Schedule schedule) =>
            schedule.Chunks.Values.ToDictionary(chunk => chunk.Name,
                chunk => ReadSlot(files, new WatchQualKey(schedule.RunId, schedule.Attempt, "chunk", chunk.Suite, chunk.Id), logDir),
                StringComparer.OrdinalIgnoreCase);

        internal static string ChunkReceiptsDigest(Schedule schedule, Dictionary<string, VerdictSlot> slots) =>
            WatchQualVerdict.Digest(string.Join("\n", schedule.Chunks.Keys.Select(name => BoundChunk(schedule, slots[name]).Digest ?? "-")));

        internal static string? ChunkArtifactsDigest(IFileSystem files, string logDir, Schedule schedule,
            Dictionary<string, VerdictSlot> slots)
        {
            var digests = new List<string>(schedule.Chunks.Count);
            foreach (var chunk in schedule.Chunks.Values)
            {
                var verdict = BoundChunk(schedule, slots[chunk.Name]).Verdict;
                var extension = chunk switch
                {
                    { IsCommand: false } => ".trx",
                    { Suite: "client" } => ".json",
                    _ => null,
                };
                if (extension == null)
                {
                    digests.Add("-");
                    continue;
                }
                var artifact = files.Path.Combine(logDir, chunk.Name + extension);
                var observed = WatchQualVerdict.FileDigest(files, artifact);
                var expected = verdict?.TrxSha256 ?? verdict?.ClientSha256;
                if (expected != null && !string.Equals(expected, observed, StringComparison.OrdinalIgnoreCase)) return null;
                digests.Add(observed ?? "-");
            }
            return WatchQualVerdict.Digest(string.Join("\n", digests));
        }

        private static VerdictSlot BoundChunk(Schedule schedule, VerdictSlot slot)
        {
            return slot.Verdict != null && slot.Verdict.LaunchGeneration == schedule.LaunchGeneration
                ? slot : new(Fault: slot.Fault ?? "missing-launch-chunk-verdict");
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
            var verdictRoot = files.Path.Combine(_taskDir, WatchQualKey.DirectoryName);
            for (var parent = path; parent != null; parent = files.Path.GetDirectoryName(parent))
                if (OperatorRcStatus.SamePath(files, parent, logDir) || OperatorRcStatus.SamePath(files, parent, timingRoot)
                    || OperatorRcStatus.SamePath(files, parent, verdictRoot))
                    return true;

            return OperatorRcStatus.SamePath(files, path, heartbeatPath)
                || new[] { Identity, OwnState, CommissionExit, LaunchChild, "supervisor.log" }
                       .Any(leaf => OperatorRcStatus.SamePath(files, path, files.Path.Combine(_taskDir, leaf)));
        }

        private ChunkObservation? ObserveTrx(Chunk chunk, DateTime now, int minAgeSeconds, string? expectedDigest = null)
        {
            var leaf = chunk.Name + ".trx";
            var path = files.Path.Combine(logDir, leaf);
            var stamp = StampIfPresent(files, path);
            if (stamp == null)
            {
                _trx.Remove(chunk.Name);
                return ChunkObservation.Pending;
            }

            if (expectedDigest == null && _trx.TryGetValue(chunk.Name, out var cached) && cached.Stamp == stamp) return cached.Observation;
            if ((now - files.File.GetLastWriteTimeUtc(path)).TotalSeconds < minAgeSeconds && minAgeSeconds > 0)
                return null;

            using var stream = OpenSharedRead(files, path);
            using var sha = expectedDigest == null ? null : SHA256.Create();
            using var hashing = sha == null ? null : new CryptoStream(stream, sha, CryptoStreamMode.Read, leaveOpen: true);
            using var xml = XmlReader.Create((Stream?)hashing ?? stream, WatchQual.TrxReaderSettings());
            var (document, ns) = WatchQual.ReadCompleteTrx(xml);
            if (hashing != null)
            {
                hashing.CopyTo(Stream.Null);
                if (StampIfPresent(files, path) != stamp
                    || !string.Equals(Convert.ToHexString(sha!.Hash!), expectedDigest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(path + ": TRX digest differs from the qualification verdict.");
            }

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
            if (expectedDigest == null) _trx[chunk.Name] = (stamp, observation);
            return observation with { TrxFile = files.Path.GetRelativePath(logDir, path) };
        }

        private static int? ReadTrxCounter(XmlElement? counters, string name)
        {
            if (counters == null || !counters.HasAttribute(name)) return null;
            if (int.TryParse(counters.GetAttribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out var count)) return count;
            throw new InvalidDataException("invalid TRX counter " + name + ".");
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
                if (chunk == null || !WatchQualKey.ChunkName.IsMatch(chunk)
                    || Member(group, "plannedSeconds") is not { ValueKind: JsonValueKind.Number } seconds
                    || !seconds.TryGetDouble(out var cost) || !double.IsFinite(cost) || cost < 0
                    || !costs.TryAdd(suite + "-" + chunk, cost))
                    throw new InvalidDataException(path + ": invalid or duplicate planned chunk cost.");
            }
            _plans[suite] = (stamp, costs);
            return costs;
        }

        internal PollEvidence ReadEvidence(Schedule schedule, Heartbeat heartbeat, NightlyHost host, int minAgeSeconds,
            List<string> errors)
        {
            // The first legacy consumer opens the snapshot. Both decisions use exactly that snapshot for this poll.
            var legacy = new Lazy<LegacySnapshot>(() => ReadLegacy());
            var runKey = new WatchQualKey(schedule.RunId, schedule.Attempt, "run");
            var slots = new Lazy<Dictionary<string, VerdictSlot>>(() => ReadChunkSlots(files, logDir, schedule));
            var terminal = ReadTerminal(runKey, heartbeat, host, schedule, slots, legacy);
            var chunks = new Dictionary<string, ChunkObservation>(StringComparer.OrdinalIgnoreCase);
            foreach (var chunk in schedule.Chunks.Values)
            {
                var key = new WatchQualKey(schedule.RunId, schedule.Attempt, "chunk", chunk.Suite, chunk.Id);
                var observation = terminal?.Sealed == true
                    ? ApplyChunk(BoundChunk(schedule, slots.Value[chunk.Name]), chunk, host.UtcNow, errors)
                    : ReadChunk(key, chunk, schedule, host.UtcNow, terminal?.IsVerified == true ? 0 : minAgeSeconds,
                        terminal?.IsVerified == true && terminal.AbortReason == null, legacy, errors);
                chunks.Add(chunk.Name, observation);
            }
            return new PollEvidence(terminal, chunks);
        }

        private ChunkObservation ReadChunk(WatchQualKey key, Chunk chunk, Schedule schedule, DateTime now, int minAgeSeconds, bool runSettled,
            Lazy<LegacySnapshot> legacy, List<string> errors)
        {
            VerdictSlot ReadCurrentSlot()
            {
                var current = ReadSlot(files, key, logDir);
                return current.HasVerdict && schedule.LaunchGeneration != null ? BoundChunk(schedule, current) : current;
            }

            var slot = ReadCurrentSlot();
            if (slot.HasVerdict) return ApplyChunk(slot, chunk, now, errors);

            var timing = Observe(() => ReadTiming(key, chunk), chunk.Name + ".timing.json", errors);
            if (slot.ClaimPath == null && schedule.LaunchGeneration == null) _ = legacy.Value;

            // The owner can claim while the legacy snapshot is in flight, or publish while timing is being opened.
            slot = ReadCurrentSlot();
            if (slot.HasVerdict) return ApplyChunk(slot, chunk, now, errors);
            if (slot.ClaimPath != null || schedule.LaunchGeneration != null)
            {
                if (timing?.HasTerminalHint == true || runSettled)
                    return ChunkObservation.Unverified("missing-chunk-verdict");
                Observe(() => ObserveTrx(chunk, now, minAgeSeconds), chunk.Name + ".trx", errors);
                return ChunkObservation.Pending with { Running = timing?.Running };
            }

            var summary = legacy.Value;
            if (timing is { Bound: true, FailureReason: { } failure })
                return ChunkObservation.Pending.WithFailureReason(failure);

            if (summary.IsCandidate && summary.Record is { } rowSource)
            {
                var row = ReadLegacyChunk(key, chunk, rowSource);
                if (row != null)
                {
                    var observed = ApplyChunk(new VerdictSlot(row), chunk, now, errors);
                    var after = ReadCurrentSlot();
                    if (after.HasVerdict) return ApplyChunk(after, chunk, now, errors);
                    return after.ClaimPath == null ? observed : runSettled || timing?.HasTerminalHint == true
                        ? ChunkObservation.Unverified("missing-chunk-verdict") : ChunkObservation.Pending;
                }
            }

            Observe(() => ObserveTrx(chunk, now, minAgeSeconds), chunk.Name + ".trx", errors);
            return runSettled || timing?.IsTerminal == true
                ? ChunkObservation.Unverified(key.Attempt == null ? "missing-attempt" : "unbound-chunk-evidence")
                : ChunkObservation.Pending with { Running = timing?.Running };
        }

        private ChunkObservation ApplyChunk(VerdictSlot slot, Chunk chunk, DateTime now, List<string> errors)
        {
            if (slot.Verdict is not { } verdict) return ChunkObservation.Unverified(slot.Fault!);
            if (verdict.Disposition == WatchQualDisposition.Unverified) return ChunkObservation.Unverified(verdict.Reason);

            ChunkObservation? trx = null;
            if (verdict.TrxSha256 is { } digest)
                trx = Observe(() => ObserveTrx(chunk, now, 0, digest), chunk.Name + ".trx", errors);
            if (verdict.ClientSha256 is { } clientDigest)
            {
                var path = files.Path.Combine(logDir, chunk.Name + ".json");
                var observed = Observe(() => WatchQualVerdict.FileDigest(files, path), chunk.Name + ".json", errors);
                if (!string.Equals(clientDigest, observed, StringComparison.OrdinalIgnoreCase))
                    return ChunkObservation.Unverified("unverified-client-json");
            }
            if (verdict.Disposition == WatchQualDisposition.Failed)
                return (trx ?? ChunkObservation.Pending).WithFailureReason(verdict.Reason, verdict.TrxSha256);
            if (verdict.TrxSha256 != null && trx?.HasTrx != true)
                return ChunkObservation.Unverified("unverified-trx");
            if (verdict.Disposition == WatchQualDisposition.Passed)
            {
                if (trx?.IsFailure == true) return trx;
                return trx?.Result.Status == "passed" ? trx : ChunkObservation.Unverified("trx-disposition-mismatch");
            }
            if (verdict.Disposition == WatchQualDisposition.ApprovedSkip && trx != null && !trx.AllSkipTrx)
                return ChunkObservation.Unverified("trx-disposition-mismatch");

            return new ChunkObservation(new ChunkResult("completed"), trx?.HasTrx == true, []);
        }

        private TimingObservation? ReadTiming(WatchQualKey key, Chunk chunk)
        {
            var path = files.Path.Combine(logDir, chunk.Name + ".timing.json");
            var timing = ReadRecord(files, path);
            if (timing == null) return null;
            if (ReadChunkIdentity(timing, path) != chunk)
                throw new InvalidDataException(path + ": timing belongs to another chunk.");
            var phase = StringField(timing, "lastPhase");
            if (phase == null || phase == "complete" && Time(Member(timing, "completedAt")) == null)
                throw new InvalidDataException(path + ": invalid timing phase or completion.");
            var reason = StringField(timing, "why");
            var terminal = phase is "complete" or "timeout" or "launch";
            var failure = reason switch
            {
                null or "" or QualificationTiming.RefusedWhy => phase == "timeout" ? "timeout" : null,
                "no-trx:client" when chunk is { Suite: "client", Id: "all" } => null,
                "no-trx:scripts" when chunk is { Suite: "scripts", Id: "all" } => null,
                _ when terminal => WatchQualVerdict.BoundedReason(reason, "producer-failed"),
                _ => null,
            };
            var running = chunk.IsCommand && !terminal && Time(Member(timing, "startedAt")) is DateTime started
                ? new RunningChunk(chunk, started, chunk.Name) : null;
            return new TimingObservation(terminal, key.Matches(Member(timing, "terminalHint")),
                key.Matches(timing), failure, running);
        }

        private static WatchQualVerdict? ReadLegacyChunk(WatchQualKey key, Chunk chunk, JsonElement summary)
        {
            if (Member(summary, "suites") is not { ValueKind: JsonValueKind.Array } suites)
                return null;
            var candidates = suites.EnumerateArray().Where(row => StringField(row, "id") == chunk.Suite
                && StringField(row, "chunk") == chunk.Id).Take(2).ToArray();
            if (candidates.Length == 0) return null;
            var row = candidates[0];
            if (candidates.Length != 1 || Time(Member(summary, "completedAt")) == null
                || !key.Matches(summary, requireRun: false, requireAttempt: false)
                || !key.Matches(row, requireRun: false, requireAttempt: false)
                || !key.Matches(summary) && (Member(row, "attempt") == null || !key.Matches(row)))
                return new(WatchQualDisposition.Unverified, "unbound-legacy-chunk");

            var digestField = Member(row, "trxDigest");
            var digest = Str(digestField);
            if (digestField != null && !WatchQualVerdict.IsDigest(digest))
                return new(WatchQualDisposition.Unverified, "invalid-legacy-trx-digest");
            var exit = WatchQualVerdict.Integer(Member(row, "exitCode"));
            var timedOut = WatchQualVerdict.Boolean(Member(row, "timedOut"));
            var result = StringField(row, "result");
            if (result is "FAIL" or "TIMEOUT" || timedOut == true)
            {
                var reason = StringField(row, "detail");
                return new(WatchQualDisposition.Failed,
                    WatchQualVerdict.BoundedReason(reason, timedOut == true ? "timeout" : "chunk-failed"), exit, digest);
            }
            if (result != "pass" || timedOut != false)
                return new(WatchQualDisposition.Unverified, "incomplete-legacy-chunk");
            if (!chunk.IsCommand && exit == 8 && Member(row, "processExitTolerated")?.ValueKind == JsonValueKind.True)
                return new(WatchQualDisposition.ApprovedSkip, "legacy-approved-skip", exit, digest);
            if (exit != 0) return new(WatchQualDisposition.Unverified, "incomplete-legacy-chunk");
            if (chunk.IsCommand) return new(WatchQualDisposition.CompletedCommand, "legacy-command", exit);
            return digest == null ? new(WatchQualDisposition.Unverified, "missing-legacy-trx-digest")
                : new(WatchQualDisposition.Passed, "legacy-passed", exit, digest);
        }

        private static VerdictSlot ReadSlot(IFileSystem files, WatchQualKey key, string root)
        {
            if (!key.Valid) return new();
            var stem = key.PathStem(files, root);
            var claimPath = stem + ".claim";
            var receipt = Read(files, stem + ".json");
            var claim = Read(files, claimPath);
            if (receipt.Ok)
            {
                var nonce = key.Matches(claim.Record) && StringField(claim.Record, "scope") == key.Scope
                    && StringField(claim.Record, "suite") == key.Suite && StringField(claim.Record, "chunk") == key.Chunk
                    ? StringField(claim.Record, "nonce") : null;
                var verdict = WatchQualVerdict.Parse(key, receipt.Record!.Value, nonce);
                return verdict != null ? new(verdict, Digest: WatchQualVerdict.Digest(receipt.Record.Value.GetRawText()),
                        Claimant: key.Scope == "run" ? SupervisorIdentity.Read(claim.Record) : null)
                    : new(Fault: "invalid-verdict");
            }
            if (receipt.Status != "missing") return new(Fault: "unreadable-verdict");
            return claim.Status != "missing" ? new(ClaimPath: claimPath) : new();
        }

        private Terminal? ReadTerminal(WatchQualKey key, Heartbeat heartbeat, NightlyHost host, Schedule schedule,
            Lazy<Dictionary<string, VerdictSlot>> slots, Lazy<LegacySnapshot> legacy)
        {
            var slot = ReadSlot(files, key, _taskDir);
            if (slot.HasVerdict) return TerminalFromReceipt(slot, heartbeat, schedule, slots);

            if (slot.ClaimPath == null) _ = legacy.Value;
            var marker = Read(files, files.Path.Combine(_taskDir, CommissionExit)).Status != "missing";
            var child = Read(files, files.Path.Combine(_taskDir, LaunchChild));
            slot = ReadSlot(files, key, _taskDir);
            if (slot.HasVerdict) return TerminalFromReceipt(slot, heartbeat, schedule, slots);

            if (slot.ClaimPath != null)
            {
                // A marker can predate this claim. Only the claimant's process identity can settle this gap.
                if (!marker) return null;
                var claim = Read(files, slot.ClaimPath);
                return claim.Ok && key.Matches(claim.Record) && Stopped(claim.Record, host)
                    ? Terminal.Unverified("missing-wrapper-verdict") : null;
            }

            var snapshot = legacy.Value;
            if (schedule.LaunchGeneration != null || heartbeat.Supervisor != null || child.Status != "missing" || marker
                || files.Path.GetFileName(heartbeatPath) == "supervisor-heartbeat.json")
            {
                var boundChild = child.Ok && key.Matches(child.Record, requireAttempt: false);
                var owner = boundChild ? QualificationSupervision.Observe(child.Record, host).Status : null;
                if (owner is "absent" or "reused" || marker && owner != "alive")
                    return Terminal.Unverified(key.Attempt == null ? "missing-attempt" : "missing-wrapper-verdict");
                // A vanished supervisor may leave its wrapper alive. An early summary is interim.
                return null;
            }

            if (!snapshot.IsCandidate) return null;
            if (snapshot.Fault != null) return Terminal.Unverified(snapshot.Fault);
            if (snapshot.Origin == LegacyOrigin.SupervisorCopy
                || Read(files, files.Path.Combine(_taskDir, OwnState)).Status != "missing")
                return Terminal.Unverified("missing-wrapper-verdict");
            if (key.Attempt == null) return Terminal.Unverified("missing-attempt");
            if (!key.Matches(snapshot.Record)) return Terminal.Unverified("unbound-run-verdict");
            if (Member(snapshot.Record, "logDir") is { } directory
                && !MatchesLogDir(Str(directory))) return Terminal.Unverified("foreign-verdict-log-directory");
            var outcome = WatchQualVerdict.StateOutcome(snapshot.Record!.Value);
            return outcome == null ? Terminal.Unverified("incomplete-run-verdict") : Terminal.From(outcome);
        }

        private Terminal TerminalFromReceipt(VerdictSlot slot, Heartbeat heartbeat, Schedule schedule, Lazy<Dictionary<string, VerdictSlot>> slots)
        {
            if (slot.Verdict is not { } verdict) return Terminal.Unverified(slot.Fault!);
            if (verdict.LogDir != null && !MatchesLogDir(verdict.LogDir))
                return Terminal.Unverified("foreign-verdict-log-directory");
            if (verdict.Disposition == WatchQualDisposition.Unverified) return Terminal.From(verdict);
            if (slot.Claimant == null || slot.Claimant != SupervisorIdentity.Read(heartbeat.Supervisor))
                return Terminal.Unverified("unbound-supervisor-identity");
            if (schedule.LaunchGeneration != verdict.Nonce || schedule.Digest != verdict.ScheduleSha256
                || ChunkReceiptsDigest(schedule, slots.Value) != verdict.ChunkReceiptsSha256)
                return Terminal.Unverified("unbound-wrapper-seal");
            try
            {
                if (ChunkArtifactsDigest(files, logDir, schedule, slots.Value) != verdict.ChunkArtifactsSha256)
                    return Terminal.Unverified("unverified-chunk-artifact");
            }
            catch (Exception error) when (WatchQualVerdict.StorageError(error))
            {
                return Terminal.Unverified("unverified-chunk-artifact");
            }
            return Terminal.From(verdict) with { Sealed = true };
        }

        private bool MatchesLogDir(string? directory)
        {
            try
            {
                var canonical = WatchQualVerdict.CanonicalDirectory(files, directory);
                return canonical != null && canonical == directory && OperatorRcStatus.SamePath(files, canonical, logDir);
            }
            catch (Exception error) when (WatchQualVerdict.StorageError(error)) { return false; }
        }

        private static bool Stopped(JsonElement? owner, NightlyHost host) =>
            QualificationSupervision.Observe(owner, host).Status is "absent" or "reused";

        private LegacySnapshot ReadLegacy()
        {
            var path = files.Path.Combine(logDir, "summary.json");
            try
            {
                var stamp = StampIfPresent(files, path);
                if (stamp != null)
                {
                    using var summary = ReadLargeRecord(path, stamp);
                    NoRepeatedKeys(summary.RootElement);
                    return new(summary.RootElement.Clone(), true, Origin: LegacyOrigin.RunSummary);
                }
                var state = Read(files, files.Path.Combine(_taskDir, OwnState));
                if (state.Ok) return new(state.Record, Present(Member(state.Record, "completedAt")), Origin: LegacyOrigin.SupervisorCopy);
                return state.Status == "missing" ? new(null, false) : new(null, true, "unreadable-run-verdict");
            }
            catch (Exception error) when (WatchQualVerdict.StorageError(error) || error is JsonException)
            {
                return new(null, true, "unreadable-run-verdict");
            }
        }

        private static T? Observe<T>(Func<T?> read, string name, List<string> errors) where T : class
        {
            try { return read(); }
            catch (Exception error) when (WatchQualVerdict.StorageError(error) || error is XmlException or System.Xml.XPath.XPathException)
            {
                errors.Add(name + ": " + error.Message);
                return null;
            }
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
            if (schedule.Attempt != null && Member(record, "attempt") is { } attempt && WatchQualKey.ReadAttempt(attempt) != schedule.Attempt)
                throw new InvalidDataException(path + ": attempt differs from dispatch schedule.");
        }

        private static Chunk ReadChunkIdentity(JsonElement? record, string path)
        {
            var suite = StringField(record, "suite");
            var chunk = StringField(record, "chunk");
            if (suite == null || chunk == null || !WatchQualKey.SuiteName.IsMatch(suite) || !WatchQualKey.ChunkName.IsMatch(chunk))
                throw new InvalidDataException(path + ": invalid suite or chunk identity.");
            return new Chunk(suite, chunk);
        }

        private static string? StringField(JsonElement? record, string field) => Str(Member(record, field));
    }
}
