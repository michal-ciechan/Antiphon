// CARD-2810: test-linux compares what ran with what had to run, and says so in one summary: summary.json for a machine and
// summary.md for a person, reds first. A listed test without a result is red, and so is a skip that
// tests/expected-platform-skips.json does not explain. Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Antiphon.Nightly
{
    /// <summary>One start of the command on a run folder: the first run, or a resume.</summary>
    public sealed class LinuxTestsPart
    {
        /// <summary>Ended: a resume that was refused after the listing, or a resume with --plan. The summary does not count it.</summary>
        public const string RanNothing = "ran nothing";

        public int Part { get; set; }
        public string StartedUtc { get; set; } = "";
        public string EndedUtc { get; set; } = "";

        /// <summary>Empty while it runs and after a kill; else how it ended.</summary>
        public string Ended { get; set; } = "";

        /// <summary>The machine's name: times and skips are only comparable on one host.</summary>
        public string Host { get; set; } = "";
        public int Lanes { get; set; }
        public bool NoSlot { get; set; }

        /// <summary>What was wrong with the checkout while its tests ran. Kept here, so that a resume stays red.</summary>
        public string[] Problems { get; set; } = Array.Empty<string>();
    }

    /// <summary>A test the summary names, with the launch its result came from.</summary>
    public sealed class LinuxTestsRow
    {
        public string Test { get; set; } = "";
        public string Assembly { get; set; } = "";
        public string Detail { get; set; } = "";
        public int? Part { get; set; }
        public string Group { get; set; }
    }

    /// <summary>One skip reason and its tests.</summary>
    public sealed class LinuxTestsSkip
    {
        public string Reason { get; set; } = "";
        public string[] Tests { get; set; } = Array.Empty<string>();
    }

    public sealed class LinuxTestsGroupTime
    {
        public int Part { get; set; }
        public string Group { get; set; } = "";
        public string Assembly { get; set; } = "";
        public double EstimatedSeconds { get; set; }
        public double LimitSeconds { get; set; }
        public double Seconds { get; set; }
        public string Ended { get; set; } = "";
        public int? Exit { get; set; }
        public int Results { get; set; }

        /// <summary>Its classes, or its only method.</summary>
        public string What { get; set; } = "";
    }

    public sealed class LinuxTestsClassTime
    {
        public string Class { get; set; } = "";
        public double Seconds { get; set; }
        public int Cases { get; set; }

        /// <summary>No entry in the class costs: the planner used its default price.</summary>
        public bool DefaultPrice { get; set; }
    }

    /// <summary>One row in the format of nightly-class-costs.json's classes.</summary>
    public sealed class LinuxTestsCostRow
    {
        public int Nodes { get; set; }
        public double Seconds { get; set; }
        public string Basis { get; set; } = "trx";
        public string HostId { get; set; } = "";
        public string Os { get; set; } = "linux";
        public string MeasuredRunId { get; set; } = "";
    }

    /// <summary>What the comparison needs.</summary>
    public sealed class LinuxTestsEvidence
    {
        public string Sha { get; init; } = "";
        public string Only { get; init; } = "";
        public string[] Suites { get; init; } = Array.Empty<string>();
        public string RunFolder { get; init; } = "";
        public string HostId { get; init; } = "";
        public LinuxTestsPart[] Parts { get; init; } = Array.Empty<LinuxTestsPart>();

        /// <summary>Null before the tests were listed.</summary>
        public LinuxTestsList List { get; init; }
        public LinuxGroupResult[] Results { get; init; } = Array.Empty<LinuxGroupResult>();

        /// <summary>NightlyChunkVerdict's skip roster entries.</summary>
        public object[] SkipRoster { get; init; } = Array.Empty<object>();
        public NightlyClassCosts Costs { get; init; }

        /// <summary>Why the run did not get to its end; empty when it did.</summary>
        public string[] NotComplete { get; init; } = Array.Empty<string>();

    }

    /// <summary>The verdict and everything the summary shows. summary.json is this object.</summary>
    public sealed class LinuxTestsSummary
    {
        public const int GreenExit = 0;
        public const int RedExit = 1;
        public const int RefusedExit = 2;
        public const int NotCompleteExit = 3;

        public string Format { get; set; } = "antiphon-linux-tests-v1";

        /// <summary>green, red or not complete.</summary>
        public string Status { get; set; } = "";
        public int ExitCode { get; set; }
        public string Sha { get; set; } = "";
        public string Only { get; set; } = "";
        public string[] Suites { get; set; } = Array.Empty<string>();
        public string RunFolder { get; set; } = "";
        public int Resumed { get; set; }
        public LinuxTestsPart[] Parts { get; set; } = Array.Empty<LinuxTestsPart>();
        public string[] NotComplete { get; set; } = Array.Empty<string>();

        public int Listed { get; set; }
        public int ListedLinuxOnly { get; set; }

        /// <summary>What says that they are Linux-only, with the number of tests.</summary>
        public SortedDictionary<string, int> LinuxOnlyBy { get; set; } = new SortedDictionary<string, int>(StringComparer.Ordinal);
        public int ListedIntegration { get; set; }
        public int ListedCases { get; set; }
        public int Passed { get; set; }

        public string[] Problems { get; set; } = Array.Empty<string>();
        public LinuxTestsRow[] Failed { get; set; } = Array.Empty<LinuxTestsRow>();
        public LinuxTestsRow[] NoResult { get; set; } = Array.Empty<LinuxTestsRow>();
        public LinuxTestsSkip[] UnexplainedSkips { get; set; } = Array.Empty<LinuxTestsSkip>();
        public LinuxTestsSkip[] ExplainedSkips { get; set; } = Array.Empty<LinuxTestsSkip>();
        public LinuxTestsLeftOut[] LeftOut { get; set; } = Array.Empty<LinuxTestsLeftOut>();
        public LinuxTestsGroupTime[] Groups { get; set; } = Array.Empty<LinuxTestsGroupTime>();

        /// <summary>The groups that were planned over the budget or took longer: tests to split or to speed up.</summary>
        public LinuxTestsGroupTime[] Over30Minutes { get; set; } = Array.Empty<LinuxTestsGroupTime>();
        public LinuxTestsClassTime[] SlowestClasses { get; set; } = Array.Empty<LinuxTestsClassTime>();

        /// <summary>The measured classes without an entry, as rows that fit nightly-class-costs.json.</summary>
        public SortedDictionary<string, LinuxTestsCostRow> NewClassCosts { get; set; } = new SortedDictionary<string, LinuxTestsCostRow>(StringComparer.Ordinal);

        /// <summary>Longer than a group should take (30 minutes).</summary>
        internal static bool Over(double seconds) => seconds > LinuxTestsList.Prices.LoneClassBudgetSeconds;

        // NativeWindowsGate appends this to its reason, and PlatformSkipGuardTests refuses any other place that writes it.
        private const string WindowsGate = " [requires:windows]";
        private static bool ByWindowsGate(LinuxTestResult row) => (row.Skip ?? "").TrimEnd().EndsWith(WindowsGate, StringComparison.Ordinal);

        private static bool Skipped(LinuxTestResult row) => row.Outcome == "NotExecuted" || row.Outcome == "Skipped";

        /// <summary>The methods that need no other launch: failed in any launch, or with a result for every case in one launch.</summary>
        public static HashSet<string> Done(LinuxTestsList list, IReadOnlyList<LinuxGroupResult> results)
        {
            var rows = ByTest(results);
            return new HashSet<string>(list.Tests.Where(test => rows.TryGetValue(test.Key(), out var launches)
                && (launches.Any(launch => launch.Rows.Any(row => row.Outcome == "Failed")) || launches.Any(launch => launch.Rows.Length >= test.Cases)))
                .Select(test => test.Key()), StringComparer.Ordinal);
        }

        private sealed record Launch(LinuxGroupResult Group, LinuxTestResult[] Rows);

        private static Dictionary<string, List<Launch>> ByTest(IReadOnlyList<LinuxGroupResult> results)
        {
            var tests = new Dictionary<string, List<Launch>>(StringComparer.Ordinal);
            foreach (var group in results)
                foreach (var method in group.Results.GroupBy(row => LinuxTest.KeyOf(group.Assembly, NightlyClassNames.Bare(row.Class), row.Method), StringComparer.Ordinal))
                {
                    if (!tests.TryGetValue(method.Key, out var launches)) tests[method.Key] = launches = new List<Launch>();
                    launches.Add(new Launch(group, method.ToArray()));
                }
            return tests;
        }

        public static LinuxTestsSummary Compare(LinuxTestsEvidence evidence)
        {
            var listed = evidence.List?.Tests ?? Array.Empty<LinuxTest>();
            var byTest = ByTest(evidence.Results);
            var problems = new List<string>((evidence.List?.Problems ?? Array.Empty<string>()).Concat(evidence.Parts.SelectMany(part => part.Problems)));
            if (evidence.List != null && listed.Length == 0) problems.Add("the list is empty: no test of these suites is Linux-only or Integration");
            var failed = new List<LinuxTestsRow>();
            var noResult = new List<LinuxTestsRow>();
            var explained = new List<(string Reason, string Test)>();
            var unexplained = new List<(string Reason, string Test)>();
            var passed = 0;

            foreach (var test in listed)
            {
                byTest.TryGetValue(test.Key(), out var launches);
                byTest.Remove(test.Key());
                var red = launches?.FirstOrDefault(launch => launch.Rows.Any(row => row.Outcome == "Failed"));
                if (red != null) { failed.Add(Failure(test.Assembly, red, "")); continue; }
                var launchOf = launches?.OrderByDescending(launch => launch.Rows.Length).ThenByDescending(launch => launch.Group.Part).First();
                if (launchOf == null || launchOf.Rows.Length < test.Cases)
                {
                    noResult.Add(new LinuxTestsRow
                    {
                        Test = test.Class + "." + test.Method, Assembly = test.Assembly, Detail = Why(evidence.Results, test, launchOf),
                    });
                    continue;
                }
                var odd = launchOf.Rows.FirstOrDefault(row => row.Outcome != "Passed" && !Skipped(row));
                if (odd != null) { failed.Add(Row(test.Assembly, launchOf, odd, "the host gave no known outcome")); continue; }
                var skips = launchOf.Rows.Where(Skipped).ToArray();
                if (skips.Length == 0) { passed++; continue; }
                var name = test.Class + "." + test.Method;
                var gated = test.LinuxOnly ? skips.FirstOrDefault(ByWindowsGate) : null;
                if (gated != null) { problems.Add(LinuxTestsList.RunsNowhere(test) + ": " + Said(gated)); continue; }
                var unknown = skips.Where(row => !ByWindowsGate(row) && NightlyChunkVerdict.FindSkipEntry(PsValue.Record(("Outcome", row.Outcome),
                    ("Identity", row.Class + "." + row.Method), ("DebugTrace", row.Skip)), "linux", evidence.SkipRoster) == null).ToArray();
                if (unknown.Length > 0) unexplained.AddRange(unknown.Select(row => Reason(row)).Distinct().Select(reason => (reason, name)));
                else explained.AddRange(skips.Select(row => Reason(row)).Distinct().Select(reason => (reason, name)));
            }
            // What ran without being on the list: only a failure matters.
            foreach (var launch in byTest.Values.SelectMany(launches => launches).Where(launch => launch.Rows.Any(row => row.Outcome == "Failed")))
                failed.Add(Failure(launch.Group.Assembly, launch, "not on the list: "));

            foreach (var group in evidence.Results.Where(group => group.Ended == LinuxGroupEnd.Ended))
            {
                var red = group.Results.Any(row => row.Outcome == "Failed");
                // 8: the host ran no test, as when every one is skipped. Skips and missing tests are judged above.
                if (group.Exit != 0 && group.Exit != 8 && !red) problems.Add(Name(group) + " ended with exit code " + group.Exit + " and no failed test: see its " + LinuxTestsFolder.OutputName);
                else if (!group.WholeFile) problems.Add(Name(group) + " ended with exit code " + group.Exit + " and without a whole result file");
            }
            // The tests that a stopped launch left without a result are named above. A host that hangs after its last test has none.
            foreach (var group in evidence.Results.Where(group => group.Ended == LinuxGroupEnd.OutOfTime && group.Unfinished == 0))
                problems.Add(Name(group) + " gave every result and then did not end within " + Minutes(group.Seconds) + " min");

            var summary = new LinuxTestsSummary
            {
                Sha = evidence.Sha, Only = evidence.Only, Suites = evidence.Suites, RunFolder = evidence.RunFolder,
                Parts = evidence.Parts, Resumed = Math.Max(0, evidence.Parts.Length - 1), NotComplete = evidence.NotComplete,
                Listed = listed.Length, ListedLinuxOnly = listed.Count(test => test.LinuxOnly), ListedIntegration = listed.Count(test => test.Integration),
                ListedCases = listed.Sum(test => test.Cases), Passed = passed,
                Problems = problems.ToArray(), Failed = failed.ToArray(), NoResult = noResult.ToArray(),
                UnexplainedSkips = Grouped(unexplained), ExplainedSkips = Grouped(explained),
                LeftOut = evidence.List?.LeftOut ?? Array.Empty<LinuxTestsLeftOut>(),
                LinuxOnlyBy = new SortedDictionary<string, int>(listed.Where(test => test.LinuxOnly).GroupBy(test => test.LinuxOnlyBy)
                    .ToDictionary(tests => tests.Key, tests => tests.Count()), StringComparer.Ordinal),
                Groups = evidence.Results.Select(group => new LinuxTestsGroupTime
                {
                    Part = group.Part, Group = group.Group, Assembly = group.Assembly, EstimatedSeconds = group.EstimatedSeconds, LimitSeconds = group.LimitSeconds,
                    Seconds = group.Seconds, Ended = group.Ended, Exit = group.Exit, Results = group.Results.Length, What = group.What,
                }).ToArray(),
            };
            summary.Over30Minutes = summary.Groups.Where(group => Over(group.EstimatedSeconds) || Over(group.Seconds)).ToArray();
            summary.Times(evidence);
            var reds = problems.Count + failed.Count + noResult.Count + unexplained.Count;
            summary.ExitCode = evidence.List == null || evidence.NotComplete.Length > 0 ? NotCompleteExit : reds > 0 ? RedExit : GreenExit;
            summary.Status = summary.ExitCode == NotCompleteExit ? "not complete" : summary.ExitCode == RedExit ? "red" : "green";
            return summary;
        }

        // Class times come from whole result files only: a stopped host leaves no durations.
        private void Times(LinuxTestsEvidence evidence)
        {
            var classes = evidence.Results.Where(group => group.WholeFile)
                .SelectMany(group => group.Results.Where(row => !Skipped(row)).Select(row => (Class: NightlyClassNames.Bare(row.Class), row.Seconds)))
                .GroupBy(row => row.Class, StringComparer.Ordinal)
                .Select(rows => new LinuxTestsClassTime
                {
                    Class = rows.Key, Seconds = Math.Round(rows.Sum(row => row.Seconds), 1), Cases = rows.Count(),
                    DefaultPrice = evidence.Costs != null && !evidence.Costs.Table.Contains(rows.Key),
                }).OrderByDescending(time => time.Seconds).ThenBy(time => time.Class, StringComparer.Ordinal).ToArray();
            SlowestClasses = classes.Take(20).ToArray();
            foreach (var time in classes.Where(time => time.DefaultPrice && time.Seconds > 0))
                NewClassCosts[time.Class] = new LinuxTestsCostRow
                {
                    Nodes = time.Cases, Seconds = time.Seconds, HostId = evidence.HostId,
                    MeasuredRunId = System.IO.Path.GetFileName(evidence.RunFolder.TrimEnd('/', '\\')),
                };
        }

        private static string Why(IReadOnlyList<LinuxGroupResult> results, LinuxTest test, Launch best)
        {
            var last = results.Where(group => group.Assembly == test.Assembly && group.Classes.Contains(test.Class, StringComparer.Ordinal))
                .OrderByDescending(group => group.Part).FirstOrDefault();
            var where = last == null ? "its group did not start" : Name(last) + " " + (last.Ended == LinuxGroupEnd.Ended ? "ended without it" : last.Ended);
            return (best == null ? "" : best.Rows.Length + " of " + test.Cases + " cases; ") + where;
        }

        private static LinuxTestsRow Failure(string assembly, Launch launch, string prefix)
        {
            var reds = launch.Rows.Where(row => row.Outcome == "Failed").ToArray();
            return Row(assembly, launch, reds[0], prefix + (launch.Rows.Length > 1 ? reds.Length + " of " + launch.Rows.Length + " cases: " : "") + reds[0].Message);
        }

        private static LinuxTestsRow Row(string assembly, Launch launch, LinuxTestResult row, string detail) => new LinuxTestsRow
        {
            Test = NightlyClassNames.Bare(row.Class) + "." + row.Method, Assembly = assembly, Detail = detail, Part = launch.Group.Part, Group = launch.Group.Group,
        };

        private static string Reason(LinuxTestResult row)
        {
            var text = Said(row);
            if (ByWindowsGate(row)) text = "Windows-only marker: " + text;
            return text.Length == 0 ? "no reason given" : text.Replace("\r", "").Replace('\n', ' ');
        }

        // The skip's own text, without what TUnit and the gate add.
        private static string Said(LinuxTestResult row)
        {
            const string prefix = "Skipped: ";
            var text = (row.Skip ?? "").Trim();
            if (text.StartsWith(prefix, StringComparison.Ordinal)) text = text.Substring(prefix.Length);
            return ByWindowsGate(row) ? text.Substring(0, text.Length - WindowsGate.Length) : text;
        }

        private static LinuxTestsSkip[] Grouped(List<(string Reason, string Test)> skips) =>
            skips.GroupBy(skip => skip.Reason, StringComparer.Ordinal).OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new LinuxTestsSkip { Reason = group.Key, Tests = group.Select(skip => skip.Test).ToArray() }).ToArray();

        private static string Name(LinuxGroupResult group) => "group " + group.Group + " (" + group.Assembly + ")";
        private static string Minutes(double seconds) => (seconds / 60).ToString("0.0", CultureInfo.InvariantCulture);

        // A green of a part of the tests must not look like a green of all.
        private string Verdict() => Status.ToUpperInvariant() + (Only.Length + Suites.Length == 0 ? "" : " for") + (Only.Length == 0 ? "" : " --only " + Only)
            + (Suites.Length == 0 ? "" : " --suites " + string.Join(",", Suites));

        /// <summary>One line: the verdict and the counts.</summary>
        public string Line() => "test-linux: " + Verdict() + " (exit " + ExitCode + "): " + Listed + " tests listed, " + Passed + " passed, "
            + Failed.Length + " failed, " + NoResult.Length + " without a result, " + UnexplainedSkips.Sum(skip => skip.Tests.Length) + " unexplained skips, "
            + ExplainedSkips.Sum(skip => skip.Tests.Length) + " explained skips, " + Problems.Length + " other problems";

        /// <summary>summary.md.</summary>
        public string Markdown()
        {
            var text = new StringBuilder();
            void Out(string line = "") => text.Append(line).Append('\n');
            Out("# test-linux: " + Verdict());
            Out();
            Out(Line().Substring("test-linux: ".Length));
            Out();
            Out("- SHA: " + Sha);
            Out("- Scope: " + (Only.Length == 0 ? "Linux-only and Integration" : Only) + (Suites.Length == 0 ? "" : ", only the suites " + string.Join(", ", Suites)));
            Out("- Listed: " + Listed + " tests (" + ListedLinuxOnly + " Linux-only"
                + (LinuxOnlyBy.Count == 0 ? "" : ": " + string.Join(", ", LinuxOnlyBy.Select(pair => pair.Value + " by " + pair.Key))) + "; " + ListedIntegration + " Integration; a test can be both), " + ListedCases + " cases");
            Out("- Run folder: " + RunFolder);
            if (Resumed > 0) Out("- Resumed " + Resumed + (Resumed == 1 ? " time" : " times") + ": a group's name starts with its part, p1 is the first run");
            foreach (var part in Parts)
                Out("- Part " + part.Part + ": on " + part.Host + ", started " + part.StartedUtc + ", " + (part.Ended.Length == 0 ? "no end recorded" : part.Ended + " " + part.EndedUtc)
                    + ", " + part.Lanes + " lanes" + (part.NoSlot ? ", without build slots" : ""));
            var hosts = Parts.Select(part => part.Host).Distinct(StringComparer.Ordinal).ToArray();
            if (hosts.Length > 1) Out("- The parts ran on different hosts: " + string.Join(", ", hosts));
            if (NotComplete.Length > 0)
            {
                Section("Not complete");
                foreach (var reason in NotComplete) Out("- " + reason);
                Out();
                Out("Run the rest with `scripts/antiphon test-linux --resume " + RunFolder + "`.");
            }
            if (Problems.Length > 0) { Section("Problems (" + Problems.Length + ")"); foreach (var problem in Problems) Out("- " + problem); }
            Rows("Failed", Failed);
            Rows("No result", NoResult);
            Skips("Unexplained skips", UnexplainedSkips);
            Skips("Explained skips", ExplainedSkips);
            if (LeftOut.Length > 0)
            {
                Section("Left out");
                foreach (var row in LeftOut) Out("- " + row.Suite + ": " + (row.Tests.HasValue ? row.Tests + " tests: " : "not counted: ") + row.Reason
                    + (row.LinuxOnly.Length == 0 ? "" : ". Linux-only among them: " + string.Join(", ", row.LinuxOnly)));
            }
            if (Over30Minutes.Length > 0)
            {
                Section("Over 30 minutes (" + Over30Minutes.Length + ")");
                Out("Split these or make them faster. One method planned over 30 minutes is stopped only after twice its plan.");
                Out();
                foreach (var group in Over30Minutes)
                    Out("- " + group.Group + " " + group.What + " [" + group.Assembly + "]: planned " + Minutes(group.EstimatedSeconds) + " min, took " + Minutes(group.Seconds)
                        + ", limit " + Minutes(group.LimitSeconds));
            }
            if (Groups.Length > 0)
            {
                Section("Groups");
                Out("| Part | Group | Assembly | Planned min | Took min | Results | Ended |");
                Out("|---|---|---|---|---|---|---|");
                foreach (var group in Groups)
                    Out("| " + group.Part + " | " + group.Group + " | " + group.Assembly + " | " + Minutes(group.EstimatedSeconds) + " | " + Minutes(group.Seconds) + " | "
                        + group.Results + " | " + group.Ended + (group.Exit.HasValue ? ", exit " + group.Exit : "") + " |");
            }
            if (SlowestClasses.Length > 0)
            {
                Section("Slowest classes");
                Out("| Class | Seconds | Cases | Price |");
                Out("|---|---|---|---|");
                foreach (var time in SlowestClasses)
                    Out("| " + time.Class + " | " + time.Seconds.ToString("0.0", CultureInfo.InvariantCulture) + " | " + time.Cases + " | " + (time.DefaultPrice ? "default, no entry" : "class costs") + " |");
            }
            if (NewClassCosts.Count > 0)
            {
                Section("Classes without an entry in the class costs");
                Out(NewClassCosts.Count + " classes were planned at the default price. Their measured rows are `newClassCosts` in summary.json, in the format of `classes` in scripts/lib/nightly-class-costs.json.");
            }
            return text.ToString();

            void Section(string title) { Out(); Out("## " + title); Out(); }
            void Rows(string title, LinuxTestsRow[] rows)
            {
                if (rows.Length == 0) return;
                Section(title + " (" + rows.Length + ")");
                foreach (var row in rows)
                    Out("- " + row.Test + " [" + row.Assembly + (row.Group == null ? "" : ", " + row.Group) + "]" + (row.Detail.Length == 0 ? "" : ": " + row.Detail));
            }
            void Skips(string title, LinuxTestsSkip[] skips)
            {
                if (skips.Length == 0) return;
                Section(title + " (" + skips.Sum(skip => skip.Tests.Length) + ")");
                foreach (var skip in skips)
                {
                    Out("- " + skip.Tests.Length + " x " + skip.Reason);
                    foreach (var test in skip.Tests) Out("  - " + test);
                }
            }
        }
    }
}
