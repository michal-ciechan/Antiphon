// CARD-2810: scripts/antiphon test-linux, one command that runs every Linux-only test and the Integration lane on a Linux
// host and says at the end whether everything that had to run did run. The order: checks, one build, the list
// (LinuxTestsList), the groups in lanes, the comparison and the summary (LinuxTestsSummary). The run folder says "not
// complete" from the start until the comparison has been made, so a killed run is never green; --resume runs only what has
// no result yet. What touches the machine is behind ILinuxTestsMachine (LinuxTestsMachine). Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace Antiphon.Nightly
{
    public sealed class LinuxTestsOptions
    {
        public const string Name = "test-linux";
        public const string Usage = Name + " [--only linux-only|integration] [--suites <id,id>] [--lanes 4] [--plan] [--resume <run folder>] [--no-docker] [--no-slot]"
            + " | " + Name + " --take-costs <run folder or its " + LinuxTestsCosts.RunFileName + ">";
        public const int DefaultLanes = 4;

        /// <summary>With more reds than this something is broken, and second tries would only cost time.</summary>
        public const int MostSecondTries = 25;

        /// <summary>The second tries of one part may run this long together, without their waits for a slot.</summary>
        public const double SecondTrySeconds = 3600;

        /// <summary>linux-only, integration, or empty for both; null when not given.</summary>
        public string Only { get; init; }

        /// <summary>The named suites, or null when not given.</summary>
        public string[] Suites { get; init; }
        public int Lanes { get; init; } = DefaultLanes;
        public bool Plan { get; init; }
        public string Resume { get; init; }

        /// <summary>A run folder or its class-costs.json, to take the measured times over; nothing is run.</summary>
        public string TakeCosts { get; init; }
        public bool NoDocker { get; init; }
        public bool NoSlot { get; init; }

        public static LinuxTestsOptions Parse(IReadOnlyList<string> arguments)
        {
            string only = null, resume = null, costs = null;
            string[] suites = null;
            var lanes = DefaultLanes;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < arguments.Count; i++)
            {
                var flag = arguments[i];
                if (!seen.Add(flag)) throw new NightlyUsageException("repeated option " + flag);
                if (flag is "--plan" or "--no-docker" or "--no-slot") continue;
                if (flag is not ("--only" or "--suites" or "--lanes" or "--resume" or "--take-costs")) throw new NightlyUsageException("unknown option " + flag);
                if (++i == arguments.Count || string.IsNullOrWhiteSpace(arguments[i]) || arguments[i].StartsWith("--", StringComparison.Ordinal))
                    throw new NightlyUsageException(flag + " needs a value");
                var value = arguments[i];
                if (flag == "--resume") resume = Path.GetFullPath(value);
                else if (flag == "--take-costs") costs = Path.GetFullPath(value);
                else if (flag == "--suites") suites = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(suite => suite, StringComparer.Ordinal).ToArray();
                else if (flag == "--only") only = value is LinuxTestsList.LinuxOnly or LinuxTestsList.Integration ? value
                    : throw new NightlyUsageException("--only is " + LinuxTestsList.LinuxOnly + " or " + LinuxTestsList.Integration + ", not " + value);
                else if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out lanes) || lanes < 1 || lanes > 16)
                    throw new NightlyUsageException("--lanes is a number from 1 to 16, not " + value);
            }
            if (costs != null && seen.Count > 1) throw new NightlyUsageException("--take-costs runs nothing and takes no other option");
            return new LinuxTestsOptions
            {
                TakeCosts = costs, Only = only, Suites = suites, Lanes = lanes, Resume = resume,
                Plan = seen.Contains("--plan"), NoDocker = seen.Contains("--no-docker"), NoSlot = seen.Contains("--no-slot"),
            };
        }
    }

    /// <summary>How one launch ended (LinuxGroupEnd), the host's exit code when it ended by itself, and its seconds.</summary>
    public sealed record LinuxGroupRun(string Ended, int? Exit, double Seconds);

    /// <summary>The machine as the run sees it. A BuildSlotCleanupException from it stops the run: what runs is unknown.</summary>
    public interface ILinuxTestsMachine
    {
        string HostId { get; }

        /// <summary>What this host or shell lacks for the run, each said so that a person can mend it; empty when nothing.</summary>
        IReadOnlyList<string> Missing(bool docker);
        string Head();

        /// <summary>git's changed and untracked files.</summary>
        IReadOnlyList<string> Changes();

        /// <summary>Builds the solution once; the exit code.</summary>
        int Build(string log, bool noSlot);

        /// <summary>The compiled tests of an assembly (discovery nodes); a refusal when they cannot be listed.</summary>
        object[] List(PolicySuite suite, string folder);

        /// <summary>The platform markers of a suite's built assembly.</summary>
        LinuxTestsMarkers Markers(PolicySuite suite);

        /// <summary>Runs one group; its files go to folder (LinuxTestsFolder's names).</summary>
        LinuxGroupRun Run(LinuxTestGroup group, string folder, bool noSlot);
    }

    /// <summary>run.json: what a resume must match.</summary>
    public sealed class LinuxTestsRunFile
    {
        public string Format { get; set; } = "antiphon-linux-tests-run-v1";
        public string Sha { get; set; } = "";
        public string Only { get; set; } = "";
        public string[] Suites { get; set; } = Array.Empty<string>();

        /// <summary>The list's digest; empty until the tests were listed once.</summary>
        public string List { get; set; } = "";
    }

    /// <summary>The run's fixed inputs, read from the checkout (a test gives its own).</summary>
    public sealed class LinuxTestsInputs
    {
        public ExecutionPolicy Policy { get; init; }
        public NightlyClassCosts Costs { get; init; }
        public object[] SkipRoster { get; init; } = Array.Empty<object>();

        /// <summary>Where a new run folder goes.</summary>
        public string RunsFolder { get; init; } = "";

        public static LinuxTestsInputs Of(string checkout) => new LinuxTestsInputs
        {
            Policy = NightlyPolicy.Read(checkout, NightlyPolicy.PolicyPath(checkout)).Object,
            Costs = LinuxTestsCosts.Prices(checkout),
            SkipRoster = NightlyChunkVerdict.SkipRoster(Path.Combine(checkout, "tests", "expected-platform-skips.json")),
            RunsFolder = Path.Combine(checkout, "logs", "linux-tests"),
        };
    }

    public sealed class LinuxTestsRun
    {
        private readonly LinuxTestsOptions _options;
        private readonly LinuxTestsInputs _inputs;
        private readonly ILinuxTestsMachine _machine;
        private readonly TextWriter _out;
        private readonly TextWriter _error;
        private readonly TimeProvider _clock;
        private readonly CancellationToken _cancellation;
        private readonly ConcurrentQueue<string> _notComplete = new ConcurrentQueue<string>();
        private string _folder;
        private LinuxTestsRunFile _run;
        private LinuxTestsPart _part;
        private LinuxTestsList _list;
        private LinuxTestsSuite[] _compiled;

        private LinuxTestsRun(LinuxTestsOptions options, LinuxTestsInputs inputs, ILinuxTestsMachine machine, TextWriter output, TextWriter error,
            TimeProvider clock, CancellationToken cancellation)
        {
            _options = options;
            _inputs = inputs;
            _machine = machine;
            _out = TextWriter.Synchronized(output);
            _error = TextWriter.Synchronized(error);
            _clock = clock;
            _cancellation = cancellation;
        }

        /// <summary>The command's exit code: 0 green, 1 red, 2 refused, 3 it did not run completely (LinuxTestsSummary).</summary>
        public static int Execute(LinuxTestsOptions options, LinuxTestsInputs inputs, ILinuxTestsMachine machine, TextWriter output, TextWriter error,
            TimeProvider clock, CancellationToken cancellation) =>
            new LinuxTestsRun(options, inputs, machine, output, error, clock, cancellation).Execute();

        private int Execute()
        {
            // First: git may refuse the wrong user too, with a less useful text.
            var missing = _machine.Missing(docker: !_options.NoDocker && !_options.Plan);
            if (missing.Count > 0) return Refuse(missing);
            var refusals = new List<string>();
            var changes = _machine.Changes();
            if (changes.Count > 0) refusals.Add("the checkout has changes, so its results would belong to no commit: " + Some(changes));
            var sha = _machine.Head();
            if (_options.Resume != null) refusals.AddRange(Differences(sha));
            if (refusals.Count > 0) return Refuse(refusals);

            _run ??= new LinuxTestsRunFile { Sha = sha, Only = _options.Only ?? "", Suites = _options.Suites ?? Array.Empty<string>() };
            var suites = LinuxTestsList.Suites(_inputs.Policy, _run.Suites);
            _folder = _options.Resume ?? Path.Combine(_inputs.RunsFolder,
                _clock.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + sha.Substring(0, Math.Min(8, sha.Length)));
            Directory.CreateDirectory(_folder);
            FileStream hold;
            try { hold = new FileStream(Path.Combine(_folder, "run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return Refuse(new[] { "another " + LinuxTestsOptions.Name + " uses " + _folder }); }
            using (hold) return Held(suites);
        }

        // Why the run folder and this start do not belong together, one line per difference.
        private IEnumerable<string> Differences(string sha)
        {
            _run = LinuxTestsFolder.Read<LinuxTestsRunFile>(Path.Combine(_options.Resume, "run.json"));
            if (_run == null) return new[] { "--resume: " + _options.Resume + " is no run folder (it has no run.json)" };
            var differences = new List<string>();
            if (_run.Sha != sha) differences.Add("--resume: the run is of " + _run.Sha + ", the checkout is at " + sha);
            if (_options.Only != null && _options.Only != _run.Only)
                differences.Add("--resume: the run has " + (_run.Only.Length == 0 ? "no --only" : "--only " + _run.Only) + ", this start has --only " + _options.Only);
            if (_options.Suites != null && !_options.Suites.SequenceEqual(_run.Suites, StringComparer.OrdinalIgnoreCase))
                differences.Add("--resume: the run has " + (_run.Suites.Length == 0 ? "no --suites" : "--suites " + string.Join(",", _run.Suites)) + ", this start has --suites "
                    + string.Join(",", _options.Suites));
            return differences;
        }

        private int Held(PolicySuite[] suites)
        {
            var number = LinuxTestsFolder.Parts(_folder).LastOrDefault() + 1;
            _part = new LinuxTestsPart { Part = number, StartedUtc = Now(), Host = _machine.HostId, Lanes = _options.Lanes, NoSlot = _options.NoSlot };
            WritePart();
            LinuxTestsFolder.Write(Path.Combine(_folder, "run.json"), _run);
            _out.WriteLine(LinuxTestsOptions.Name + ": run folder " + _folder + (number == 1 ? "" : ", part " + number) + (_options.NoSlot ? ", without build slots" : ""));
            // A resume keeps the earlier summary until its list is known to be the same.
            if (number == 1) WriteUnfinished();
            try
            {
                return Run(suites, number);
            }
            catch (Exception e) when (e is BuildSlotCleanupException || e is NightlyRefusal || e is IOException || e is UnauthorizedAccessException)
            {
                _notComplete.Enqueue(e.Message);
                return Finish();
            }
        }

        private int Run(PolicySuite[] suites, int number)
        {
            var folder = LinuxTestsFolder.Part(_folder, number);
            var log = Path.Combine(folder, "build.log");
            _out.WriteLine(LinuxTestsOptions.Name + ": building the solution, log " + log);
            var exit = _machine.Build(log, _options.NoSlot);
            // A change that is gone again would still be in the outputs.
            CheckCheckout("after the build");
            if (Stopped()) return Finish();
            if (exit != 0)
            {
                _notComplete.Enqueue("the build ended with exit code " + exit + ": see " + log);
                return Finish();
            }

            _out.WriteLine(LinuxTestsOptions.Name + ": listing the tests of " + suites.Length + " assemblies");
            var compiled = _compiled = new LinuxTestsSuite[suites.Length];
            Lanes(suites.Length, i => compiled[i] = new LinuxTestsSuite(suites[i].Id, suites[i].Assembly,
                _machine.List(suites[i], Path.Combine(folder, "list", suites[i].Assembly)), _machine.Markers(suites[i])));
            if (Stopped() || !_notComplete.IsEmpty) return Finish();

            var outside = _run.Suites.Length > 0 ? null : LinuxTestsList.Outside(_inputs.Policy)
                .Select(suite => new LinuxTestsSuite(suite.Id, suite.Assembly, Array.Empty<object>(), _machine.Markers(suite))).ToArray();
            _list = LinuxTestsList.Build(_inputs.Policy, compiled, outside, _inputs.SkipRoster, _run.Only);
            var refusal = KeepList();
            if (refusal != null)
            {
                EndPart(LinuxTestsPart.RanNothing);
                return Refuse(new[] { refusal });
            }

            var earlier = LinuxTestsFolder.Results(_folder);
            var done = LinuxTestsSummary.Done(_list, earlier);
            var groups = _list.Groups(compiled, done, _inputs.Costs, "p" + number + "-");
            _out.WriteLine(LinuxTestsOptions.Name + ": " + _list.Tests.Length + " tests listed, " + done.Count + " have a result, "
                + groups.Length + " groups to run in " + _options.Lanes + " lanes, planned " + Minutes(groups.Sum(group => group.EstimatedSeconds)) + " min of test time");
            if (_options.Plan)
            {
                foreach (var group in groups)
                    _out.WriteLine(group.Id + "  " + Minutes(group.EstimatedSeconds) + " min  " + group.Tests.Length + " tests  " + group.Assembly + "  "
                        + string.Join(", ", group.Classes.Select(NightlyClassNames.Simple))
                        + (LinuxTestsSummary.Over(group.EstimatedSeconds) ? "  (one method over 30 minutes; it gets " + Minutes(group.LimitSeconds) + ")" : ""));
                const string planned = "--plan: nothing was run";
                if (number > 1)
                {
                    EndPart(LinuxTestsPart.RanNothing);
                    _out.WriteLine(LinuxTestsOptions.Name + ": " + planned + ", the summary is unchanged");
                    return LinuxTestsSummary.NotCompleteExit;
                }
                _notComplete.Enqueue(planned);
                return Finish();
            }

            WriteUnfinished();
            CheckCheckout("before the first group");
            Lanes(groups.Length, i => RunGroup(groups[i], number));
            // One lane, and only when every group ran: a resume runs the rest first.
            if (!Stopped() && _notComplete.IsEmpty) Lanes(1, _ => SecondTries(number));
            Stopped();
            return Finish();
        }

        // What is red or without a result runs once more, alone and one after the other: tests that only disturb each other
        // are then told from tests that are broken. The summary never calls such a test plainly passed.
        private void SecondTries(int number)
        {
            var soFar = Compare(Array.Empty<string>());
            var reds = soFar.Failed.Concat(soFar.NoResult).Select(row => row.Assembly + ":" + row.Test).ToHashSet(StringComparer.Ordinal);
            var had = LinuxTestsFolder.Results(_folder).Where(group => group.SecondTry && group.Ended is LinuxGroupEnd.Ended or LinuxGroupEnd.OutOfTime)
                .Select(group => group.Assembly + ":" + group.What).ToHashSet(StringComparer.Ordinal);
            var open = _list.Tests.Where(test => reds.Contains(test.Key()) && !had.Contains(test.Key())).ToArray();
            if (open.Length == 0) return;
            if (reds.Count > LinuxTestsOptions.MostSecondTries)
            {
                Say("none: " + reds.Count + " tests are red or have no result, more than " + LinuxTestsOptions.MostSecondTries);
                return;
            }
            var groups = open.Select(test => _list.Groups(_compiled, _list.Tests.Where(other => other != test).Select(other => other.Key()).ToHashSet(StringComparer.Ordinal), _inputs.Costs, "").Single())
                .OrderBy(group => group.EstimatedSeconds).ToArray();
            var used = 0.0;
            for (var i = 0; i < groups.Length; i++)
            {
                var left = LinuxTestsOptions.SecondTrySeconds - used;
                if (left <= 0)
                {
                    Say(i + " of " + groups.Length + " tests alone, then the " + LinuxTestsOptions.SecondTrySeconds / 60 + " minutes for second tries were used up");
                    return;
                }
                groups[i].Id = "p" + number + "-again-" + (i + 1).ToString("00", CultureInfo.InvariantCulture);
                groups[i].SecondTry = true;
                groups[i].LimitSeconds = Math.Min(groups[i].LimitSeconds, left);
                used += RunGroup(groups[i], number);
                if (Stopped() || !_notComplete.IsEmpty) return;
            }
            Say(groups.Length + " tests alone, " + Minutes(used) + " min");

            void Say(string text)
            {
                lock (_part) _part.SecondTries = text;
                WritePart();
                _out.WriteLine(LinuxTestsOptions.Name + ": second tries: " + text);
            }
        }

        // Answers the host's seconds.
        private double RunGroup(LinuxTestGroup group, int number)
        {
            var folder = LinuxTestsFolder.Group(_folder, number, group.Id);
            LinuxTestsFolder.Write(Path.Combine(folder, LinuxTestsFolder.GroupName), group);
            _out.WriteLine(group.Id + " " + group.Assembly + ": " + group.Tests.Length + " tests, planned " + Minutes(group.EstimatedSeconds) + " min");
            var run = _machine.Run(group, folder, _options.NoSlot);
            // Before the results are written: results without this check do not count after a kill.
            CheckCheckout("at the end of " + group.Id);
            var result = LinuxTestsFolder.Collect(group, number, folder, run.Ended, run.Exit, run.Seconds);
            if (run.Exit == TestHostExit.Abnormal)
                _out.WriteLine(group.Id + " " + TestHostExit.FromLog(TestHostExit.Abnormal, Path.Combine(folder, LinuxTestsFolder.OutputName)));
            if (run.Ended == LinuxGroupEnd.NoSlot) _notComplete.Enqueue("group " + group.Id + " (" + group.Assembly + ") got no build slot");
            _out.WriteLine(group.Id + " " + run.Ended + (run.Exit.HasValue ? " with exit code " + run.Exit : "") + " after " + Minutes(run.Seconds) + " min: "
                + result.Results.Length + " results, " + result.Results.Count(row => row.Outcome == "Failed") + " failed");
            return run.Seconds;
        }

        // Runs the numbered pieces in lanes, in order. A lane's exception stops the start of new pieces, never a running one.
        private void Lanes(int count, Action<int> piece)
        {
            var next = -1;
            var stop = false;
            var lanes = Enumerable.Range(0, Math.Min(_options.Lanes, count)).Select(_ => new Thread(() =>
            {
                while (!Volatile.Read(ref stop) && !_cancellation.IsCancellationRequested)
                {
                    var i = Interlocked.Increment(ref next);
                    if (i >= count) return;
                    try { piece(i); }
                    catch (Exception e)
                    {
                        _notComplete.Enqueue(e.Message);
                        Volatile.Write(ref stop, true);
                    }
                }
            })).ToArray();
            foreach (var lane in lanes) lane.Start();
            foreach (var lane in lanes) lane.Join();
        }

        // The first listing is the run's list; every later one must be the same.
        private string KeepList()
        {
            var path = Path.Combine(_folder, "list.json");
            var digest = _list.Digest();
            if (_run.List.Length == 0)
            {
                LinuxTestsFolder.Write(path, _list.Tests);
                _run.List = digest;
                LinuxTestsFolder.Write(Path.Combine(_folder, "run.json"), _run);
                return null;
            }
            if (_run.List == digest) return null;
            var before = (LinuxTestsFolder.Read<LinuxTest[]>(path) ?? Array.Empty<LinuxTest>()).Select(Identity).ToHashSet(StringComparer.Ordinal);
            var now = _list.Tests.Select(Identity).ToHashSet(StringComparer.Ordinal);
            var gone = before.Except(now).ToArray();
            var added = now.Except(before).ToArray();
            return "--resume: the list of tests differs: only in the run " + Some(gone) + "; only in this build " + Some(added);

            static string Identity(LinuxTest test) => test.Key() + " (" + test.Cases + " cases)";
        }

        private bool Stopped()
        {
            if (!_cancellation.IsCancellationRequested) return false;
            if (!_notComplete.Contains("it was interrupted")) _notComplete.Enqueue("it was interrupted");
            return true;
        }

        private int Finish()
        {
            try { CheckCheckout("at the end of part " + _part.Part); }
            catch (NightlyRefusal e) { _notComplete.Enqueue(e.Message); }
            EndPart(_notComplete.IsEmpty ? "ran to its end" : "stopped");
            var summary = WriteSummary(_notComplete.ToArray());
            _out.WriteLine(summary.Line());
            _out.WriteLine(LinuxTestsOptions.Name + ": summary " + Path.Combine(_folder, "summary.md"));
            // In the run folder only: the checkout stays as it is until somebody takes the times over.
            if (summary.MeasuredClasses > 0) LinuxTestsFolder.Write(Path.Combine(_folder, LinuxTestsCosts.RunFileName), LinuxTestsCosts.Of(_folder));
            if (summary.ExitCode == LinuxTestsSummary.NotCompleteExit)
            {
                foreach (var reason in summary.NotComplete) _out.WriteLine(LinuxTestsOptions.Name + ": not complete: " + reason);
                _out.WriteLine(LinuxTestsOptions.Name + ": run the rest with scripts/antiphon " + LinuxTestsOptions.Name + " --resume " + _folder);
            }
            return summary.ExitCode;
        }

        // The results belong to the run's commit only while the checkout stays at it, unchanged. What is wrong is written at once.
        private void CheckCheckout(string when)
        {
            var sha = _machine.Head();
            var changes = _machine.Changes();
            lock (_part)
            {
                var wrong = new List<string>();
                if (sha != _run.Sha) wrong.Add("the checkout moved to " + sha);
                if (changes.Count > 0) wrong.Add("the checkout has changes: " + Some(changes));
                var news = wrong.Where(text => !_part.Problems.Any(known => known.StartsWith(text + " (", StringComparison.Ordinal))).ToArray();
                if (news.Length == 0) return;
                _part.Problems = _part.Problems.Concat(news.Select(text => text + " (" + when + ")")).ToArray();
                WritePart();
            }
        }

        private void EndPart(string ended)
        {
            _part.Ended = ended;
            _part.EndedUtc = Now();
            WritePart();
        }

        // The folder says "not complete" from now on; only Finish replaces that.
        private void WriteUnfinished() => WriteSummary(new[] { "the run has not ended: it still runs, or it was killed" });

        private LinuxTestsSummary WriteSummary(string[] notComplete)
        {
            var summary = Compare(notComplete);
            LinuxTestsFolder.Write(Path.Combine(_folder, "summary.json"), summary);
            LinuxTestsFolder.WriteText(Path.Combine(_folder, "summary.md"), summary.Markdown());
            return summary;
        }

        private LinuxTestsSummary Compare(string[] notComplete) => LinuxTestsSummary.Compare(new LinuxTestsEvidence
            {
                Sha = _run.Sha, Only = _run.Only, Suites = _run.Suites, RunFolder = _folder, HostId = _machine.HostId, List = _list,
                Parts = LinuxTestsFolder.Parts(_folder).Select(part => LinuxTestsFolder.Read<LinuxTestsPart>(Path.Combine(LinuxTestsFolder.Part(_folder, part), "part.json")))
                    .Where(part => part != null && part.Ended != LinuxTestsPart.RanNothing).ToArray(),
                Results = _list == null ? Array.Empty<LinuxGroupResult>() : LinuxTestsFolder.Results(_folder),
                SkipRoster = _inputs.SkipRoster, Costs = _inputs.Costs, NotComplete = notComplete,
            });

        private void WritePart() => LinuxTestsFolder.Write(Path.Combine(LinuxTestsFolder.Part(_folder, _part.Part), "part.json"), _part);

        private int Refuse(IEnumerable<string> reasons)
        {
            foreach (var reason in reasons) _error.WriteLine(LinuxTestsOptions.Name + ": refused: " + reason);
            return LinuxTestsSummary.RefusedExit;
        }

        private string Now() => _clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        private static string Minutes(double seconds) => (seconds / 60).ToString("0.0", CultureInfo.InvariantCulture);
        private static string Some(IReadOnlyCollection<string> names) =>
            names.Count == 0 ? "none" : string.Join(", ", names.Take(5)) + (names.Count > 5 ? " and " + (names.Count - 5) + " more" : "");
    }
}
