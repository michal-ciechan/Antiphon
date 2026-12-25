// Earlier elapsed times for each chunk of a live rc run, for the shared ETA (OperatorTrxStatus). A chunk name such as
// all-group-4 is a position in a plan: the next plan can put other classes under it. A price therefore follows what the
// chunk holds. For each scheduled chunk, in order:
//   1. the elapsed time of the same chunk in the newest earlier run whose plan (groups-planned-<suite>.json) gives that
//      name the same classes and at least nine tenths of the same tests. A chunk named all is its whole suite;
//   2. else the sum of its classes' shares. A class's share of a chunk's elapsed time is its part of that chunk's summed
//      test durations, so tests that ran side by side are not counted twice. A class split over several chunks is
//      priced by the number of its planned tests. Classes without history (at most half) take the mean of the others;
//   3. else no price: the ETA names the chunk and stays a lower bound.
// The complete previous run comes first, then the newest runs before the live one, stopped ones included: a chunk that
// finished there is as good a measurement as any. Earlier runs do not change, so one instance reads each of them once,
// and opens only the results it needs. Read-only. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;
using System.Xml;

namespace Antiphon.Nightly
{
    /// <summary>Chunk prices from earlier runs. Keep one instance for a watch, so each earlier run is read once.</summary>
    internal sealed class QualificationHistory
    {
        private const int MaximumEarlierRuns = 8;
        private const double SameTests = 0.9;
        private const string WholeSuite = "all";
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

        private readonly Dictionary<string, EarlierRun> _runs = new Dictionary<string, EarlierRun>(Names);

        internal sealed record Chunk(string Suite, string Name)
        {
            public string Key => Suite + "-" + Name;
        }

        /// <summary>The prices, and how many chunks each run directory priced.</summary>
        internal sealed record Prices(Dictionary<string, TimeSpan> Elapsed, Dictionary<string, int> Sources);

        /// <summary>
        /// The price of each planned chunk that has one. baseline holds the complete previous run's times (its directory is
        /// baselineDir, or both are empty); others are the remaining earlier runs, newest first.
        /// </summary>
        internal Prices Price(IFileSystem files, string liveDir, string liveTimingRoot, string liveRunId, IReadOnlyList<Chunk> planned,
            string baselineDir, IReadOnlyDictionary<string, TimeSpan> baseline, IEnumerable<string> others)
        {
            var live = new Plans(files, liveDir, liveTimingRoot, liveRunId);
            var runs = (baselineDir == null ? Array.Empty<string>() : new[] { baselineDir })
                .Concat(others.Where(dir => !Names.Equals(dir, baselineDir)).Take(MaximumEarlierRuns)).Select(dir => Run(files, dir)).ToArray();
            var prices = new Prices(new Dictionary<string, TimeSpan>(Names), new Dictionary<string, int>(Names));
            foreach (var chunk in planned)
            {
                var contents = live.Group(chunk);
                foreach (var run in runs)
                {
                    var isBaseline = run.Directory == baselineDir;
                    if (!SameContents(chunk, contents, run.Plans.Group(chunk), isBaseline)) continue;
                    var elapsed = isBaseline ? baseline.TryGetValue(chunk.Key, out var known) ? known : (TimeSpan?)null : run.Elapsed(chunk);
                    if (elapsed == null) continue;
                    Add(prices, chunk, elapsed.Value, run);
                    break;
                }
                if (!prices.Elapsed.ContainsKey(chunk.Key)) ByClass(prices, chunk, contents, live, runs);
            }
            return prices;
        }

        private static void ByClass(Prices prices, Chunk chunk, Group contents, Plans live, EarlierRun[] runs)
        {
            if (contents == null || contents.Classes.Count == 0) return;
            var seconds = 0.0;
            var priced = 0;
            EarlierRun first = null;
            foreach (var name in contents.Classes)
            {
                foreach (var run in runs)
                {
                    var whole = run.ClassSeconds(chunk.Suite, name);
                    if (whole == null) continue;
                    seconds += whole.Value * live.Part(chunk.Suite, contents, name);
                    priced++;
                    first ??= run;
                    break;
                }
            }
            if (priced == 0 || priced * 2 < contents.Classes.Count) return;
            Add(prices, chunk, TimeSpan.FromSeconds(seconds * contents.Classes.Count / priced), first);
        }

