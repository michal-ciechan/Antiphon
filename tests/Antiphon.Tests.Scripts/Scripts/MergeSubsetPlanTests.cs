using System.Reflection;
using Microsoft.Testing.Platform.Extensions.Messages;
using Microsoft.Testing.Platform.Requests;
using System.Text.Json;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2830. Merge-subset rows take class-cost seconds divided by the lanes the class really
/// gets. A row over 30 minutes splits by whole methods from the start. A Windows plan omits
/// Linux-only companion rows.
/// </summary>
[Category("Unit")]
public sealed class MergeSubsetPlanTests
{
    // One solution census for all the shipped policy and pricing assertions. Exercise
    // every path-based hand row without replaying a release's Git history.
    private static readonly Lazy<MergeSubsetCatalog> Solution = new(() =>
    {
        var root = RepoRoot();
        using var table = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "tests", "impacted-classes.json")));
        var paths = table.RootElement.GetProperty("kinds").EnumerateArray()
            .Where(kind => kind.TryGetProperty("globs", out _))
            .Select(kind => kind.GetProperty("globs")[0].GetString()!.Replace("**", "Example").Replace("*", "Example"));
        var options = ImpactedClassesOptions.Parse(["--merge-subset", "--path", string.Join(',', paths)], root, root);
        using var error = new StringWriter();
        var code = MergeSubsetCatalog.Select(options, NightlyHost.Production(TextWriter.Null, error), null, out var catalog);
        code.ShouldBe(0, error.ToString());
        return catalog;
    });

    [Test]
    public void C2881_plan_preserves_each_compiling_project_and_partial_method_prefix()
    {
        var catalog = Solution.Value;
        foreach (var platform in new[] { "linux", "windows" })
        {
            var plan = catalog.Plan(platform);
            var gate = plan.Rows.SingleOrDefault(r => r.Id == "CP-merge-subset-ReleaseGatePlatformTests");
            gate.ShouldNotBeNull(platform);
            gate.Project.ShouldBe("tests/Antiphon.Tests.Scripts");
            gate.Min.ShouldBe(3, "the second prefix matches two methods in a sibling partial");
            var main = plan.Rows.Where(r => r.Project == "tests/Antiphon.Tests").ToArray();
            const string limiterCase = "/Antiphon.Tests/Antiphon.Tests/ProcessSpawnLimitTests/Process_spawning_classes_carry_the_limiter";
#pragma warning disable TPEXP // Interpret the generated filter with the real MTP matcher.
            var properties = new PropertyBag();
            main.ShouldContain(r => ParseFilter(r.Filter).MatchesFilter(limiterCase, properties),
                $"{platform} plan must select {limiterCase}");
#pragma warning restore TPEXP
            plan.Rows.Where(r => r.Project == "tests/Antiphon.Server.RunnerSettlement.Tests").ShouldContain(r => r.Filter.Contains("Forced_retire_requires_the_operator_token")
                || r.Filter.Contains("(PhoneHomeRollingRunnerTests*)"));
            main.ShouldContain(r => r.Filter.Contains("DedicatedConfigOwnsTrustAndEvidence")
                || r.Filter.Contains("(LiveLaneIsolationTests*)"));
        }
    }

    [Test]
    [Arguments("linux")]
    [Arguments("windows")]
    public void C2881_solution_filters_select_the_same_cases_after_pricing(string platform)
    {
        var catalog = Solution.Value;
        var windows = platform == "windows";
        var selected = windows ? catalog.Windows : catalog.Portable;
        var plan = catalog.Plan(platform);
        var emitted = new List<string>();
        var inventory = catalog.Classes.ToLookup(pair => pair.Key.Project, pair => pair.Value);
        foreach (var request in selected)
        {
            var parts = plan.Rows.Where(r => r.Project == request.Project &&
                (r.Id == request.Id || r.Id.StartsWith(request.Id + "-", StringComparison.Ordinal)
                    && int.TryParse(r.Id[(request.Id.Length + 1)..], out _))).ToArray();
            emitted.AddRange(parts.Select(p => p.Id));

            var companion = request.Id.StartsWith("CP-cut-companion-", StringComparison.Ordinal);
            var cases = inventory[request.Project].SelectMany(type => type.Methods.Select(method =>
                (Path: $"/Assembly/Namespace/{type.Name}/{method.Name}", method.Cases,
                    Excluded: !companion && (type.Explicit || method.Explicit)
                        || (windows ? type.LinuxOnly || method.LinuxOnly : type.WindowsOnly || method.WindowsOnly)))).ToArray();
#pragma warning disable TPEXP // Same MTP matcher used by MergeHighRadiusSubsetTests.
            var bag = new PropertyBag();
            if (request.Id.StartsWith("CP-invariants-", StringComparison.Ordinal))
            {
                if (!windows) parts.Single().Filter.ShouldBe(request.Filter);
                if (windows && request.Id == "CP-invariants-tests")
                {
                    bool Matches(string method) => parts.Any(part => ParseFilter(part.Filter).MatchesFilter(
                        "/Antiphon.Tests/Antiphon.Tests.Invariants/ScriptModelSpawnLaneTests/" + method, bag));
                    Matches("Script_model_families_use_the_wide_lane").ShouldBeTrue();
                    Matches("Probe_A_overlaps_probe_B").ShouldBeFalse();
                    Matches("Probe_B_overlaps_probe_A").ShouldBeFalse();
                }
                if (request.Filter == NightlyTestsPlan.RepositoryInvariantFilter)
                {
                    parts.Single().Filter.ShouldBe(request.Filter);
                    continue;
                }
            }
            var selector = ParseFilter(request.Filter);
            var expected = cases.Where(c => selector.MatchesFilter(c.Path, bag)).ToArray();
            expected.ShouldNotBeEmpty(request.Id);
            var actual = parts.SelectMany(part =>
            {
                var filter = ParseFilter(part.Filter);
                var found = cases.Where(c => filter.MatchesFilter(c.Path, bag)).ToArray();
                found.Sum(c => c.Cases).ShouldBe(part.Min, part.Id);
                return found;
            }).ToArray();
#pragma warning restore TPEXP
            actual.OrderBy(c => c.Path).ShouldBe(expected.Where(c => !c.Excluded).OrderBy(c => c.Path), request.Id);
        }
        emitted.ShouldBe(plan.Rows.Select(r => r.Id));
    }

    [Test]
    public void C2881_explicit_live_lane_method_is_absent_from_filters_and_minimums()
    {
        const string explicitMethod = "StartupArgvMatchesProductionApplyOff";
        const string project = "tests/Antiphon.Tests";
        var request = ClassRow("CP-live-isolation", project, "LiveLaneIsolationTests");
        foreach (var platform in new[] { "linux", "windows" })
        {
            var plan = MergeSubsetPlan.Plan([request], Solution.Value.Classes, platform);
            plan.Rows.Sum(row => row.Min).ShouldBe(10, platform);
#pragma warning disable TPEXP // Interpret the generated filter with the real MTP matcher.
            foreach (var row in plan.Rows)
            {
                var filter = ParseFilter(row.Filter);
                filter.MatchesFilter($"/Antiphon.Tests/Antiphon.Tests.Scripts/LiveLaneIsolationTests/{explicitMethod}",
                    new PropertyBag()).ShouldBeFalse(row.Filter);
            }
#pragma warning restore TPEXP
        }
    }

    [Test]
    public void C2881_split_methods_with_a_shared_prefix_select_each_method_once()
    {
        var row = ClassRow("CP-split", "tests/Antiphon.Tests", "SlowTests");
        var classes = Classes(("SlowTests", Priced(3600, 2, 1, [Method("Same", 1), Method("SameAgain", 1)])));
        var plan = MergeSubsetPlan.Plan([row], classes, "linux");
        plan.Rows.Select(part => part.Filter).ShouldBe(["/*/*/SlowTests/Same", "/*/*/SlowTests/(SameAgain*)"]);
        plan.Rows.Select(part => part.Min).ShouldBe([1, 1]);
    }

    [Test]
    public void C2881_unknown_selected_method_refuses_with_the_project_and_difference()
    {
        var row = Companion("Gone", "SelectedTests");
        var classes = Classes(("SelectedTests", Priced(1, 1, 1, [Method("Present", 1)])));
        var error = Should.Throw<NightlyRefusal>(() => MergeSubsetPlan.Plan([row], classes, "linux"));
        error.Message.ShouldContain(row.Project);
        error.Message.ShouldContain("SelectedTests");
        error.Message.ShouldContain("Gone");
    }

    [Test]
    public void fixed_fill_keeps_every_row_at_eight_minutes()
    {
        var plan = MergeSubsetPlan.Fixed(CompanionRows());
        plan.Rows.Count.ShouldBe(4);
        plan.Rows.ShouldAllBe(row => row.EstimatedMinutes == 8 && row.TimeoutMinutes == 24 && row.Min == 1);
        plan.Longest.ShouldBe(8);
        plan.Sum.ShouldBe(32);
    }

    [Test]
    public void windows_land_delivery_row_splits_by_whole_methods_from_the_start()
    {
        var methods = new[]
        {
            Method("First", 20),
            Method("Second", 20),
            Method("Third", 13),
        };
        var plan = MergeSubsetPlan.Plan(new[] { ClassRow("CP-merge-windows-e2e", "tests/Antiphon.E2E", "AgentTaskLandDeliveryE2ETests") },
            Classes(("AgentTaskLandDeliveryE2ETests", Priced(3229, 53, 1, methods))), "windows");

        plan.Rows.Count.ShouldBe(3);
        plan.Rows.Select(row => row.Id).ShouldBe(new[]
        {
            "CP-merge-windows-e2e-1", "CP-merge-windows-e2e-2", "CP-merge-windows-e2e-3",
        });
        plan.Rows.Select(row => row.Filter).ShouldBe(new[]
        {
            "/*/*/AgentTaskLandDeliveryE2ETests/(First*)",
            "/*/*/AgentTaskLandDeliveryE2ETests/(Second*)",
            "/*/*/AgentTaskLandDeliveryE2ETests/(Third*)",
        });
        plan.Rows.Select(row => row.Min).ShouldBe(new[] { 20, 20, 13 });
        plan.Rows.Select(row => row.EstimatedMinutes).ShouldBe(new[]
        {
            Minutes(3229.0 / 53 * 20, 20, 1),
            Minutes(3229.0 / 53 * 20, 20, 1),
            Minutes(3229.0 / 53 * 13, 13, 1),
        });
        plan.Rows.ShouldAllBe(row => row.EstimatedMinutes <= 30 && row.TimeoutMinutes == MergeSubsetPlan.TimeoutFor(row.EstimatedMinutes));
        plan.Sum.ShouldBe(plan.Rows.Sum(row => row.EstimatedMinutes));
    }

    [Test]
    public void a_following_method_stays_in_the_part_until_the_part_would_pass_thirty_minutes()
    {
        var methods = new[] { Method("First", 20), Method("Tiny", 1) };
        var plan = MergeSubsetPlan.Plan(new[] { ClassRow("CP-merge-windows-e2e", "tests/Antiphon.E2E", "AgentTaskLandDeliveryE2ETests") },
            Classes(("AgentTaskLandDeliveryE2ETests", Priced(3229, 53, 1, methods))), "windows");

        plan.Rows.Count.ShouldBe(1);
        plan.Rows[0].Id.ShouldBe("CP-merge-windows-e2e");
        plan.Rows[0].Filter.ShouldBe("/*/*/(AgentTaskLandDeliveryE2ETests*)/*");
        plan.Rows[0].Min.ShouldBe(21);
        plan.Rows[0].EstimatedMinutes.ShouldBe(Minutes(3229.0 / 53 * 21, 21, 1));
        plan.Rows[0].TimeoutMinutes.ShouldBe(MergeSubsetPlan.TimeoutFor(plan.Rows[0].EstimatedMinutes));
    }

    [Test]
    public void one_method_over_thirty_minutes_stays_one_part_with_twice_the_estimate()
    {
        var plan = MergeSubsetPlan.Plan(new[] { ClassRow("CP-merge-subset-slow", "tests/Antiphon.Tests", "SlowTests") },
            Classes(("SlowTests", Priced(4000, 1, 1, new[] { Method("Only", 1) }))), "linux");

        plan.Rows.Count.ShouldBe(1);
        plan.Rows[0].Id.ShouldBe("CP-merge-subset-slow");
        plan.Rows[0].Filter.ShouldBe("/*/*/(SlowTests*)/*");
        plan.Rows[0].Min.ShouldBe(1);
        plan.Rows[0].EstimatedMinutes.ShouldBe(Minutes(4000, 1, 1));
        plan.Rows[0].EstimatedMinutes.ShouldBeGreaterThan(30);
        plan.Rows[0].TimeoutMinutes.ShouldBe(MergeSubsetPlan.TimeoutFor(plan.Rows[0].EstimatedMinutes));
    }

    [Test]
    public void parallel_class_wall_is_the_cost_divided_by_its_lanes()
    {
        var plan = MergeSubsetPlan.Plan(new[] { ClassRow("CP-merge-subset-tests", "tests/Antiphon.Tests", "ParallelTests") },
            Classes(("ParallelTests", Priced(3600, 10, 10, new[] { Method("Batch", 10) }))), "linux");

        plan.Rows.Count.ShouldBe(1);
        plan.Rows[0].EstimatedMinutes.ShouldBe(6);
        plan.Rows[0].TimeoutMinutes.ShouldBe(15);
        plan.Rows[0].Min.ShouldBe(10);
        plan.Rows[0].Id.ShouldBe("CP-merge-subset-tests");
    }

    [Test]
    public void a_row_under_thirty_minutes_sums_class_walls_once()
    {
        var plan = MergeSubsetPlan.Plan(new[]
        {
            new MergeSubsetPlan.RequestRow
            {
                Id = "CP-merge-subset-pair",
                Project = "tests/Antiphon.Tests",
                Filter = "/*/*/(LeftTests*)|(RightTests*)/*",
            },
        }, Classes(
            ("LeftTests", Priced(90, 1, 1, new[] { Method("L", 1) })),
            ("RightTests", Priced(90, 1, 1, new[] { Method("R", 1) }))), "linux");

        plan.Rows.Count.ShouldBe(1);
        plan.Rows[0].Filter.ShouldBe("/*/*/(LeftTests*)|(RightTests*)/*");
        plan.Rows[0].Min.ShouldBe(2);
        plan.Rows[0].EstimatedMinutes.ShouldBe(3);
        plan.Rows[0].TimeoutMinutes.ShouldBe(MergeSubsetPlan.TimeoutFor(plan.Rows[0].EstimatedMinutes));
    }

    [Test]
    public void a_row_over_thirty_minutes_splits_each_class_without_dropping_a_case()
    {
        var plan = MergeSubsetPlan.Plan(new[]
        {
            new MergeSubsetPlan.RequestRow
            {
                Id = "CP-merge-subset-pair",
                Project = "tests/Antiphon.Tests",
                Filter = "/*/*/(LeftTests*)|(RightTests*)/*",
            },
        }, Classes(
            ("LeftTests", Priced(2000, 1, 1, new[] { Method("L", 1) })),
            ("RightTests", Priced(100, 1, 1, new[] { Method("R", 1) }))), "windows");

        plan.Rows.Count.ShouldBe(2);
        plan.Rows.Select(row => row.Id).ShouldBe(new[] { "CP-merge-subset-pair-1", "CP-merge-subset-pair-2" });
        plan.Rows.Select(row => row.Filter).ShouldBe(new[] { "/*/*/LeftTests/(L*)", "/*/*/RightTests/(R*)" });
        plan.Rows.Select(row => row.Min).ShouldBe(new[] { 1, 1 });
        plan.Rows[0].EstimatedMinutes.ShouldBe(Minutes(2000, 1, 1));
        plan.Rows[1].EstimatedMinutes.ShouldBe(Minutes(100, 1, 1));
        plan.Rows.ShouldAllBe(row => row.TimeoutMinutes == MergeSubsetPlan.TimeoutFor(row.EstimatedMinutes));
    }

    [Test]
    public void a_class_without_a_cost_is_named_and_not_split()
    {
        var plan = MergeSubsetPlan.Plan(new[] { ClassRow("CP-merge-subset-tests", "tests/Antiphon.Tests", "UnpricedTests") },
            Classes(("UnpricedTests", Priced(null, 0, 32, new[] { Method("One", 2), Method("Two", 2) }))), "linux");

        plan.Rows.Count.ShouldBe(1);
        plan.Rows[0].Id.ShouldBe("CP-merge-subset-tests");
        plan.Rows[0].Filter.ShouldBe("/*/*/(UnpricedTests*)/*");
        plan.Rows[0].EstimatedMinutes.ShouldBe(1);
        plan.Rows[0].TimeoutMinutes.ShouldBe(15);
        plan.Rows[0].Min.ShouldBe(4);
        plan.Rows[0].Covers.ShouldContain("No class cost: UnpricedTests");
        plan.Unpriced.ShouldBe(new[] { "UnpricedTests" });
    }

    [Test]
    public void an_unparsed_filter_keeps_its_old_minutes_and_is_named()
    {
        var rows = new[]
        {
            new MergeSubsetPlan.RequestRow { Id = "CP-invariants-tests", Project = "tests/Antiphon.Tests", Filter = "/*/*.Invariants/*/*" },
            new MergeSubsetPlan.RequestRow { Id = "CP-invariants-e2e", Project = "tests/Antiphon.E2E", Filter = "/*/*.Invariants/*/*" },
            new MergeSubsetPlan.RequestRow { Id = "CP-merge-subset-mystery", Project = "tests/Antiphon.Tests", Filter = "/*/*/*/*[Category=Unit]" },
        };
        var plan = MergeSubsetPlan.Plan(rows, new Dictionary<(string, string), MergeSubsetPlan.ClassInfo>(), "windows");

        plan.Rows.Select(row => row.EstimatedMinutes).ShouldBe(new[] { 10, 2, 8 });
        plan.Rows.ShouldAllBe(row => row.TimeoutMinutes == MergeSubsetPlan.TimeoutFor(row.EstimatedMinutes) && row.Filter == rows.Single(item => item.Id == row.Id).Filter);
        plan.Rows.ShouldAllBe(row => row.Covers.Contains("No class cost: " + row.Id, StringComparison.Ordinal));
        plan.Unpriced.ShouldBe(new[] { "CP-invariants-tests", "CP-invariants-e2e", "CP-merge-subset-mystery" });
    }

    [Test]
    public void windows_plan_omits_linux_only_companions_and_linux_plan_keeps_them()
    {
        var classes = Classes(
            ("C2368CheckpointSlotLayoutTests", new MergeSubsetPlan.ClassInfo { Name = "C2368CheckpointSlotLayoutTests", LinuxOnly = true, Lanes = 1 }),
            ("HealthEndpointTests", new MergeSubsetPlan.ClassInfo { Name = "HealthEndpointTests", Lanes = 32 }));
        var windows = MergeSubsetPlan.Plan(CompanionRows(), classes, "windows");
        var linux = MergeSubsetPlan.Plan(CompanionRows(), classes, "linux");

        windows.Rows.Count.ShouldBe(1);
        windows.Rows[0].Id.ShouldBe("CP-cut-companion-C495_VersionAdvertisesLandV2");
        windows.Rows[0].Filter.ShouldBe("/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2");
        windows.Rows.ShouldAllBe(row => !row.Filter.Contains("C2368", StringComparison.Ordinal));
        linux.Rows.Count.ShouldBe(4);
        linux.Rows.Select(row => row.Filter).ShouldBe(CompanionRows().Select(row => row.Filter));
    }

    [Test]
    public void shipped_policy_keeps_the_linux_companions()
    {
        var rows = CompanionRows();
        var classes = Solution.Value.Classes;
        var linux = MergeSubsetPlan.Plan(rows, classes, "linux");
        var windows = MergeSubsetPlan.Plan(rows, classes, "windows");

        linux.Rows.Select(row => row.Id).ShouldBe(rows.Select(row => row.Id));
        linux.Rows.Select(row => row.Min).ShouldBe([1, 1, 1, 1]);
        windows.Rows.Select(row => row.Id).ShouldBe(new[] { "CP-cut-companion-C495_VersionAdvertisesLandV2" });
    }

    [Test]
    public void windows_plan_strips_a_linux_only_class_from_a_mixed_row()
    {
        var plan = MergeSubsetPlan.Plan(new[]
        {
            new MergeSubsetPlan.RequestRow
            {
                Id = "CP-merge-subset-tests",
                Project = "tests/Antiphon.Tests",
                Filter = "/*/*/(HealthEndpointTests*)|(C2368CheckpointSlotLayoutTests*)/*",
            },
        }, Classes(
            ("HealthEndpointTests", new MergeSubsetPlan.ClassInfo { Name = "HealthEndpointTests", Lanes = 32 }),
            ("C2368CheckpointSlotLayoutTests", new MergeSubsetPlan.ClassInfo { Name = "C2368CheckpointSlotLayoutTests", LinuxOnly = true, Lanes = 1 })),
            "windows");

        plan.Rows.Count.ShouldBe(1);
        plan.Rows[0].Filter.ShouldBe("/*/*/(HealthEndpointTests*)/*");
        plan.Rows[0].Id.ShouldBe("CP-merge-subset-tests");
    }

    [Test]
    public void linux_plan_omits_a_windows_only_class()
    {
        var row = ClassRow("CP-merge-windows-desktop", "tests/Antiphon.Tests", "DesktopOnlyTests");
        var classes = Classes(("DesktopOnlyTests", new MergeSubsetPlan.ClassInfo { Name = "DesktopOnlyTests", WindowsOnly = true, Lanes = 1 }));
        MergeSubsetPlan.Plan(new[] { row }, classes, "linux").Rows.ShouldBeEmpty();
        var windows = MergeSubsetPlan.Plan(new[] { row }, classes, "windows");
        windows.Rows.Count.ShouldBe(1);
        windows.Rows[0].Filter.ShouldBe(row.Filter);
    }

    [Test]
    public void a_linux_only_method_leaves_the_windows_class_row()
    {
        var info = new MergeSubsetPlan.ClassInfo
        {
            Name = "MixedTests",
            Lanes = 32,
            Methods = new List<MergeSubsetPlan.MethodInfo> { Method("Port", 1), Method("PortLinux", 1, linuxOnly: true) },
        };
        var plan = MergeSubsetPlan.Plan(new[] { ClassRow("CP-merge-subset-tests", "tests/Antiphon.Tests", "MixedTests") },
            Classes(("MixedTests", info)), "windows");

        plan.Rows.Count.ShouldBe(1);
        plan.Rows[0].Filter.ShouldBe("/*/*/MixedTests/Port");
        plan.Rows[0].Min.ShouldBe(1);
        plan.Rows[0].Covers.ShouldContain("No class cost: MixedTests");
    }

    [Test]
    public void shipped_land_delivery_cost_is_the_measured_wall()
    {
        var root = RepoRoot();
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "scripts", "lib", "nightly-class-costs.json")));
        var row = doc.RootElement.GetProperty("classes").GetProperty("Antiphon.E2E.AgentTaskLandDeliveryE2ETests");
        row.GetProperty("nodes").GetInt32().ShouldBe(53);
        row.GetProperty("seconds").GetInt32().ShouldBe(31800);
        row.GetProperty("basis").GetString().ShouldBe("observed-bound");
        row.GetProperty("mergeWallSeconds").GetInt32().ShouldBe(3229);
        row.GetProperty("source").GetString().ShouldContain("CARD-1584");
        row.GetProperty("source").GetString().ShouldContain("ac17e9de");
        Solution.Value.Classes[("tests/Antiphon.E2E", "AgentTaskLandDeliveryE2ETests")].Seconds.ShouldBe(3229);
    }

    private static int Minutes(double serialSeconds, int cases, int lanes)
    {
        var used = Math.Max(1, Math.Min(Math.Max(lanes, 1), Math.Max(cases, 1)));
        return Math.Max(1, (int)Math.Ceiling(serialSeconds / used / 60.0));
    }

    private static MergeSubsetPlan.MethodInfo Method(string name, int cases, bool linuxOnly = false) =>
        new() { Name = name, Cases = cases, LinuxOnly = linuxOnly };

    private static MergeSubsetPlan.ClassInfo Priced(double? seconds, int nodes, int lanes, MergeSubsetPlan.MethodInfo[] methods) =>
        new()
        {
            Lanes = lanes,
            Nodes = nodes,
            Seconds = seconds,
            Methods = methods.ToList(),
        };

    private static Dictionary<(string, string), MergeSubsetPlan.ClassInfo> Classes(params (string Name, MergeSubsetPlan.ClassInfo Info)[] rows)
    {
        var classes = new Dictionary<(string, string), MergeSubsetPlan.ClassInfo>();
        foreach (var (name, info) in rows)
        {
            info.Name = name;
            if (info.Methods.Count == 0)
            {
                info.Methods = CompanionRows().Where(r => r.Filter.Contains("/" + name + "/"))
                    .Select(r => Method(r.Filter.Split('/')[4], 1)).ToList();
                if (info.Methods.Count == 0) info.Methods.Add(Method("Only", 1));
            }
            classes[(name == "AgentTaskLandDeliveryE2ETests" ? "tests/Antiphon.E2E" : "tests/Antiphon.Tests", name)] = info;
        }
        return classes;
    }

    private static MergeSubsetPlan.RequestRow ClassRow(string id, string project, string name) =>
        new() { Id = id, Project = project, Filter = "/*/*/" + "(" + name + "*)/*" };

    private static MergeSubsetPlan.RequestRow[] CompanionRows() =>
    [
        Companion("C2368_CheckpointOutputReleasesAndReusesSlot", "C2368CheckpointSlotLayoutTests"),
        Companion("C2368_ReferenceFolderIsATrackedLinuxDefault", "C2368CheckpointSlotLayoutTests"),
        Companion("C2368_TrackedReferenceFolderReachesSdk", "C2368CheckpointSlotLayoutTests"),
        Companion("C495_VersionAdvertisesLandV2", "HealthEndpointTests"),
    ];

    private static MergeSubsetPlan.RequestRow Companion(string method, string type) =>
        new()
        {
            Id = "CP-cut-companion-" + method,
            Project = "tests/Antiphon.Tests",
            Filter = "/*/*/" + type + "/" + method,
        };

#pragma warning disable TPEXP // Use the MTP filter parser for the same syntax TUnit executes.
    private static TreeNodeFilter ParseFilter(string text) => (TreeNodeFilter)Activator.CreateInstance(typeof(TreeNodeFilter),
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [text], null)!;
#pragma warning restore TPEXP

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
    }
}
