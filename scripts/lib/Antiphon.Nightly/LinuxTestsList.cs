// CARD-2810: what scripts/antiphon test-linux must run, and in which groups. The list is derived, never written by hand:
// the compiled test assemblies of the policy's rc profile say which tests exist, and tests/test-execution-policy.json says
// which of them only Linux can run (its "platform": "windows" exclusion rows; LinuxOnlyCensus keeps those rows in step
// with the markers in the source). The Integration category comes from the compiled tests. The groups are the nightly
// planner's (LaunchPlanner), with its class costs. Plain C#: no PowerShell types. ASCII only.
#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Antiphon.Nightly
{
    /// <summary>One test method the run owes a result, in one compiled test assembly.</summary>
    public sealed class LinuxTest
    {
        public string Suite { get; set; } = "";
        public string Assembly { get; set; } = "";

        /// <summary>The namespace and type name, without constructor arguments.</summary>
        public string Class { get; set; } = "";
        public string Method { get; set; } = "";

        /// <summary>How many compiled cases (data rows) the method has.</summary>
        public int Cases { get; set; }

        /// <summary>Only Linux can run it: a "platform": "windows" row of the policy excludes it from the Windows rc.</summary>
        public bool LinuxOnly { get; set; }
        public bool Integration { get; set; }

        /// <summary>Its identity in the run: assembly, class and method.</summary>
        public string Key() => KeyOf(Assembly, Class, Method);

        internal static string KeyOf(string assembly, string className, string method) => assembly + ":" + className + "." + method;
    }

    /// <summary>Tests that are Linux-only or Integration and still not owed, with the reason. Tests null: not counted.</summary>
    public sealed class LinuxTestsLeftOut
    {
        public string Suite { get; set; } = "";
        public string Reason { get; set; } = "";
        public int? Tests { get; set; }
    }

    /// <summary>A suite's compiled tests: the discovery nodes of NightlyDiagnosticLog.</summary>
    public sealed record LinuxTestsSuite(string Id, string Assembly, object[] Nodes);

    /// <summary>One test host launch: one filter over one assembly.</summary>
    public sealed class LinuxTestGroup
    {
        public string Id { get; set; } = "";
        public string Suite { get; set; } = "";
        public string Assembly { get; set; } = "";
        public string[] Classes { get; set; } = Array.Empty<string>();
        public string ExactFilter { get; set; } = "";
        public string GroupFilter { get; set; } = "";
        public string MethodFilter { get; set; } = "";

        /// <summary>The planner's estimate.</summary>
        public double EstimatedSeconds { get; set; }

        /// <summary>The methods this launch must give a result for.</summary>
        public LinuxTest[] Tests { get; set; } = Array.Empty<LinuxTest>();
    }

    /// <summary>The tests a run owes, what is left out, and what is wrong with the policy.</summary>
    public sealed class LinuxTestsList
    {
        /// <summary>The policy profile the suites and exclusions come from.</summary>
        public const string Profile = "rc";

        /// <summary>The browser tests: they need a page build and a browser, so this run names them and leaves them out.</summary>
        public const string EndToEndSuite = "e2e";

        public const string LinuxOnly = "linux-only";
        public const string Integration = "integration";

        /// <summary>The groups' price: 15 minutes is the target, 30 the most a class may take before it is split by method.</summary>
        public static NightlyLaunchPrices Prices { get; } = new NightlyLaunchPrices(900, 1800);

        public LinuxTest[] Tests { get; init; } = Array.Empty<LinuxTest>();
        public LinuxTestsLeftOut[] LeftOut { get; init; } = Array.Empty<LinuxTestsLeftOut>();

        /// <summary>Policy rows that name no compiled test: the policy or a build is wrong, so the run is red.</summary>
        public string[] Problems { get; init; } = Array.Empty<string>();

        /// <summary>The suites with a test assembly in the profile, in policy order; the named ones when any are named.</summary>
        public static PolicySuite[] Suites(ExecutionPolicy policy, IReadOnlyCollection<string> named)
        {
            var all = NightlyPolicy.ProfileRequiredSuites(policy, Profile).Select(id => policy.Suites[id])
                .Where(suite => !string.IsNullOrWhiteSpace(suite.Assembly)).ToArray();
            if (named == null || named.Count == 0) return all;
            foreach (var name in named)
                if (Same(name, EndToEndSuite) || !all.Any(suite => Same(suite.Id, name)))
                    throw new NightlyUsageException("--suites: " + name + " is not a suite with a test assembly in the policy's " + Profile + " profile, or it is " + EndToEndSuite);
            return all.Where(suite => named.Contains(suite.Id, StringComparer.OrdinalIgnoreCase)).ToArray();
        }

        /// <summary>
        /// The owed tests of the compiled suites. only: linux-only, integration, or empty for both. A test that another row
        /// of the profile excludes (no platform, or linux) is left out and counted under that row's reason.
        /// </summary>
        public static LinuxTestsList Build(ExecutionPolicy policy, IReadOnlyList<LinuxTestsSuite> suites, string only, bool allSuites)
        {
            var profile = NightlyPolicy.Profile(policy, Profile);
            var tests = new List<LinuxTest>();
            var leftOut = new List<LinuxTestsLeftOut>();
            var problems = new List<string>();
            foreach (var suite in suites)
            {
                var linuxRows = profile.Exclusions.Where(row => row.Platform == "windows" && Same(row.Suite, suite.Id))
                    .Select(row => new ExclusionRow { Suite = row.Suite, Class = row.Class, Methods = row.Methods, Reason = row.Reason, Owner = row.Owner }).ToArray();
                var linuxOnly = new ProfileExclusionIndex(linuxRows);
                var excluded = new ProfileExclusionIndex(NightlyPolicy.ProfileExclusions(policy, Profile, suite.Id, "linux"));
                problems.AddRange(Unmatched(suite, linuxRows));

                var owed = new Dictionary<string, LinuxTest>(StringComparer.Ordinal);
                var reasons = new SortedDictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var node in suite.Nodes)
                {
                    var test = new LinuxTest
                    {
                        Suite = suite.Id, Assembly = suite.Assembly, Class = NightlyClassNames.Bare(Text(node, "ClassName")), Method = Text(node, "Method"),
                        LinuxOnly = linuxOnly.Excluded(node),
                        Integration = PsValue.AsArray(PsValue.Prop(node, "Categories")).Any(category => PsValue.Str(category) == "Integration"),
                    };
                    var browser = Same(suite.Id, EndToEndSuite); // Left out whole, so counted whole.
                    if (!browser && !(test.LinuxOnly && only != Integration || test.Integration && only != LinuxOnly)) continue;
                    var reason = browser ? "browser tests are not part of this command"
                        : excluded.Excluded(node) ? PsValue.Str(PsValue.Prop(excluded.EntryOf(node).Rows[0], "Reason")) : null;
                    if (reason != null)
                    {
                        if (!reasons.TryGetValue(reason, out var methods)) reasons[reason] = methods = new HashSet<string>(StringComparer.Ordinal);
                        methods.Add(test.Key());
                        continue;
                    }
                    if (!owed.TryGetValue(test.Key(), out var known)) owed[test.Key()] = known = test;
                    known.Cases++;
                }
                tests.AddRange(owed.Values);
                leftOut.AddRange(reasons.Select(pair => new LinuxTestsLeftOut { Suite = suite.Id, Reason = pair.Key, Tests = pair.Value.Count }));
            }
            if (allSuites)
            {
                var known = new HashSet<string>(suites.Select(suite => suite.Id), StringComparer.OrdinalIgnoreCase);
                var rows = profile.Exclusions.Where(row => row.Platform == "windows" && !known.Contains(row.Suite)).ToLookup(row => row.Suite, StringComparer.OrdinalIgnoreCase);
                foreach (var suite in policy.Suites.Values.Where(suite => !string.IsNullOrWhiteSpace(suite.Assembly) && !known.Contains(suite.Id)))
                    leftOut.Add(new LinuxTestsLeftOut
                    {
                        Suite = suite.Id,
                        Reason = "not in the policy's " + Profile + " profile" + (rows.Contains(suite.Id) ? "; the policy names Linux-only tests there: "
                            + string.Join(", ", rows[suite.Id].SelectMany(row => row.Methods.Length == 0 ? new[] { row.Class } : row.Methods.Select(method => row.Class + "." + method))) : ""),
                    });
                foreach (var id in rows.Select(suite => suite.Key).Where(id => !policy.Suites.TryGetValue(id, out var suite) || string.IsNullOrWhiteSpace(suite.Assembly)))
                    problems.Add("policy rows of suite " + id + ": it has no test assembly");
            }
            return new LinuxTestsList
            {
                Tests = tests.OrderBy(test => test.Key(), StringComparer.Ordinal).ToArray(),
                LeftOut = leftOut.ToArray(),
                Problems = problems.ToArray(),
            };
        }

        /// <summary>The list's identity: a resumed run must owe exactly the same tests.</summary>
        public string Digest() => TestPhaseRecords.Sha256Text(string.Join("\n", Tests.Select(test =>
            test.Key() + "|" + test.Cases.ToString(CultureInfo.InvariantCulture) + "|" + test.LinuxOnly + "|" + test.Integration)));

        /// <summary>
        /// The launches for the owed tests that are not done, longest first. A class whose compiled methods are all wanted is
        /// launched whole, else by method; the planner packs them by the class costs.
        /// </summary>
        public LinuxTestGroup[] Groups(IReadOnlyList<LinuxTestsSuite> suites, IReadOnlySet<string> done, NightlyClassCosts costs, string idPrefix)
        {
            var groups = new List<LinuxTestGroup>();
            foreach (var suite in suites)
            {
                var wanted = Tests.Where(test => test.Suite == suite.Id && !done.Contains(test.Key())).ToDictionary(test => test.Key(), StringComparer.Ordinal);
                if (wanted.Count == 0) continue;
                var classes = new HashSet<string>(wanted.Values.Select(test => test.Class), StringComparer.Ordinal);
                var nodes = suite.Nodes.Where(node => classes.Contains(NightlyClassNames.Bare(Text(node, "ClassName")))).ToArray();
                var unwanted = nodes.Where(node => !wanted.ContainsKey(KeyOf(suite, node))).GroupBy(node => Text(node, "ClassName"), StringComparer.Ordinal)
                    .Select(group => new ExclusionRow
                    {
                        Suite = suite.Id, Class = group.Key, Methods = group.Select(node => Text(node, "Method")).Distinct(StringComparer.Ordinal).ToArray(),
                        Reason = "not owed", Owner = "test-linux",
                    }).ToArray();
                var chunk = PsValue.Record(("id", "all"), ("classes", new object[0]));
                var leaves = LaunchPlanner.ProfileExecutionChunks(nodes, new[] { chunk }, unwanted);
                foreach (var launch in NightlyTestsPlan.ProfileLaunchGroups(leaves, suite.Nodes, null, costs, Prices))
                {
                    var launched = Launched(suite, launch, wanted);
                    groups.Add(new LinuxTestGroup
                    {
                        Suite = suite.Id, Assembly = suite.Assembly,
                        Classes = launched.Select(test => test.Class).Distinct(StringComparer.Ordinal).ToArray(),
                        ExactFilter = Text(launch, "exactFilter"), GroupFilter = Text(launch, "groupFilter"), MethodFilter = Text(launch, "methodFilter"),
                        EstimatedSeconds = Convert.ToDouble(PsValue.Unwrap(PsValue.Prop(launch, "seconds")), CultureInfo.InvariantCulture),
                        Tests = launched,
                    });
                }
                var planned = new HashSet<string>(groups.Where(group => group.Suite == suite.Id).SelectMany(group => group.Tests).Select(test => test.Key()), StringComparer.Ordinal);
                var lost = wanted.Keys.FirstOrDefault(key => !planned.Contains(key));
                if (lost != null) throw new NightlyRefusal("the planner put " + lost + " in no group");
            }
            var ordered = groups.OrderByDescending(group => group.EstimatedSeconds).ThenBy(group => group.Assembly, StringComparer.Ordinal).ToArray();
            for (var i = 0; i < ordered.Length; i++) ordered[i].Id = idPrefix + (i + 1).ToString("000", CultureInfo.InvariantCulture);
            return ordered;
        }

        // The owed methods a launch selects: its one exact method, its method operands' nodes, or all of its classes.
        private static LinuxTest[] Launched(LinuxTestsSuite suite, object launch, Dictionary<string, LinuxTest> wanted)
        {
            if (Text(launch, "exactFilter").Length > 0 || Text(launch, "methodFilter").Length > 0)
                return PsValue.AsArray(PsValue.Prop(launch, "nodes")).Select(node => KeyOf(suite, node)).Distinct(StringComparer.Ordinal).Select(key => wanted[key]).ToArray();
            var classes = new HashSet<string>(PsValue.AsArray(PsValue.Prop(launch, "classes")).Select(PsValue.Str), StringComparer.Ordinal);
            return wanted.Values.Where(test => classes.Contains(test.Class)).ToArray();
        }

        // Each class or class and method a "platform": "windows" row names must exist in the compiled suite.
        private static IEnumerable<string> Unmatched(LinuxTestsSuite suite, ExclusionRow[] rows)
        {
            foreach (var row in rows)
            {
                var index = new ProfileExclusionIndex(new[] { new ExclusionRow { Suite = row.Suite, Class = row.Class } });
                var methods = new HashSet<string>(suite.Nodes.Where(index.Excluded).Select(node => Text(node, "Method")), StringComparer.OrdinalIgnoreCase);
                if (methods.Count == 0) yield return "policy row " + suite.Id + "/" + row.Class + " names no compiled test class";
                else foreach (var method in row.Methods.Where(method => !methods.Contains(method)))
                    yield return "policy row " + suite.Id + "/" + row.Class + "." + method + " names no compiled test";
            }
        }

        private static string KeyOf(LinuxTestsSuite suite, object node) =>
            LinuxTest.KeyOf(suite.Assembly, NightlyClassNames.Bare(Text(node, "ClassName")), Text(node, "Method"));

        private static string Text(object record, string name) => PsValue.Str(PsValue.Prop(record, name));
        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