        private static void Add(Prices prices, Chunk chunk, TimeSpan elapsed, EarlierRun run)
        {
            prices.Elapsed[chunk.Key] = elapsed;
            prices.Sources[run.Directory] = prices.Sources.GetValueOrDefault(run.Directory) + 1;
        }

        private EarlierRun Run(IFileSystem files, string dir)
        {
            if (!_runs.TryGetValue(dir, out var run)) _runs[dir] = run = new EarlierRun(files, dir);
            return run;
        }

        // Without both plans, only the complete previous run is taken by name.
        private static bool SameContents(Chunk chunk, Group live, Group earlier, bool trustName)
        {
            if (Names.Equals(chunk.Name, WholeSuite)) return true;
            if (live == null || earlier == null || live.Classes.Count == 0 || earlier.Classes.Count == 0) return trustName;
            if (!live.Classes.SetEquals(earlier.Classes)) return false;
            return live.Tests.Count(earlier.Tests.Contains) >= SameTests * Math.Max(live.Tests.Count, earlier.Tests.Count);
        }

        private static bool Unreadable(Exception error) =>
            OperatorRcStatus.ReadError(error) || error is JsonException || error is XmlException || error is InvalidDataException || error is FormatException;

        private sealed record Group(string Name, HashSet<string> Classes, HashSet<string> Tests)
        {
            // Tests are listed per chunk, not per class, so a chunk's classes share its count evenly.
            public double Weight => Math.Max(1, Tests.Count) / (double)Classes.Count;
        }

        /// <summary>A run's groups-planned-&lt;suite&gt;.json files, each read when its suite is first asked for.</summary>
        private sealed class Plans
        {
            private readonly IFileSystem _files;
            private readonly string[] _directories;
            private readonly Dictionary<string, Dictionary<string, Group>> _suites = new Dictionary<string, Dictionary<string, Group>>(Names);

            public Plans(IFileSystem files, string runDir, string timingRoot, string runId)
            {
                _files = files;
                var logs = files.Path.GetDirectoryName(runDir);
                _directories = new[]
                {
                    timingRoot, string.IsNullOrEmpty(runId) || string.IsNullOrEmpty(logs) ? null : files.Path.Combine(logs, "timing-" + runId),
                    files.Path.Combine(runDir, "timing"), runDir,
                }.Where(dir => !string.IsNullOrEmpty(dir)).Distinct(Names).ToArray();
            }

            public Group Group(Chunk chunk) => Suite(chunk.Suite).GetValueOrDefault(chunk.Name);

            public IEnumerable<Group> Holding(string suite, string className) => Suite(suite).Values.Where(group => group.Classes.Contains(className));

            /// <summary>The part of the class's planned tests that this group holds (1 unless the class is split).</summary>
            public double Part(string suite, Group group, string className) => group.Weight / Holding(suite, className).Sum(other => other.Weight);

            private Dictionary<string, Group> Suite(string suite)
            {
                if (_suites.TryGetValue(suite, out var groups)) return groups;
                foreach (var dir in _directories)
                    if ((groups = Read(_files.Path.Combine(dir, "groups-planned-" + suite + ".json"))) != null) break;
                return _suites[suite] = groups ?? new Dictionary<string, Group>(Names);
            }

            private Dictionary<string, Group> Read(string path)
            {
                try
                {
                    RcQualificationRecords.PathStamp(_files, path);
                    using var stream = RcQualificationRecords.OpenSharedRead(_files, path);
                    using var document = JsonDocument.Parse(stream);
                    if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("groups", out var rows)
                        || rows.ValueKind != JsonValueKind.Array) return null;
                    var groups = new Dictionary<string, Group>(Names);
                    foreach (var row in rows.EnumerateArray())
                    {
                        var name = row.ValueKind == JsonValueKind.Object && row.TryGetProperty("chunk", out var chunk) && chunk.ValueKind == JsonValueKind.String
                            ? chunk.GetString() : null;
                        if (!string.IsNullOrEmpty(name))
                            groups[name] = new Group(name, Texts(row, "classes").Select(NightlyClassNames.Bare).ToHashSet(StringComparer.Ordinal),
                                Texts(row, "plannedTestIds").ToHashSet(StringComparer.Ordinal));
                    }
                    return groups;
                }
                catch (Exception error) when (Unreadable(error))
                {
                    return null;
                }
            }

