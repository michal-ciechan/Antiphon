// Verified event stream for watch-qual. State records what has already been flushed to the Monitor stream.
#nullable enable annotations
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.XPath;
using static Antiphon.Nightly.WatchQualRunFiles;

namespace Antiphon.Nightly
{
    internal sealed class WatchQualFollow(WatchQualOptions options, NightlyHost host, IFileSystem files)
    {
        private const string StateFormat = "antiphon-watch-qual-follow-v1";
        private const int EncodedTestNameLimit = 200;
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private sealed record SavedState(string Format, string RunId, string? Attempt, Dictionary<string, ChunkResult> Chunks)
        {
            public string? RunDiagnostic { get; set; }
            public string? LaunchGeneration { get; set; }
        }


        private readonly long _started = host.Clock.GetTimestamp();
        private readonly TimeSpan _window = TimeSpan.FromMinutes(options.TimeoutMinutes ?? options.MaxMinutes);
        private readonly TimeSpan _heartbeatInterval = TimeSpan.FromMinutes(options.HeartbeatMinutes);
        private TimeSpan _nextHeartbeat = TimeSpan.Zero;
        private string? _hungGeneration;
        private bool _stale;
        private bool _terminalReported;

        internal int Run()
        {
            try
            {
                var logDir = RequireDirectory(options.LogDir, "--log-dir");
                var timingRoot = RequireDirectory(options.TimingRoot, "--timing-root");
                var heartbeatPath = files.Path.GetFullPath(options.Heartbeat);
                var statePath = files.Path.GetFullPath(options.StateFile);
                RequireDirectory(files.Path.GetDirectoryName(statePath)!, "--state-file parent");
                var inputs = new WatchQualRunFiles(files, logDir, heartbeatPath, timingRoot);
                var lockPath = statePath + ".lock";
                if (inputs.StatePathOverlapsInputs(statePath) || inputs.StatePathOverlapsInputs(lockPath))
                    throw new InvalidDataException("--state-file must be outside observed qualification inputs: " + statePath);

                var schedule = inputs.ReadSchedule();
                var heartbeat = inputs.ReadHeartbeat(schedule);
                inputs.VerifyTimingRoot(schedule);

                // Prevent an overlapping Monitor re-arm from advancing the same checkpoint.
                StampIfPresent(files, lockPath);
                using var lease = files.FileStream.New(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var saved = LoadState(statePath, schedule);
                var state = saved ?? new SavedState(StateFormat, schedule.RunId, schedule.Attempt, new(StringComparer.OrdinalIgnoreCase));
                var reconciledOnRearm = saved == null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var exit = Poll(inputs, schedule, heartbeat, state, statePath, first: true, reconciledOnRearm);
                while (exit == null && !options.Once)
                {
                    var remaining = _window - Elapsed;
                    if (remaining <= TimeSpan.Zero)
                    {
                        Emit("TIMEOUT watch-qual window ended; re-arm");
                        return 124;
                    }

                    var delay = TimeSpan.FromSeconds(options.PollSeconds);
                    var beforeHeartbeat = _nextHeartbeat - Elapsed;
                    if (beforeHeartbeat > TimeSpan.Zero && beforeHeartbeat < delay) delay = beforeHeartbeat;
                    host.Sleep(remaining < delay ? remaining : delay);
                    if (Elapsed >= _window) continue;

                    try
                    {
                        var current = inputs.ReadSchedule();
                        if (current.RunId != state.RunId || current.Attempt != state.Attempt)
                            throw new InvalidDataException("dispatch-schedule.json changed runId or attempt during follow.");
                        if (state.LaunchGeneration != null && current.LaunchGeneration != state.LaunchGeneration)
                            throw new InvalidDataException("dispatch-schedule.json changed launch generation during follow.");
                        heartbeat = inputs.ReadHeartbeat(current);
                        schedule = current;
                    }
                    catch (Exception error) when (ReadFailure(error))
                    {
                        Emit("POLLERR " + error.Message);
                        continue;
                    }

                    exit = Poll(inputs, schedule, heartbeat, state, statePath, first: false, reconciledOnRearm);
                }
                return exit ?? 0;
            }
            catch (Exception error) when (ReadFailure(error))
            {
                Emit("POLLERR " + error.Message);
                return 2;
            }
        }

        private int? Poll(WatchQualRunFiles inputs, Schedule schedule, Heartbeat heartbeat, SavedState state,
            string statePath, bool first, HashSet<string>? reconciledOnRearm)
        {
            var errors = new List<string>();
            var now = host.UtcNow;
            // Re-arms inspect an already settled receipt immediately, including a freshly written TRX.
            var (terminal, chunks) = inputs.ReadEvidence(schedule, heartbeat, host, first ? 0 : options.MinFileAgeSeconds, errors);

            var changes = new List<KeyValuePair<string, ChunkObservation>>();
            foreach (var (chunk, observation) in chunks)
            {
                var previous = state.Chunks.GetValueOrDefault(chunk, ChunkResult.Pending);
                // A transient miss cannot erase a reported failure or consume its re-arm comparison.
                if (observation.Result == ChunkResult.Pending || (previous.Status == "failed" && !observation.IsFailure))
                    continue;
                var firstReconciliation = reconciledOnRearm?.Add(chunk) == true;
                if (observation.Result == previous) continue;

                if (firstReconciliation)
                    Emit($"CHANGED-SINCE-LAST-WATCH {chunk} {previous.Status} -> {observation.Result.Status}");
                changes.Add(new KeyValuePair<string, ChunkObservation>(chunk, observation));
            }

            var trxDone = chunks.Values.Count(chunk => chunk.HasTrx);
            var failures = false;
            foreach (var (chunk, observation) in changes)
            {
                if (observation.IsUnverified)
                {
                    Emit($"UNVERIFIED chunk={chunk} reason={observation.FailureReason}");
                    failures = true;
                    continue;
                }
                if (!observation.IsFailure) continue;
                failures = true;

                var reason = observation.FailureReason == null ? "" : " reason=" + observation.FailureReason;
                var counts = observation.Failures.Length == 0
                    ? "" : FormattableString.Invariant($" failed={observation.Failures.Length} trxDone={trxDone}");
                Emit($"FAIL chunk={chunk}{counts}{reason}");
                foreach (var test in observation.Failures)
                {
                    var name = EncodeTestName(test.Name, out var nameTruncated);
                    var prefix = string.Concat(test.Message.EnumerateRunes().Take(600).Select(rune => rune.ToString()));
                    var locator = nameTruncated || prefix.Length < test.Message.Length
                        ? FormattableString.Invariant($" trx={JsonSerializer.Serialize(observation.TrxFile ?? chunk + ".trx")} resultIndex={test.ResultIndex}") : "";
                    Emit($"TEST chunk={chunk} name={name} message={JsonSerializer.Serialize(prefix)}{locator}");
                }
            }

            var gap = !schedule.Prepared || schedule.Chunks.Values.Any(chunk => IsOutstanding(chunks, chunk));
            var confirmedFailure = chunks.Values.Any(chunk => chunk.IsFailure)
                || state.Chunks.Values.Any(result => result.Status == "failed");
            var runDiagnostic = terminal?.UnverifiedReason;
            if (terminal is { IsVerified: true, AbortReason: null, Exit: 0 } && !confirmedFailure && gap)
                runDiagnostic = "incomplete-chunk-evidence exit=0";

            if (terminal?.IsVerified != true || runDiagnostic != null)
            {
                var active = terminal?.IsVerified == true ? null
                    : Observe(() => inputs.ReadRunningChunk(schedule), "active-chunk.json", errors);
                if (active != null && chunks.TryGetValue(active.Chunk.Name, out var chunk) && chunk.Result != ChunkResult.Pending && !chunk.IsUnverified)
                    active = null;
                active ??= chunks.Values.Select(result => result.Running).FirstOrDefault(running => running != null);
                var elapsedSeconds = active == null ? 0 : Math.Max(0, (now - active.Started).TotalSeconds);
                var heartbeatDue = Elapsed >= _nextHeartbeat;
                var costs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var suites = heartbeatDue
                    ? schedule.Chunks.Values.Where(row => IsOutstanding(chunks, row)).Select(row => row.Suite).Distinct()
                    : active == null ? Enumerable.Empty<string>() : new[] { active.Chunk.Suite };
                foreach (var suite in suites)
                {
                    var suiteCosts = Observe(() => inputs.PlannedCosts(schedule, suite), "groups-planned-" + suite + ".json", errors);
                    if (suiteCosts != null)
                        foreach (var (name, seconds) in suiteCosts) costs[name] = seconds;
                }

                var age = (now - heartbeat.Stamp).TotalMinutes;
                var stale = age >= options.HeartbeatStaleMinutes;
                if (stale && !_stale) Emit(FormattableString.Invariant($"STALE heartbeat ageMinutes={age:0.##}"));
                _stale = stale;

                if (active == null) _hungGeneration = null;
                else if (_hungGeneration != active.Chunk.Name + "/" + active.Generation
                    && costs.TryGetValue(active.Chunk.Name, out var planned) && planned > 0
                    && elapsedSeconds > planned * options.HangFactor)
                {
                    Emit(FormattableString.Invariant($"HANG chunk={active.Chunk.Name} runningSeconds={Math.Floor(elapsedSeconds)}"));
                    _hungGeneration = active.Chunk.Name + "/" + active.Generation;
                }

                if (heartbeatDue)
                {
                    var outstanding = schedule.Chunks.Values.Where(row => IsOutstanding(chunks, row)).ToArray();
                    var lowerBound = outstanding.Sum(row =>
                        Math.Max(0, costs.GetValueOrDefault(row.Name) - (row.Name == active?.Chunk.Name ? elapsedSeconds : 0)));
                    var unpriced = outstanding.Count(row => costs.GetValueOrDefault(row.Name) <= 0);
                    EmitHeartbeat(schedule.Chunks.Count, outstanding.Length, active?.Chunk.Name, lowerBound, unpriced);
                }
            }
            else if (_terminalReported && Elapsed >= _nextHeartbeat)
            {
                // The never stop condition still owes a heartbeat after the terminal event.
                var outstanding = schedule.Chunks.Values.Count(row => IsOutstanding(chunks, row));
                EmitHeartbeat(schedule.Chunks.Count, outstanding, null, 0, outstanding);
            }

            foreach (var error in errors) Emit("POLLERR " + error);
            var diagnosticChanged = runDiagnostic != state.RunDiagnostic && (runDiagnostic != null || terminal?.IsVerified == true);
            if (diagnosticChanged && runDiagnostic != null)
            {
                Emit("UNVERIFIED scope=run reason=" + runDiagnostic);
                failures = true;
            }

            if (terminal?.IsVerified == true && !_terminalReported && runDiagnostic == null)
            {
                if (terminal.AbortReason != null) Emit("ABORTED reason=" + terminal.AbortReason);
                else if (terminal.Exit == 0 && confirmedFailure) Emit("FAIL scope=run reason=chunk-failure exit=0");
                else Emit(FormattableString.Invariant($"COMPLETED exit={terminal.Exit} testsPassed={Bool(terminal.TestsPassed)} coverageComplete={Bool(terminal.CoverageComplete)} trx={trxDone} scheduled={schedule.Chunks.Count}"));
                _terminalReported = true;
                _nextHeartbeat = Elapsed + _heartbeatInterval;
            }

            foreach (var (chunk, observation) in changes) state.Chunks[chunk] = observation.Result;
            if (diagnosticChanged) state.RunDiagnostic = runDiagnostic;
            var learnedGeneration = state.LaunchGeneration == null && schedule.LaunchGeneration != null;
            if (learnedGeneration) state.LaunchGeneration = schedule.LaunchGeneration;
            if ((first && reconciledOnRearm == null) || changes.Count > 0 || diagnosticChanged || learnedGeneration)
                SaveState(statePath, state);

            if (options.Once && (runDiagnostic != null || chunks.Values.Any(chunk => chunk.IsUnverified))
                && terminal?.AbortReason == null) return 1;
            if (options.Until == "never") return null;
            if (terminal?.AbortReason != null) return 3;
            if (options.Until == "any-failure" && failures) return 1;
            return terminal?.IsVerified == true ? terminal.Exit == 0 && !gap && !confirmedFailure ? 0 : 1 : null;
        }

        private static string EncodeTestName(string name, out bool truncated)
        {
            var encoded = new StringBuilder().Append('"');
            truncated = false;
            foreach (var rune in name.EnumerateRunes())
            {
                var escaped = JsonEncodedText.Encode(rune.ToString()).ToString();
                if (encoded.Length + escaped.Length + 1 > EncodedTestNameLimit)
                {
                    truncated = true;
                    break;
                }
                encoded.Append(escaped);
            }
            return encoded.Append('"').ToString();
        }

        private static bool IsOutstanding(Dictionary<string, ChunkObservation> chunks, Chunk chunk) =>
            !chunks.TryGetValue(chunk.Name, out var result) || result.Result == ChunkResult.Pending || result.IsUnverified;

        private void EmitHeartbeat(int scheduled, int outstanding, string? active, double lowerBound, int unpriced)
        {
            Emit(FormattableString.Invariant($"HEARTBEAT done={scheduled - outstanding} outstanding={outstanding} running={active ?? "none"} etaLowerBoundSeconds={lowerBound:0.##} unpriced={unpriced}"));
            _nextHeartbeat = Elapsed + _heartbeatInterval;
        }

        private SavedState? LoadState(string path, Schedule schedule)
        {
            var record = ReadRecord(files, path);
            if (record == null) return null;
            var saved = record.Value.Deserialize<SavedState>(Json);
            if (saved?.Format != StateFormat || saved.RunId != schedule.RunId || saved.Attempt != schedule.Attempt
                || saved.LaunchGeneration != null && saved.LaunchGeneration != schedule.LaunchGeneration
                || saved.Chunks == null || saved.Chunks.Values.Any(row => row?.Status is not ("pending" or "passed" or "completed" or "failed" or "unverified")
                    || (row.FailureDigest != null) != (row.Status is "failed" or "unverified")))
                throw new InvalidDataException(path + ": invalid follow state or state belongs to a different runId/attempt.");

            var chunks = new Dictionary<string, ChunkResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var (chunk, result) in saved.Chunks)
                if (!chunks.TryAdd(chunk, result))
                    throw new InvalidDataException(path + ": duplicate follow state for " + chunk + ".");
            return saved with { Chunks = chunks };
        }

