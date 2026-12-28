// CARD-2810: the class times that test-linux measures, and the prices it plans with. The Windows nightly and rc plan with
// scripts/lib/nightly-class-costs.json (platform windows). Linux times go to a file of their own,
// scripts/lib/linux-class-costs.json: the same format, platform linux, read by test-linux only, so they cannot change a
// Windows plan. A class without a Linux row keeps the Windows price here. A run writes its times to class-costs.json in
// its run folder and never into the checkout; test-linux --take-costs merges them. Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Antiphon.Nightly
{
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

    /// <summary>A class-cost file of Linux times.</summary>
    public sealed class LinuxTestsCosts
    {
        /// <summary>The run folder's file.</summary>
        public const string RunFileName = "class-costs.json";

        public string Format { get; set; } = NightlyTestsPlan.ClassCostFormat;
        public string Platform { get; set; } = "";
        public string Source { get; set; } = "";
        public string Refresh { get; set; } = "";
        public SortedDictionary<string, LinuxTestsCostRow> Classes { get; set; } = new SortedDictionary<string, LinuxTestsCostRow>(StringComparer.Ordinal);

        /// <summary>The checkout's Linux prices; the file exists only after a take-over.</summary>
        public static string PathIn(string checkout) => Path.Combine(checkout, "scripts", "lib", "linux-class-costs.json");

        /// <summary>The planner's prices on Linux: the Linux rows, and the Windows row of a class that has none.</summary>
        public static NightlyClassCosts Prices(string checkout)
        {
            var path = Path.Combine(checkout, "scripts", "lib", "nightly-class-costs.json");
            var table = NightlyTestsPlan.ClassCostTable(path);
            foreach (DictionaryEntry row in NightlyTestsPlan.ClassCostTable(PathIn(checkout))) table[row.Key] = row.Value;
            return new NightlyClassCosts(path, table);
        }

        /// <summary>One class's measured time in a run. Whole: every owed test passed and has a time; a price from less would be too low.</summary>
        public sealed record Measured(string Class, int Cases, double Seconds, bool Whole, int Part);

        /// <summary>
        /// The owed tests' own times by class, each test from the last launch in which it passed: a failure can be quick.
        /// Skipped cases have no time and do not count.
        /// </summary>
        public static Measured[] Measure(IEnumerable<LinuxTest> tests, IReadOnlyList<LinuxGroupResult> results)
        {
            var launches = LinuxTestsSummary.ByTest(results);
            return tests.Select(test => (Test: test, Launch: launches.TryGetValue(test.Key(), out var all) ? Best(test, all) : null))
                .GroupBy(pair => pair.Test.Class, StringComparer.Ordinal).Select(pairs =>
                {
                    var known = pairs.Where(pair => pair.Launch != null).ToArray();
                    var rows = known.SelectMany(pair => pair.Launch.Rows).Where(row => !LinuxTestsSummary.Skipped(row)).ToArray();
                    return new Measured(pairs.Key, rows.Length, Math.Round(rows.Sum(row => row.Seconds), 1), known.Length == pairs.Count(),
                        known.Length == 0 ? 0 : known.Max(pair => pair.Launch.Group.Part));
                }).Where(time => time.Cases > 0 || !time.Whole).ToArray();

            static LinuxTestsSummary.Launch Best(LinuxTest test, List<LinuxTestsSummary.Launch> all) =>
                all.Where(launch => launch.Rows.Length >= test.Cases && launch.Rows.All(row => LinuxTestsSummary.Skipped(row) || row.Outcome == "Passed")
                        && (launch.Group.WholeFile || launch.Rows.All(row => row.Seconds > 0)))
                    .OrderByDescending(launch => launch.Group.Part).ThenByDescending(launch => launch.Group.SecondTry).FirstOrDefault();
        }

        /// <summary>The whole classes of a run folder as a class-cost file; no classes when nothing ran.</summary>
        public static LinuxTestsCosts Of(string runFolder)
        {
            var run = LinuxTestsFolder.Read<LinuxTestsRunFile>(Path.Combine(runFolder, "run.json"));
            if (run == null) throw new NightlyRefusal(runFolder + " is no run folder (it has no run.json)");
            var name = Path.GetFileName(runFolder.TrimEnd('/', '\\'));
            var hosts = LinuxTestsFolder.Parts(runFolder).ToDictionary(part => part, part =>
                LinuxTestsFolder.Read<LinuxTestsPart>(Path.Combine(LinuxTestsFolder.Part(runFolder, part), "part.json"))?.Host ?? "");
            var costs = New("test-linux run " + name + " of " + run.Sha);
            foreach (var time in Measure(LinuxTestsFolder.Read<LinuxTest[]>(Path.Combine(runFolder, "list.json")) ?? Array.Empty<LinuxTest>(), LinuxTestsFolder.Results(runFolder)))
                if (time.Whole)
                    costs.Classes[time.Class] = new LinuxTestsCostRow { Nodes = time.Cases, Seconds = Math.Max(0.1, time.Seconds), HostId = hosts[time.Part], MeasuredRunId = name };
            return costs;
        }

        /// <summary>Merges the times of a run (its folder, or its class-costs.json) into the checkout's Linux prices. The exit code.</summary>
        public static int Take(string from, string checkout, TextWriter output)
        {
            var measured = Directory.Exists(from) ? Of(from) : Checked(from) ?? throw new NightlyRefusal("there is no " + from);
            if (measured.Classes.Count == 0) throw new NightlyRefusal(from + " has no measured class");
            var path = PathIn(checkout);
            var prices = Checked(path) ?? New("");
            // A run's name starts with its time.
            var newer = measured.Classes.Where(row => prices.Classes.TryGetValue(row.Key, out var known) && string.CompareOrdinal(known.MeasuredRunId, row.Value.MeasuredRunId) > 0)
                .Select(row => row.Key).ToArray();
            if (newer.Length > 0)
                throw new NightlyRefusal(path + " has newer times for " + newer.Length + " of these classes, " + newer[0] + " among them. To use both runs, delete the file and take the older run over first");
            var added = measured.Classes.Keys.Count(name => !prices.Classes.ContainsKey(name));
            foreach (var row in measured.Classes) prices.Classes[row.Key] = row.Value;
            prices.Source = measured.Source;
            LinuxTestsFolder.Write(path, prices);
            output.WriteLine(LinuxTestsOptions.Name + ": took " + measured.Classes.Count + " classes over, " + added + " of them new -> " + path);
            return 0;
        }

        private static LinuxTestsCosts New(string source) => new LinuxTestsCosts
        {
            Platform = "linux", Source = source, Refresh = "scripts/antiphon " + LinuxTestsOptions.Name + " --take-costs <run folder or its " + RunFileName + ">",
        };

        // Null without a file. The planner's reader checks the format and the rows.
        private static LinuxTestsCosts Checked(string path)
        {
            if (!File.Exists(path)) return null;
            NightlyTestsPlan.ClassCostTable(path);
            var costs = LinuxTestsFolder.Read<LinuxTestsCosts>(path);
            return costs.Platform == "linux" ? costs : throw new NightlyRefusal(path + " has times of platform " + costs.Platform + ", not linux");
        }
    }
}
