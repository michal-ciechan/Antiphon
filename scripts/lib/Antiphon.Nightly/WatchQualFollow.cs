// Verified event stream for watch-qual. State records what has already been flushed to the Monitor stream.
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
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private sealed record SavedState(string Format, string RunId, string? Attempt, Dictionary<string, ChunkResult> Chunks);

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
                var hasSavedState = saved != null;
                var state = saved ?? new SavedState(StateFormat, schedule.RunId, schedule.Attempt, new(StringComparer.OrdinalIgnoreCase));

                var exit = Poll(inputs, schedule, heartbeat, state, statePath, first: true, hasSavedState);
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
                        heartbeat = inputs.ReadHeartbeat(current);
                        schedule = current;
                    }
                    catch (Exception error) when (ReadFailure(error))
                    {
                        Emit("POLLERR " + error.Message);
                        continue;
                    }

                    exit = Poll(inputs, schedule, heartbeat, state, statePath, first: false, hasSavedState: true);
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
            string statePath, bool first, bool hasSavedState)
        {
            var errors = new List<string>();
            var terminal = Observe(() => inputs.ReadTerminal(schedule, heartbeat, host), "terminal qualification evidence", errors);
            var now = host.UtcNow;
            var chunks = new Dictionary<string, ChunkObservation>(StringComparer.OrdinalIgnoreCase);
            // On re-arm, a complete TRX can already describe a transition even if it is very new.
            // The reader verifies the document and its file stamp before it advances state.
            var minAgeSeconds = first || terminal != null ? 0 : options.MinFileAgeSeconds;
            foreach (var chunk in schedule.Chunks.Values)
            {
                var observed = Observe(() => inputs.ObserveChunk(chunk, now, minAgeSeconds),
                    chunk.Name + ".trx or timing", errors);
                if (observed != null) chunks.Add(chunk.Name, observed);
            }
            var changes = chunks.Where(pair => pair.Value.Result != state.Chunks.GetValueOrDefault(pair.Key, ChunkResult.Pending)).ToArray();
            if (first && hasSavedState)
                foreach (var (chunk, observation) in changes)
                {
                    var previous = state.Chunks.GetValueOrDefault(chunk, ChunkResult.Pending);
                    Emit($"CHANGED-SINCE-LAST-WATCH {chunk} {previous.Status} -> {observation.Result.Status}");
                }

            var trxDone = chunks.Values.Count(chunk => chunk.HasTrx);
            var failures = false;
            foreach (var (chunk, observation) in changes)
            {
                if (observation.Failures.Length == 0) continue;
                failures = true;
                Emit(FormattableString.Invariant($"FAIL chunk={chunk} failed={observation.Failures.Length} trxDone={trxDone}"));
                foreach (var test in observation.Failures)
                {
                    var prefix = string.Concat(test.Message.EnumerateRunes().Take(600).Select(rune => rune.ToString()));
                    Emit($"TEST chunk={chunk} name={JsonSerializer.Serialize(test.Name)} message={JsonSerializer.Serialize(prefix)}");
                }
            }

            if (terminal == null)
            {
                var active = Observe(() => inputs.ReadRunningChunk(schedule), "active-chunk.json", errors);
                if (active != null && chunks.TryGetValue(active.Chunk.Name, out var chunk) && chunk.Result != ChunkResult.Pending)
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
            if (terminal != null && !_terminalReported)
            {
                if (terminal.AbortReason != null) Emit("ABORTED reason=" + terminal.AbortReason);
                else Emit(FormattableString.Invariant($"COMPLETED exit={terminal.Exit} testsPassed={Bool(terminal.TestsPassed)} coverageComplete={Bool(terminal.CoverageComplete)} trx={trxDone} scheduled={schedule.Chunks.Count}"));
                _terminalReported = true;
                _nextHeartbeat = Elapsed + _heartbeatInterval;
            }

            foreach (var (chunk, observation) in changes) state.Chunks[chunk] = observation.Result;
            if (!hasSavedState || changes.Length > 0) SaveState(statePath, state);

            if (options.Until == "never") return null;
            if (terminal != null) return terminal.AbortReason != null ? 3 : terminal.Exit == 0 ? 0 : 1;
            return options.Until == "any-failure" && failures ? 1 : null;
        }

        private static bool IsOutstanding(Dictionary<string, ChunkObservation> chunks, Chunk chunk) =>
            !chunks.TryGetValue(chunk.Name, out var result) || result.Result == ChunkResult.Pending;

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
                || saved.Chunks == null || saved.Chunks.Values.Any(row => row?.Status is not ("pending" or "passed" or "completed" or "failed")
                    || (row.FailureDigest != null) != (row.Status == "failed")))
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