        private void SaveState(string path, SavedState state)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var stream = files.FileStream.New(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream) JsonSerializer.Serialize(stream, state, Json);
                // Report and flush first. Losing the process during replacement can replay a line on re-arm.
                files.File.Move(temp, path, overwrite: true);
            }
            finally
            {
                files.File.Delete(temp);
            }
        }

        private string RequireDirectory(string path, string flag)
        {
            if (string.IsNullOrWhiteSpace(path) || !files.Directory.Exists(path))
                throw new InvalidDataException(flag + " directory missing or unreadable: " + path);
            return files.Path.TrimEndingDirectorySeparator(files.Path.GetFullPath(path));
        }

        private static T? Observe<T>(Func<T?> read, string name, List<string> errors) where T : class
        {
            try { return read(); }
            catch (Exception error) when (ReadFailure(error))
            {
                errors.Add(name + ": " + error.Message);
                return null;
            }
        }

        private static bool ReadFailure(Exception error) => OperatorRcStatus.ReadError(error)
            || error is InvalidDataException or JsonException or XmlException or XPathException;

        private TimeSpan Elapsed => host.Clock.GetElapsedTime(_started);
        private static string Bool(bool value) => value ? "true" : "false";

        private void Emit(string line)
        {
            host.Out.WriteLine(line.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
                .Replace("\u0085", "\\u0085", StringComparison.Ordinal).Replace("\u2028", "\\u2028", StringComparison.Ordinal)
                .Replace("\u2029", "\\u2029", StringComparison.Ordinal));
            host.Out.Flush();
        }
    }
}