            private static IEnumerable<string> Texts(JsonElement row, string name) =>
                row.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
                    ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString())
                    : Enumerable.Empty<string>();
        }

        /// <summary>One earlier run: its plans, and the results of the chunks asked for.</summary>
        private sealed class EarlierRun
        {
            private readonly IFileSystem _files;
            private readonly Dictionary<string, Result> _results = new Dictionary<string, Result>(Names);
            private readonly Dictionary<(string Suite, string Class), double?> _classes = new Dictionary<(string Suite, string Class), double?>();

            public EarlierRun(IFileSystem files, string dir)
            {
                _files = files;
                Directory = dir;
                var schedule = OperatorRcStatus.ReadRecord(files, files.Path.Combine(dir, "dispatch-schedule.json"), null, required: false);
                Plans = new Plans(files, dir, null, OperatorRcStatus.Text(schedule, "runId"));
            }

            public string Directory { get; }

            public Plans Plans { get; }

            public TimeSpan? Elapsed(Chunk chunk) => OperatorTrxStatus.IsCommandSuite(chunk.Suite, chunk.Name)
                ? OperatorTrxStatus.CommandElapsed(OperatorRcStatus.ReadRecord(_files,
                    _files.Path.Combine(Directory, chunk.Key + ".timing.json"), null, required: false))
                : Read(chunk)?.Elapsed;

            /// <summary>The whole class's elapsed time in this run, scaled up when only part of a split class finished.</summary>
            public double? ClassSeconds(string suite, string className)
            {
                if (_classes.TryGetValue((suite, className), out var known)) return known;
                double seconds = 0, part = 0;
                foreach (var group in Plans.Holding(suite, className))
                {
                    var result = Read(new Chunk(suite, group.Name));
                    if (result == null || result.TestSeconds <= 0 || !result.Classes.TryGetValue(className, out var own)) continue;
                    seconds += result.Elapsed.TotalSeconds * own / result.TestSeconds;
                    part += Plans.Part(suite, group, className);
                }
                return _classes[(suite, className)] = part > 0 ? seconds / part : (double?)null;
            }

            private Result Read(Chunk chunk)
            {
                if (_results.TryGetValue(chunk.Key, out var known)) return known;
                Result result = null;
                try
                {
                    var path = _files.Path.Combine(Directory, chunk.Key + ".trx");
                    RcQualificationRecords.PathStamp(_files, path);
                    var document = new XmlDocument { XmlResolver = null };
                    using (var stream = RcQualificationRecords.OpenSharedRead(_files, path))
                    using (var reader = XmlReader.Create(stream, OperatorTrxStatus.ReaderSettings()))
                        document.Load(reader);
                    var parts = document.DocumentElement.ChildNodes.OfType<XmlElement>().ToArray();
                    var times = parts.FirstOrDefault(part => part.LocalName == "Times");
                    var start = OperatorRcStatus.Time(times?.GetAttribute("start"));
                    var finish = OperatorRcStatus.Time(times?.GetAttribute("finish"));
                    // Without a ResultSummary the chunk never finished.
                    if (start != null && finish >= start && parts.Any(part => part.LocalName == "ResultSummary"))
                    {
                        var classes = NightlyTrx.ClassDurations(document).GroupBy(row => NightlyClassNames.Bare(row.Key), StringComparer.Ordinal)
                            .ToDictionary(rows => rows.Key, rows => rows.Sum(row => row.Value), StringComparer.Ordinal);
                        result = new Result(finish.Value - start.Value, classes, classes.Values.Sum());
                    }
                }
                catch (Exception error) when (Unreadable(error))
                {
                    // Missing or incomplete: this run has no time for the chunk.
                }
                return _results[chunk.Key] = result;
            }

            private sealed record Result(TimeSpan Elapsed, Dictionary<string, double> Classes, double TestSeconds);
        }
    }
}
