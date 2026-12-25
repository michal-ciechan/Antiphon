using System.IO.Abstractions.TestingHelpers;
using System.Reflection;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Microsoft.Testing.Platform.Extensions.Messages;
using Microsoft.Testing.Platform.Requests;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class QualificationInvariantPreflightTests
{
    private const string Pin = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Main = "tests/Antiphon.Tests";
    private const string Standalone = "tests/Antiphon.Tests.Invariants";
    private const string CategoryFilter = "/*/*.Invariants/*/*";
    private static readonly Row Portable = new("CP-invariants-main", Main, CategoryFilter);
    private static readonly Row Native = new("CP-invariants-windows-one", Standalone, "/*/Tests/NativeTests/One");

    // CARD-2691: the plan-row guard joins the main row as one named method; the rest of its class stays out.
    private const string MainFilter = "/*/Antiphon.Tests.Invariants/"
        + "(TestLaneCategoryGuardTests*)|(DerivedImpactIndexInvariantTests*)|(PlanCheckpointClassSelectionGuardTests*)/"
        + "(every_test_class_is_tagged_unit_xor_integration*)|(source_census_reports_the_real_untagged_class_among_fixture_text*)"
        + "|(committed_index_matches_the_builder*)|(merge_process_names_the_regenerate_step*)"
        + "|(solution_build_produces_the_regenerate_driver*)|(Plan_checkpoint_rows_select_declared_test_classes_or_are_retired*)";

    [Test]
    public void Merge_selects_seven_cases()
    {
        var run = new World().Run("", args: ["--merge", "--expected-source-sha", Pin]);
        run.Rows.Length.ShouldBe(2);
        var main = run.Rows.Single(row => row.Project == Main);
        main.TreenodeFilter.ShouldBe(MainFilter, "merge-filter");
        var cleanup = run.Rows.Single(row => row.Project == Standalone);
        cleanup.TreenodeFilter.ShouldBe("/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*");
        main.Id.ShouldNotBe(cleanup.Id);
        run.Manifest!.Checkpoints.Single(row => row.Id == main.Id).MinExecuted.ShouldBe(6);
        run.Manifest.Checkpoints.Single(row => row.Id == cleanup.Id).MinExecuted.ShouldBe(1);
        run.Code.ShouldBe(0);

        string[] cases = [
            "TestLaneCategoryGuardTests/every_test_class_is_tagged_unit_xor_integration",
            "TestLaneCategoryGuardTests/source_census_reports_the_real_untagged_class_among_fixture_text",
            "DerivedImpactIndexInvariantTests/committed_index_matches_the_builder",
            "DerivedImpactIndexInvariantTests/merge_process_names_the_regenerate_step",
            "DerivedImpactIndexInvariantTests/solution_build_produces_the_regenerate_driver",
            "PlanCheckpointClassSelectionGuardTests/Plan_checkpoint_rows_select_declared_test_classes_or_are_retired",
            "TestFixtureCleanupGuardTests/Git_fixtures_use_read_only_safe_directory_cleanup",
            "UnrelatedTests/Other",
            "PlanCheckpointClassSelectionGuardTests/Audit_reports_a_deleted_class_until_its_row_is_repaired_or_retired"
        ];
        foreach (var row in run.Rows)
        {
#pragma warning disable TPEXP // Use the runner's MTP matcher, as in MergeHighRadiusSubsetTests.
            var matcher = (TreeNodeFilter)Activator.CreateInstance(typeof(TreeNodeFilter),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [row.TreenodeFilter], null)!;
            var selected = cases.Where(name => matcher.MatchesFilter(
                "/" + Path.GetFileName(row.Project) + "/Antiphon.Tests.Invariants/" + name, new PropertyBag()));
#pragma warning restore TPEXP
            selected.ToArray().ShouldBe(row.Project == Main ? cases[..6] : cases[6..7]);
        }
    }

    [Test]
    public void Full_preserves_selector_rows()
    {
        Row[] expected = [
            Portable,
            new("CP-invariants-first", Standalone, "/*/Tests/NarrowTests/First"),
            new("CP-invariants-second", Standalone, "/*/Tests/NarrowTests/Second")
        ];
        var run = new World().Run(Envelope(expected));
        run.Rows.Length.ShouldBe(3);
        run.Rows.ShouldBe(expected, "full-rows");
        run.Manifest!.Builds.Count.ShouldBe(2);
        run.Manifest.Checkpoints.ShouldAllBe(row => row.MinExecuted > 0);
        run.Code.ShouldBe(0);
    }

    [Test]
    public void Native_rows_need_Windows()
    {
        var world = new World();
        var probe = NightlyHost.Production(TextWriter.Null, TextWriter.Null).Probe;
        var local = probe.Platform();
        local.ShouldBe(OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "");
        var json = Envelope([Portable], [Native]);
        var windows = world.Run(json, probe: local == "windows" ? probe : new FakeHostProbe { PlatformName = "windows" });
        windows.Rows.Length.ShouldBe(2);
        windows.Rows.ShouldBe(new[] { Portable, Native });
        windows.Code.ShouldBe(0);
        var linux = world.Run(json, probe: local == "linux" ? probe : new FakeHostProbe { PlatformName = "linux" });
        linux.Code.ShouldNotBe(0, "native-debt");
        linux.Rows.ShouldBe(new[] { Portable });
        linux.Error.ShouldContain(Native.Id);
    }

    [Test]
    public void Invalid_input_never_executes()
    {
        var world = new World();
        var valid = Envelope([Portable]);
        var accepted = world.Run(valid);
        accepted.Calls.ShouldBe(1);
        accepted.Code.ShouldBe(0);

        void Refuse(string label, string json, string[]? args = null, int selectorExit = 0)
        {
            var result = world.Run(json, args, selectorExit: selectorExit);
            result.Calls.ShouldBe(0, label);
            result.Code.ShouldNotBe(0, label);
        }
        Refuse("missing-pin", valid, []);
        Refuse("short-pin", valid, ["--expected-source-sha", Pin[..39]]);
        Refuse("nonhex-pin", valid, ["--expected-source-sha", Pin[..39] + "g"]);
        Refuse("repeated-switch", valid, ["--expected-source-sha", Pin, "--merge", "--merge"]);
        Refuse("selector-exit", valid, selectorExit: 1);
        Refuse("false-ok", valid.Replace("\"ok\":true", "\"ok\":false"));
        Refuse("absent-ok", valid.Replace("\"ok\":true,", ""));
        Refuse("broken-json", valid[..^1]);
        Refuse("bad-portable", valid.Replace("\"filters\":[", "\"filters\":false,\"ignored\":["));
        Refuse("bad-native", valid.Replace("\"windowsFilters\":[]", "\"windowsFilters\":{}"));
        Refuse("blank-id", Envelope([Portable with { Id = " " }]));
        Refuse("blank-project", Envelope([Portable with { Project = " " }]));
        Refuse("blank-filter", Envelope([Portable with { TreenodeFilter = " " }]));
        Refuse("command", Envelope([Portable with { TreenodeFilter = "echo wrong" }]));
        Refuse("duplicate-id", Envelope([Portable], [Native with { Id = Portable.Id }]));
        Refuse("empty-selection", Envelope([]));
    }

    [Test]
    public void Pinned_run_ignores_lock_and_returns_status()
    {
        var world = new World();
        var path = NightlyRunLock.LockPath(QualificationLaunch.DefaultStateRoot);
        var owner = NightlyLockFixture.PlantJson(123, "foreign");
        world.Files.AddFile(path, new MockFileData(owner));
        using var record = JsonDocument.Parse(world.Files.File.ReadAllText(path));
        var pid = record.RootElement.GetProperty("pid").GetInt32();
        var start = record.RootElement.GetProperty("processStartedAt").GetDateTime();
        world.Processes.Start(pid, start);
        world.Processes.IsAlive(pid).ShouldBeTrue();
        world.Processes.StartTimeUtc(pid).ShouldBe(start);
        var paths = new HashSet<string>();
        var ids = new Dictionary<bool, string[]>();
        foreach (var exit in new[] { 0, 4, 1, 2, 3 })
        {
            var merge = exit is 1 or 2 or 3;
            string[] args = merge ? ["--expected-source-sha", Pin, "--merge"] : ["--expected-source-sha", Pin];
            var run = world.Run(Envelope([Portable]), args, checkpointExit: exit);
            run.Calls.ShouldBe(1, "occupied-lock");
            Path.GetDirectoryName(run.Plan).ShouldBe(Path.Combine(world.Checkout, ".antiphon", "qualification-invariants"), "plan-parent");
            Path.GetExtension(run.Plan).ShouldBe(".md");
            paths.Add(run.Plan).ShouldBeTrue();
            run.Option("--expected-source-sha").ShouldBe(Pin, "source-pin");
            run.Request[..2].ShouldBe(new[] { "checkpoints", "run" });
            run.Request.Contains("--strict-source").ShouldBeTrue("strict-run");
            run.Request.ShouldContain("--analyzers");
            run.Request.ShouldContain("--serial");
            run.Request.Length.ShouldBe(9);
            run.Code.ShouldBe(exit, exit == 4 ? "slot-exit" : "checkpoint-exit");
            var selection = run.Rows.Select(row => row.Id).ToArray();
            if (!ids.TryAdd(merge, selection)) selection.ShouldBe(ids[merge]);
            world.Files.File.ReadAllText(path).ShouldBe(owner);
            world.Files.AllFiles.Count().ShouldBe(paths.Count + 1);
            world.Launcher.Launches.ShouldBeEmpty();
        }
    }

    private sealed record Row(string Id, string Project, string TreenodeFilter);

    private static string Envelope(Row[] filters, Row[]? windows = null) =>
        JsonSerializer.Serialize(new
        {
            ok = true, mode = "merge-subset", fixedClasses = new[] { "DecoyTests" },
            treenodeFilter = "/*/*/DecoyTests/*", filters, windowsFilters = windows ?? []
        }, JsonSerializerOptions.Web);

    private sealed class World
    {
        public readonly MockFileSystem Files = new();
        public readonly string Checkout = Path.GetFullPath("checkout");
        public readonly FakeProcessTable Processes = new();
        public readonly RecordingLauncher Launcher = new();

        public Result Run(string json, string[]? args = null, INightlyHostProbe? probe = null, int selectorExit = 0, int checkpointExit = 0)
        {
            using var error = new StringWriter();
            using var output = new StringWriter();
            var host = new NightlyHost
            {
                Probe = probe ?? new FakeHostProbe { PlatformName = "windows" },
                Clock = TimeProvider.System, Processes = Processes, Launcher = Launcher,
                Git = new FakeGit().Run, Out = output, Error = error, Trace = TextWriter.Null
            };
            var result = new Result();
            int Record(string[] request)
            {
                result.Calls++;
                result.Request = request;
                var import = PlanTableImporter.ImportMarkdown(Files.File.ReadAllText(result.Plan));
                import.ExitCode.ShouldBe(0, import.Error);
                result.Manifest = import.Manifest!;
                var projects = result.Manifest.Builds.ToDictionary(build => build.Id, build => build.Project);
                result.Rows = result.Manifest.Checkpoints.Select(row => new Row(row.Id, projects[row.Build!], row.Filter!)).ToArray();
                return checkpointExit;
            }
            try
            {
                result.Code = QualificationInvariantPreflight.Run(args ?? ["--expected-source-sha", Pin],
                    Checkout, Files, host, () => (selectorExit, json), Record);
            }
            catch (NightlyUsageException) { result.Code = 2; }
            result.Error = error.ToString();
            return result;
        }
    }

    private sealed class Result
    {
        public int Code;
        public int Calls;
        public string Error = "";
        public string[] Request = [];
        public CheckpointManifest? Manifest;
        public Row[] Rows = [];
        public string Plan => Option("--plan");
        public string Option(string name)
        {
            var index = Array.IndexOf(Request, name);
            index.ShouldBeGreaterThanOrEqualTo(0, name);
            return Request[index + 1];
        }
    }
}
