using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using LibGit2Sharp;
using Microsoft.Extensions.Time.Testing;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// Task 6ea4dc38: scripts/antiphon qualification-plan-restart, the restart planner of a continuous rc run. When master moves
/// past a live run's pin, the run stops after its chunk and a recut runs only the failed chunks (first), the unrun chunks and
/// the passed chunks the old..new range impacts; a passed chunk the range does not impact is skipped and carried (with the
/// SHA it passed at) into the next restart. A new SHA that does not descend from the old one refuses. The Impact executor
/// reads the restart selection through RcImpactSelection: it runs every chunk of a selected suite except the skipped ones,
/// matched by class so a re-planned chunk id cannot skip work. Each world is a small git repository (A, B, D on master; C
/// branched from A) and hand-built stopped runs (a plan file, owner.json and one TRX per chunk that ran). The exporter uses the
/// process-wide history link cache, so the class shares the stopped-seed tests' parallel key.
/// </summary>
[Category("Integration")]
[NotInParallel("nightly-history-statics")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class QualificationRestartTests
{
    private const string SkipEntry = """{"platform":"windows","test":"Fx.RemoteScriptContractTests.C1105_Resume_extraction_is_closed","reasonPrefix":"Linux only."}""";
    private const string Roster = """{"schema":1,"entries":[""" + SkipEntry + "]}";
    // The matching first entry must not cancel out the readable end when decoding the next entry fails.
    private const string BadEscape = """{"schema":1,"entries":[""" + SkipEntry + """,{"test":"Fx.BadTests.\uD800"}]}""";

    [Test]
    [Arguments(3)]
    [Arguments(7)]
    [Arguments(10)]
    [Arguments(15)]
    public void A_pass_label_cannot_override_the_exit_in_the_release_decision(int exit)
    {
        var outcome = RcIncrementalCut.Execute(new NightlyRunOptions(), [new RcPlannedChunk { Id = "test" }], "",
            _ => new OrderedDictionary { ["result"] = "pass", ["exitCode"] = exit, ["processExitTolerated"] = true });

        outcome.AllGreen.ShouldBeFalse();
    }

    [Test]
    [Arguments(true, null)]
    [Arguments(false, null)]
    [Arguments(true, "[]")]
    [Arguments(false, "[]")]
    [Arguments(true, "null")]
    [Arguments(false, "null")]
    [Arguments(true, BadEscape)]
    [Arguments(false, BadEscape)]
    public void C2646_Unreadable_roster_selects_the_readable_end(bool unreadableOld, string? unreadable)
    {
        var selected = unreadableOld ? RosterImpact(unreadable, Roster) : RosterImpact(Roster, unreadable);
        var entry = selected["classes"]!.AsArray().Single()!;
        entry["class"]!.ToString().ShouldBe("RemoteScriptContractTests");
        entry["scope"]!.ToString().ShouldBe("class");
        entry["reasons"]!.AsArray().Single()!["why"]!.ToString().ShouldBe("skip-roster");
    }

    [Test]
    public void C2646_Roster_change_overrides_a_method_rule_for_the_same_class()
    {
        var selected = RosterImpact("""{"schema":1,"entries":[]}""", Roster, scriptChanged: true);
        var entry = selected["classes"]!.AsArray().Single()!;
        entry["reasons"]!.AsArray().Select(r => r!["why"]!.ToString()).ShouldBe(["skip-roster", "table"]);
        entry["scope"]!.ToString().ShouldBe("class");
        selected["filters"]!.AsArray().Single()!["treenodeFilter"]!.ToString().ShouldBe("/*/*/(RemoteScriptContractTests*)/*");
    }

    private static JsonNode RosterImpact(string? before, string? after, bool scriptChanged = false)
    {
        const string path = "tests/expected-platform-skips.json";
        var inputs = new Dictionary<string, string>
        {
            ["tests/test-selection-policy.json"] = """{"sets":[]}""",
            ["tests/derived-impact-index.json"] = """{"schema":1,"edges":[],"cappedPaths":[],"allowlist":[]}""",
            ["tests/Antiphon.Tests/Cases.cs"] = "public class RemoteScriptContractTests {}",
            ["tests/impacted-classes.json"] = """
                {"schema":1,"kinds":[{"id":"remote-scripts","globs":["scripts/c590-remote.sh"],
                    "methods":["RemoteScriptContractTests/C849_Deploy_ordering_contract_is_pinned"]}]}
                """,
        };
        NightlyGitResult Git(string _, IReadOnlyList<string> args)
        {
            if (args[0] == "diff") return new(0, scriptChanged ? path + "\nscripts/c590-remote.sh" : path);
            var text = args[^1] switch
            {
                "old:" + path => before,
                "new:" + path => after,
                _ => throw new InvalidOperationException(args[^1]),
            };
            return text is null ? new(128, "") : new(0, text);
        }
        return JsonNode.Parse(QualificationRestart.Impacted(AppContext.BaseDirectory, "old", "new", inputs, Git))!;
    }

    [Test]
    public void C6EA_Failed_chunks_come_first_and_are_always_included()
    {
        using var world = new World();
        var run = world.StoppedRun("run1", world.A, Standard);
        var plan = world.Plan(run, world.A, world.B, world.Impacted("Fx.HitTests"));

        plan.Code.ShouldBe(0, plan.Err);
        var runList = plan.Restart("run");
        runList[0]!["chunk"]!.GetValue<string>().ShouldBe("g-fail");
        runList[0]!["why"]!.GetValue<string>().ShouldBe("failed");
        plan.Out.ShouldContain("failed=1 unrun=1 impacted-passed=1 skipped-passed=1");
        // The prior-failures seed is the stopped run's export, its digest printed for -PriorFailuresDigest.
        var seed = Path.Combine(plan.Directory, QualificationRestart.SeedFile);
        plan.Out.ShouldContain("PRIOR-FAILURES " + seed + " SHA256 " + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(seed))));
    }

    [Test]
    public void C6EA_Unrun_chunks_are_included()
    {
        using var world = new World();
        var plan = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted());

        plan.Code.ShouldBe(0, plan.Err);
        plan.Restart("run").Select(Id).ShouldBe(["g-fail", "g-never"]);
        plan.Restart("run")[1]!["why"]!.GetValue<string>().ShouldBe("unrun");
    }

    [Test]
    public void C6EA_A_passed_chunk_whose_classes_the_range_impacts_is_included()
    {
        using var world = new World();
        var plan = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Antiphon.Tests.Fx.HitTests"));

        plan.Code.ShouldBe(0, plan.Err);
        var hit = plan.Restart("run").Single(row => Id(row) == "g-hit");
        hit!["why"]!.GetValue<string>().ShouldBe("impacted");
        plan.Restart("skip").Select(Id).ShouldNotContain("g-hit");
    }

    [Test]
    public void C6EA_A_passed_chunk_the_range_does_not_impact_is_excluded_and_carried_with_its_pass_sha()
    {
        using var world = new World();
        var plan = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Fx.HitTests"));

        plan.Code.ShouldBe(0, plan.Err);
        plan.Restart("run").Select(Id).ShouldNotContain("g-cold");
        plan.Restart("skip").Select(Id).ShouldBe(["g-cold"]);
        var carry = plan.Carry();
        carry["sha"]!.GetValue<string>().ShouldBe(world.B);
        var cold = carry["chunks"]!.AsArray().Single();
        (cold!["suite"]!.GetValue<string>(), Id(cold), cold["passedSha"]!.GetValue<string>()).ShouldBe(("antiphon", "g-cold", world.A));
    }

    [Test]
    public void C6EA_A_chained_restart_keeps_previously_passed_unimpacted_chunks_excluded()
    {
        using var world = new World();
        var first = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Fx.HitTests"));
        first.Code.ShouldBe(0, first.Err);
        var carryPath = Path.Combine(first.Directory, QualificationRestart.CarryFile);
        // The recut at B ran everything but g-cold (skipped), and everything it ran passed.
        var second = world.StoppedRun("run2", world.B, ("g-fail", "Fx.RedTests", "Passed"), ("g-hit", "Fx.HitTests", "Passed"),
            ("g-cold", "Fx.ColdTests", null), ("g-never", "Fx.NeverTests", "Passed"));

        var chained = world.Plan(second, world.B, world.D, world.Impacted(), carryPath);
        chained.Code.ShouldBe(0, chained.Err);
        chained.Restart("run").Count.ShouldBe(0);
        var passedAt = chained.Carry()["chunks"]!.AsArray().ToDictionary(Id, row => row!["passedSha"]!.GetValue<string>());
        passedAt.ShouldBe(new Dictionary<string, string> { ["g-fail"] = world.B, ["g-hit"] = world.B, ["g-cold"] = world.A, ["g-never"] = world.B });

        // A later change that impacts the carried chunk runs it again.
        var impacted = world.Plan(second, world.B, world.D, world.Impacted("Fx.ColdTests"), carryPath);
        impacted.Code.ShouldBe(0, impacted.Err);
        impacted.Restart("run").Select(Id).ShouldBe(["g-cold"]);
    }

    [Test]
    public void Chained_restart_uses_the_matched_pass_classes_when_the_middle_run_skipped_the_group()
    {
        using var world = new World(simulated: true);
        var origin = world.StoppedRun("origin", world.A,
            ("cold", "Fx.ColdTests", "Passed"), ("hit", "Fx.HitTests", "Passed"),
            ("unknown", "Fx.UnknownTests", "Passed"), ("changed", "Fx.ChangedTests", "Passed"),
            ("other", "Fx.OtherTests", "Passed"));
        var first = world.Plan(origin, world.A, world.B, world.Impacted());
        first.Code.ShouldBe(0, first.Err);
        var carry = first.Carry();
        var passed = carry["chunks"]!.AsArray().ToDictionary(Id);
        passed["unknown"]!["classes"] = new JsonArray();
        passed["changed"]!["cases"] = RcImpactSelection.CaseDigest(["different"]);
        passed["other"]!["suite"] = "Antiphon";
        var path = Path.Combine(world.Root, "incoming.json");
        File.WriteAllText(path, carry.ToJsonString());

        // The skipped whole-suite group has UIDs but no TRX to supply its classes.
        var middle = world.StoppedRun("middle", world.B,
            ("cold", "", null), ("hit", "Fx.OtherTests", null),
            ("unknown", "Fx.UnknownTests", null), ("changed", "Fx.ChangedTests", null), ("other", "Fx.OtherTests", null));
        var next = world.Plan(middle, world.B, world.D, world.Impacted("Fx.HitTests"), path);
        next.Code.ShouldBe(0, next.Err);
        next.Restart("run").Select(Id).Order().ShouldBe(["changed", "hit", "other", "unknown"]);
        var kept = next.Restart("skip").Single();
        JsonNode.DeepEquals(kept, passed["cold"]).ShouldBeTrue();
        JsonNode.DeepEquals(next.Carry()["chunks"]!.AsArray().Single(), kept).ShouldBeTrue();
    }

    [Test]
    [Arguments("tests/Antiphon.Observability.Tests/Antiphon.Observability.Tests.csproj")]
    [Arguments("tests/Directory.Build.props")]
    [Arguments("build/import.targets")]
    [Arguments("global.json")]
    [Arguments("unplaced/input.dat")]
    public void C2902_Build_or_unplaced_input_reopens_a_skipped_suite(string path)
    {
        using var world = new World(simulated: true);
        var first = world.Plan(world.StoppedGroups("origin", world.A,
            ("observability", "all", null, ["Fx.LiveStartupIntegrationTests.Run"])), world.A, world.B, world.Impacted());
        first.Restart("skip").Select(Id).ShouldBe(["all"]);
        var middle = world.StoppedGroups("middle", world.B, ("observability", "all", null, ["Fx.LiveStartupIntegrationTests.Run"]));
        File.Delete(Path.Combine(middle, "observability-all.trx"));
        var inputs = new Dictionary<string, string>
        {
            ["tests/test-selection-policy.json"] = """{"sets":[]}""",
            ["tests/impacted-classes.json"] = """{"schema":1,"kinds":[{"id":"guard","globs":["**/*.csproj","**/*.props","**/*.targets","global.json","known.txt"],"classes":["GuardTests"]}]}""",
            ["tests/derived-impact-index.json"] = """{"schema":1,"edges":[],"cappedPaths":[],"allowlist":[]}""",
            ["tests/Antiphon.Tests/GuardTests.cs"] = "public class GuardTests {}",
            ["tests/Antiphon.Observability.Tests/Live.cs"] = "public class LiveStartupIntegrationTests {}",
        };
        var selection = QualificationRestart.Impacted(world.Repo, world.B, world.D, inputs,
            (_, args) => new(0, args[1] == "--name-only" ? path + "\nknown.txt" : ""));
        var impact = Path.Combine(world.Root, "selection.json");
        File.WriteAllText(impact, selection);
        var next = world.Plan(middle, world.B, world.D, impact, Path.Combine(first.Directory, QualificationRestart.CarryFile));
        next.Code.ShouldBe(0, next.Err);
        next.Restart("run").Select(Id).ShouldBe(["all"], selection);
        next.Restart("skip").ShouldBeEmpty();
    }

    // Isolate the hook from 886848cee5..142612196f. Another changed file must not
    // make the regression pass. Use the checkout's actual table, index and projects.
    [Test]
    [Arguments("tests/Antiphon.Tests.Checkpoints/AssemblyHooks.cs", "checkpoints")]
    [Arguments("tests/Antiphon.Tests/TestHelpers/ProductionRunnerGuardAssemblyHook.cs", "observability")]
    public void C2902_Assembly_hook_repeats_every_group_of_its_consumers(string path, string suite)
    {
        var impact = QualificationRestart.Impacted(NightlyPlanCases.Repo, "886848cee5", "142612196f", git:
            (_, args) => new(0, args[1] == "--name-only" ? path : ""));
        string[] names = suite == "checkpoints"
            ? ["CheckpointTrackedQuestionTests", "ProcStatVanishedReadTests", "ShadowCopyTests", "PlanCoverageGoldenTests",
                "RunStateStoreTests", "CheckpointReadStallWitnessTests", "CheckpointRunOwnershipTests", "EvidenceFolderTests", "ExitCodeTests"]
            : ["ProductionRunnerGuardTests"];
        var chunks = names.Select((name, i) => (suite, suite == "checkpoints" ? "all-group-" + (i + 1) : "all", name)).ToArray();
        AssertDispatch(impact, [.. chunks, ("messaging", "untouched", "ControlTests")], chunks.Select(c => c.Item2).ToArray());
    }

    [Test]
    [Arguments("tests/Antiphon.Tests.Scripts/Scripts/Nightly/NightlyRunTests.cs", "antiphon-scripts", "NightlyScriptsTests")]
    [Arguments("tests/Antiphon.Tests.Release/Scripts/C2607ImpactReleaseTests.cs", "antiphon-release", "ReleasePublishTests")]
    public void C2902_Shared_test_helpers_reopen_the_consumers_suite(string path, string suite, string consumer)
    {
        // RealGitHost and World/ImpactHistory are used across files. Change just their provider.
        var impact = QualificationRestart.Impacted(NightlyPlanCases.Repo, "old", "new", git:
            (_, args) => new(0, args[1] == "--name-only" ? path : ""));
        AssertDispatch(impact, [(suite, "all-group-1", consumer), (suite, "all-group-2", Path.GetFileNameWithoutExtension(path)),
            ("messaging", "untouched", "ControlTests")], ["all-group-1", "all-group-2"]);
        JsonNode.Parse(impact)!["wholeSuites"]!.AsArray().Select(s => s!.ToString()).ShouldBe([suite]);
    }

    [Test]
    [Arguments("// NestedRecord", true)]
    [Arguments("class Other { const string Name = \"NestedEnum\"; }", true)]
    [Arguments("// NestedDelegate", true)]
    [Arguments("// NestedRecords PrefixNestedEnum NestedDelegate_2", false)]
    public void C2902_Only_whole_names_in_other_compiled_sources_widen_the_selection(string linked, bool repeat)
    {
        const string path = "tests/Owner/LocalTests.cs";
        var inputs = new Dictionary<string, string>
        {
            ["tests/test-selection-policy.json"] = """{"sets":[]}""",
            ["tests/test-execution-policy.json"] = """{"suites":{"owner":{"project":"tests/Owner/T.csproj"}}}""",
            ["tests/impacted-classes.json"] = """{"schema":1,"kinds":[]}""",
            ["tests/derived-impact-index.json"] = """{"schema":1,"testProjects":["tests/Owner/T.csproj"],"edges":[],"cappedPaths":[]}""",
            ["tests/Owner/T.csproj"] = ReleaseSelectionFixtures.MinimalTestProject("""
                <ItemGroup><Compile Include="../Shared/Other.cs" /><Compile Remove="Excluded.cs" /></ItemGroup>
                """),
            [path] = """
                class LocalTests {
                    public record NestedRecord;
                    public enum NestedEnum { One }
                    public delegate void NestedDelegate();
                    [Test] public void Run() { new NestedRecord(); }
                }
                """,
            ["tests/Shared/Other.cs"] = linked,
            ["tests/Owner/Excluded.cs"] = "// LocalTests",
            ["tests/Elsewhere/Example.cs"] = "// NestedRecord",
        };
        var impact = QualificationRestart.Impacted(AppContext.BaseDirectory, "old", "new", inputs,
            (_, args) => new(0, args[1] == "--name-only" ? path : ""));
        var doc = JsonNode.Parse(impact)!;
        doc["complete"]!.GetValue<bool>().ShouldBeTrue(impact);
        (doc["wholeSuites"]?.AsArray().Select(s => s!.ToString()).ToArray() ?? []).ShouldBe(repeat ? ["owner"] : Array.Empty<string>());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void C2902_Removed_source_with_unknown_consumers_reopens_all_suites(bool rename)
    {
        using var repo = new SelectionRepository("removed-helper");
        const string old = "tests/Retired/Helper.cs", moved = "tests/Antiphon.Tests/Helper.cs";
        const string helper = "internal static class Helper {}";
        var before = repo.Commit("", "before", () =>
        {
            repo.Git("config", "diff.renames", "true");
            repo.Put("tests/impacted-classes.json", """
                {"schema":1,"kinds":[{"id":"guard","globs":["tests/**/*.cs"],"classes":["GuardTests"]}]}
                """);
            repo.Put("tests/derived-impact-index.json", """
                {"schema":1,"testProjects":["tests/Antiphon.Tests/T.csproj"],"edges":[],"cappedPaths":[],"allowlist":[]}
                """);
            repo.Put("tests/Antiphon.Tests/T.csproj", ReleaseSelectionFixtures.MinimalTestProject());
            repo.Put("tests/Antiphon.Tests/GuardTests.cs", "public class GuardTests {}");
            repo.Put(old, helper);
        });
        var after = repo.Commit(before, "after", () =>
        {
            File.Delete(Path.Combine(repo.Root, old));
            if (rename) repo.Put(moved, helper);
        });
        var impact = QualificationRestart.Impacted(repo.Root, before, after);
        AssertDispatch(impact, [("antiphon", "one", "OneTests"), ("messaging", "two", "TwoTests")], ["one", "two"]);
        var doc = JsonNode.Parse(impact)!;
        doc["changedPaths"]!.GetValue<int>().ShouldBe(rename ? 2 : 1);
        doc["incompleteReasons"]!.AsArray().Select(r => r!.ToString()).ShouldContain("unmapped:" + old);
    }

    private static void AssertDispatch(string selection, (string Suite, string Chunk, string Name)[] groups, string[] expected)
    {
        using var world = new World(simulated: true);
        var path = Path.Combine(world.Root, "real-selection.json");
        File.WriteAllText(path, selection);
        var run = world.StoppedGroups("passed", world.A, groups.Select(g =>
            (g.Suite, g.Chunk, (string?)("Fx." + g.Name), new[] { "Fx." + g.Name + ".Run" })).ToArray());
        var restart = world.Plan(run, world.A, world.B, path);
        restart.Code.ShouldBe(0, restart.Err);
        var plan = RcImpactSelection.Plan(new RcImpactSelectionFile(Path.Combine(restart.Directory, QualificationRestart.SelectionFile)));
        var policy = NightlyPlanCases.Policy().Object;
        var prepared = groups.GroupBy(g => g.Suite).Select(s => (object)new PlainObject(("id", s.Key),
            ("project", policy.Suites[s.Key].Project), ("chunks", s.Select(g => (object)new PlainObject(("id", g.Chunk),
                ("classes", new[] { "Fx." + g.Name }), ("nodes", new[] { NightlyPlanCases.Node("Fx." + g.Name, g.Name, "Run", "Fx." + g.Name + ".Run") }))).ToArray()))).ToArray();
        var schedule = NightlyDispatch.ImpactSchedule(prepared, plan, [], [], "", null!, "", "next", "1", world.B,
            DateTime.UtcNow, _ => { }, out _);
        PsValue.AsArray(PsValue.Prop(schedule, "entries")).Select(e => NightlyPlanCases.Str(e, "chunk")).ShouldBe(expected);
        restart.Restart("run").Select(Id).Order().ShouldBe(expected.Order());
        restart.Restart("skip").Select(Id).ShouldBe(groups.Select(g => g.Chunk).Except(expected));
    }

    [Test]
    [Arguments("duplicate")]
    [Arguments("cold-first")]
    [Arguments("hit-first")]
    [Arguments("unrelated-sha")]
    [Arguments("different-classes")]
    [Arguments("different-chunk")]
    [Arguments("other-run")]
    public void C2902_Carry_requires_one_matching_pass(string variant)
    {
        using var world = new World(simulated: true);
        var first = world.Plan(world.StoppedRun("origin", world.A, ("cold", "Fx.ColdTests", "Passed"),
            ("valid", "Fx.ValidTests", "Passed")), world.A, world.B, world.Impacted());
        var carry = first.Carry();
        var rows = carry["chunks"]!.AsArray();
        var cold = rows.Single(r => Id(r) == "cold")!;
        switch (variant)
        {
            case "other-run": carry["sourceRunId"] = "foreign"; break;
            case "unrelated-sha": cold["passedSha"] = world.C; break;
            case "different-classes": cold["classes"] = new JsonArray("Fx.UnrelatedTests"); break;
            case "different-chunk": cold["chunk"] = "never"; break;
            default:
                var duplicate = cold.DeepClone();
                if (variant != "duplicate") duplicate["classes"] = new JsonArray("Fx.HitTests");
                rows.Insert(variant == "hit-first" ? 0 : rows.Count, duplicate);
                break;
        }
        var incoming = Path.Combine(world.Root, "incoming.json");
        File.WriteAllText(incoming, carry.ToJsonString());
        var middle = world.StoppedRun("middle", world.B, ("cold", "", null), ("valid", "", null));
        var next = world.Plan(middle, world.B, world.D, world.Impacted("Fx.HitTests"), incoming);
        next.Code.ShouldBe(0, next.Err);
        next.Restart("run").Select(Id).Order().ShouldBe(variant == "other-run" ? ["cold", "valid"] : new[] { "cold" });
        next.Carry()["chunks"]!.AsArray().Select(Id).ShouldBe(variant == "other-run" ? [] : new[] { "valid" });
    }

    [Test]
    public void C2902_Third_restart_uses_only_the_original_pass_classes()
    {
        using var world = new World(simulated: true);
        var first = world.Plan(world.StoppedRun("origin", world.A, ("drift", "Fx.HitTests", "Passed"),
            ("same", "Fx.HitTests", "Passed"), ("kept", "Fx.ColdTests", "Passed")), world.A, world.B, world.Impacted());
        var second = world.Plan(world.StoppedRun("middle", world.B,
            ("drift", "Fx.ColdTests", null), ("same", "", null), ("kept", "", null)),
            world.B, world.D, world.Impacted(), Path.Combine(first.Directory, QualificationRestart.CarryFile));
        var last = world.Plan(world.StoppedRun("last", world.D, ("drift", "", null), ("same", "", null), ("kept", "", null)),
            world.D, new string('e', 40), world.Impacted("Fx.HitTests"), Path.Combine(second.Directory, QualificationRestart.CarryFile));
        last.Code.ShouldBe(0, last.Err);
        last.Restart("run").Select(Id).Order().ShouldBe(["drift", "same"]);
        second.Restart("run").Select(Id).ShouldBe(["drift"]);
        var kept = last.Carry()["chunks"]!.AsArray().Single()!;
        (Id(kept), kept["passedSha"]!.ToString(), kept["classes"]![0]!.ToString()).ShouldBe(("kept", world.A, "Fx.ColdTests"));
    }

    [Test]
    public void C6EA_A_new_sha_that_does_not_descend_from_the_old_sha_refuses()
    {
        using var world = new World();
        var run = world.StoppedRun("run2", world.B, Standard);
        var plan = world.Plan(run, world.B, world.C, world.Impacted());

        plan.Code.ShouldBe(1);
        plan.Err.ShouldContain("restart-not-descendant");
        File.Exists(Path.Combine(plan.Directory, QualificationRestart.SelectionFile)).ShouldBeFalse();

        // A directory that holds no stopped run refuses too.
        var empty = Directory.CreateDirectory(Path.Combine(world.Root, "runs", "empty")).FullName;
        var unknown = world.Plan(empty, world.B, world.D, world.Impacted());
        unknown.Code.ShouldBe(1);
        unknown.Err.ShouldContain("restart-stopped-run-unrecognised");
    }

    // CARD-2741: a passed group is carried when its planned cases at the new commit are exactly the cases it passed,
    // compared by case identity: each group of a split class and a suite's single classless group alike. COUNTS and what
    // the executor runs agree; a changed case, a re-split or an unknown case list runs.
    [Test]
    public void C2741_Restart_counts_agree_with_the_executor_on_split_and_classless_groups()
    {
        using var world = new World();
        var run = world.StoppedGroups("run1", world.A,
            ("antiphon", "g-split-1", "Fx.SplitTests", ["Fx.SplitTests.One", "Fx.SplitTests.Two"]),
            ("antiphon", "g-split-2", "Fx.SplitTests", ["Fx.SplitTests.Three"]),
            ("antiphon", "g-hit", "Fx.HitTests", ["Fx.HitTests.Run"]),
            ("messaging", "all", null, ["Fx.MessagingTests.Send", "Fx.MessagingTests.Receive"]));
        var restart = world.Plan(run, world.A, world.B, world.Impacted("Fx.HitTests"));
        restart.Code.ShouldBe(0, restart.Err);
        AssertSummary(restart, "COUNTS failed=0 unrun=0 impacted-passed=1 skipped-passed=3 carried=0");
        var planned = restart.Restart("run").Count;

        var impact = RcImpactSelection.Plan(new RcImpactSelectionFile(Path.Combine(restart.Directory, QualificationRestart.SelectionFile)));
        static object Node(string uid) => new PlainObject(("Uid", uid), ("ClassName", uid[..uid.LastIndexOf('.')]),
            ("Method", uid[(uid.LastIndexOf('.') + 1)..]));
        static object Group(string id, string cls, params string[] uids) =>
            new PlainObject(("id", id), ("classes", new object[] { cls }), ("nodes", uids.Select(Node).ToArray()));
        string[] Launched(object[] antiphon, params string[] messaging)
        {
            using var fixture = new NightlyChunkWorld();
            var launched = new List<string>();
            NightlyDispatch.RunImpact(new NightlyRunState { Host = fixture.Host, LogRoot = fixture.LogRoot }, new NightlyDispatchSteps
            {
                Prepare = (id, _) =>
                {
                    var state = fixture.Suite(id);
                    if (id == "antiphon") return new NightlyPreparedSuite(state, antiphon);
                    state.DiscoveryNodes = messaging.Select(Node).ToArray();
                    return new NightlyPreparedSuite(state, [NightlyChunkWorld.Chunk()]);
                },
                RunChunk = (suite, chunk) => launched.Add(PsValue.Str(PsValue.Prop(suite, "id")) + "/" + PsValue.Str(PsValue.Prop(chunk, "id"))),
                Complete = _ => { },
            }, ["antiphon", "messaging"], impact, [], [], "", null, "");
            return launched.ToArray();
        }

        // The same cases, one changed case in the impacted group: the executor runs exactly what COUNTS promised.
        var same = Launched([Group("g-split-1", "Fx.SplitTests", "Fx.SplitTests.Two", "Fx.SplitTests.One"),
                Group("g-split-2", "Fx.SplitTests", "Fx.SplitTests.Three"), Group("g-hit", "Fx.HitTests", "Fx.HitTests.Run", "Fx.HitTests.Added")],
            "Fx.MessagingTests.Send", "Fx.MessagingTests.Receive");
        same.ShouldBe(["antiphon/g-hit"]);
        same.Length.ShouldBe(planned);
        // A renamed group with the same cases is still carried; a re-split class and a changed classless suite run.
        Launched([Group("g-renamed", "Fx.SplitTests", "Fx.SplitTests.One", "Fx.SplitTests.Two"), Group("g-split-2", "Fx.SplitTests", "Fx.SplitTests.Three")],
            "Fx.MessagingTests.Send", "Fx.MessagingTests.Receive").ShouldBeEmpty();
        Launched([Group("g-split-1", "Fx.SplitTests", "Fx.SplitTests.One"), Group("g-split-2", "Fx.SplitTests", "Fx.SplitTests.Two", "Fx.SplitTests.Three")],
            "Fx.MessagingTests.Send").ShouldBe(["antiphon/g-split-1", "antiphon/g-split-2", "messaging/all"]);
        // Another suite's group with the same cases is not carried.
        RcImpactSelection.SelectChunks(impact, "tests/Antiphon.SessionRunner.Tests", [Group("g-split-2", "Fx.SplitTests", "Fx.SplitTests.Three")], [],
            "session-runner").Length.ShouldBe(1);
    }

    [Test]
    public void C6EA_The_Impact_executor_runs_every_chunk_but_the_skipped_ones_matched_by_cases()
    {
        using var world = new World();
        var restart = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Fx.HitTests"));
        restart.Code.ShouldBe(0, restart.Err);
        restart.Restart("skip").Select(Id).ShouldBe(["g-cold"]);

        var plan = RcImpactSelection.Plan(new RcImpactSelectionFile(Path.Combine(restart.Directory, QualificationRestart.SelectionFile)));
        object Chunk(string id, string cls, params string[] uids) => PsValue.Record(("id", id), ("classes", new object[] { cls }),
            ("nodes", uids.Select(uid => (object)PsValue.Record(("Uid", uid))).ToArray()));
        // CARD-2741: g-cold passed with the single case "g-cold". The same case under another id or namesake class is
        // carried; an added case, a chunk without its case list, a failed or unrun id and a prior failure all run.
        object[] chunks =
        [
            Chunk("g-fail", "Fx.RedTests", "g-fail"), Chunk("g-hit", "Fx.HitTests", "g-hit"), Chunk("g-moved", "Fx.ColdTests", "g-cold"),
            Chunk("g-never", "Fx.NeverTests", "g-never"), Chunk("g-grown", "Fx.ColdTests", "g-cold", "g-cold-2"), Chunk("g-unknown", "Fx.ColdTests"),
            Chunk("g-namesake", "Antiphon.Tests.Fx.ColdTests", "g-cold"),
        ];
        var kept = RcImpactSelection.SelectChunks(plan, "tests/Antiphon.Tests", chunks, new HashSet<string>(), "antiphon");
        kept.Select(chunk => PsValue.Str(PsValue.Prop(chunk, "id"))).ShouldBe(["g-fail", "g-hit", "g-never", "g-grown", "g-unknown"]);
        // Another suite's chunk with the same case is not skipped; a prior failure always runs.
        RcImpactSelection.SelectChunks(plan, "tests/Antiphon.SessionRunner.Tests", [Chunk("g-cold", "Fx.ColdTests", "g-cold")], new HashSet<string>(), "session-runner").Length.ShouldBe(1);
        RcImpactSelection.SelectChunks(plan, "tests/Antiphon.Tests", [Chunk("g-cold", "Fx.ColdTests", "g-cold")], new HashSet<string> { "g-cold" }, "antiphon").Length.ShouldBe(1);
    }

    [Test]
    public void C2301_Mixed_layout_selects_the_chunk_again()
    {
        using var world = new EvidenceWorld();
        var run = world.Run();
        world.Trx(run, "Passed");
        world.Alternate(run, "Failed", offset: 5);

        // The investigation's runnable layout, including its later XML times and mtime.
        // Before attribution, the competing results prove that the chunk is owed.
        var unbound = world.Plan(run);
        // The same result bytes, now referenced by the real, run-bound executed manifest.
        world.BindResult(run, world.AlternatePath(run), passed: false);
        var bound = world.Plan(run);

        var restartReasons = new[] { unbound, bound }.SelectMany(plan => plan.Restart("run"))
            .Select(row => row!["why"]!.GetValue<string>());
        restartReasons.ShouldBe(["unrun", "failed"], unbound.Out + bound.Out);
        AssertCredit(unbound, "unrun", "attempt-ambiguous");
        AssertCredit(bound, "failed", "current-failure", failure: "Read");

        var archived = Path.Combine(bound.Directory, QualificationRestart.SeedFile);
        var replay = world.Plan(null, seed: archived);
        replay.Restart("run").Single()!["why"]!.GetValue<string>().ShouldBe("failed");
        replay.Restart("skip").ShouldBeEmpty();
        var refreshed = world.Plan(run, seed: archived);
        AssertCredit(refreshed, "failed", "current-failure", failure: "Read");
        var wrong = world.Plan(world.Run(name: "different-stopped-run"), seed: archived);
        wrong.Code.ShouldBe(1);
        wrong.Err.ShouldContain("restart-seed-source-mismatch");
        File.Exists(Path.Combine(wrong.Directory, QualificationRestart.SelectionFile)).ShouldBeFalse();
    }

    [Test]
    [Arguments("equal-time-review", "unrun", "attempt-ambiguous", null)]
    [Arguments("fail-then-pass", "skip", "", null)]
    [Arguments("fail-then-pass-impacted", "impacted", "", null)]
    [Arguments("pass-then-crash", "unrun", "launch-incomplete", null)]
    [Arguments("terminal-timeout", "failed", "current-timeout", null)]
    [Arguments("racing-attempts", "unrun", "attempt-ambiguous", null)]
    [Arguments("read-drift", "unrun", "evidence-changed", null)]
    [Arguments("later-launch-with-carry", "unrun", "launch-without-current-trx", null)]
    [Arguments("incremental-before-append", "unrun", "incremental-result-not-journaled", null)]
    [Arguments("incremental-stale-row", "unrun", "incremental-result-not-journaled", null)]
    [Arguments("incremental-abnormal", "unrun", "incremental-result-not-journaled", null)]
    [Arguments("incremental-closed", "skip", "", null)]
    [Arguments("fresh-root-failure", "failed", "", "Read")]
    [Arguments("missing-discovery", "unrun", "discovery-unverified", null)]
    [Arguments("short-pass", "unrun", "short-trx", null)]
    [Arguments("short-failure", "failed", "current-failure", "Read")]
    [Arguments("carry-overridden", "failed", "current-failure", "Read")]
    [Arguments("carry-untouched", "carry", "", null)]
    [Arguments("explicit-skip", "skip", "", null)]
    public void C2301_Evidence_matrix(string variant, string decision, string reason, string? failure)
    {
        using var world = new EvidenceWorld();
        var run = world.Run(variant is "short-pass" or "short-failure" ? ["g-one", "g-two"]
            : variant == "missing-discovery" ? [] : ["g-one"], incremental: variant.StartsWith("incremental-", StringComparison.Ordinal));
        string? carry = null;
        var impacted = false;
        PlanResult plan;
        switch (variant)
        {
            case "equal-time-review":
                world.Trx(run, "Passed");
                world.Alternate(run, "Failed", offset: 0);
                break;
            case "fail-then-pass":
            case "fail-then-pass-impacted":
                world.Trx(run, "Failed");
                world.Alternate(run, "Passed", offset: 5);
                world.BindResult(run, world.AlternatePath(run), passed: true);
                impacted = variant == "fail-then-pass-impacted";
                break;
            case "pass-then-crash":
            case "terminal-timeout":
                world.Trx(run, "Passed");
                world.LaterLaunch(run, timeout: variant == "terminal-timeout");
                world.Active(run, variant == "terminal-timeout" ? "Idle" : "Active");
                break;
            case "racing-attempts":
                world.Trx(run, "Failed");
                world.Alternate(run, "Passed", offset: 0);
                break;
            case "read-drift":
                var changed = world.Trx(run, "Failed");
                var barrier = StoppedSeedFiles.ReadBarrier;
                var reached = false;
                try
                {
                    StoppedSeedFiles.ReadBarrier = path =>
                    {
                        if (!reached && path == changed)
                        {
                            reached = true;
                            File.AppendAllText(path, "\n");
                        }
                    };
                    plan = world.Plan(run);
                    reached.ShouldBeTrue("the stopped input changed inside the real evidence read");
                }
                finally { StoppedSeedFiles.ReadBarrier = barrier; }
                AssertCredit(plan, decision, reason, failure);
                try
                {
                    StoppedSeedFiles.ReadBarrier = path =>
                    {
                        if (path == changed && !File.Exists(world.AlternatePath(run))) world.Alternate(run, "Passed", offset: 5);
                    };
                    AssertCredit(world.Plan(run), decision, reason, failure);
                    File.Exists(world.AlternatePath(run)).ShouldBeTrue("the alternate entered the candidate set during the read");
                }
                finally { StoppedSeedFiles.ReadBarrier = barrier; }
                return;
            case "later-launch-with-carry":
                world.Trx(run, "Passed");
                world.LaterLaunch(run);
                carry = world.Carry();
                break;
            case "incremental-before-append":
            case "incremental-stale-row":
            case "incremental-abnormal":
            case "incremental-closed":
                AssertCredit(world.Incremental(run, variant), decision, reason, failure);
                return;
            case "fresh-root-failure":
                world.Trx(world.Run(name: "rc-earlier"), "Passed");
                world.Trx(Path.Combine(run, "diagnostic-copy"), "Failed", offset: 10);
                world.Trx(run, "Failed", offset: 5);
                break;
            case "missing-discovery":
                world.Trx(run, "Passed");
                break;
            case "short-pass":
                world.Trx(run, "Passed");
                AssertCredit(world.Plan(run), decision, reason, failure);
                var exact = world.Run(name: "rc-exact-count");
                var trx = world.Trx(exact, "Passed");
                var oneResult = File.ReadAllText(trx);
                AssertCredit(world.Plan(exact), "skip", "");
                File.WriteAllText(trx, oneResult.Replace("executed=\"1\"", "executed=\"3\"", StringComparison.Ordinal));
                AssertCredit(world.Plan(exact), decision, reason, failure);

                // Two executions of the same method are valid under distinct identities, but only when both were owed.
                const string definition = "<UnitTest id=\"g-two\"><TestMethod className=\"Fixture.ReaderTests\" name=\"Read\"/></UnitTest>";
                const string secondResult = "<UnitTestResult testId=\"g-two\" outcome=\"Passed\"/>";
                var twoResults = oneResult.Replace("</TestDefinitions>", definition + "</TestDefinitions>", StringComparison.Ordinal)
                    .Replace("</Results>", secondResult + "</Results>", StringComparison.Ordinal)
                    .Replace("total=\"1\" executed=\"1\"", "total=\"2\" executed=\"2\"", StringComparison.Ordinal);
                File.WriteAllText(trx, twoResults);
                AssertCredit(world.Plan(exact), decision, reason, failure);
                world.Run(["g-one", "g-two"], name: "rc-exact-count");
                AssertCredit(world.Plan(exact), "skip", "");
                File.WriteAllText(trx, twoResults.Replace("testId=\"g-two\"", "testId=\"g-one\"", StringComparison.Ordinal));
                AssertCredit(world.Plan(exact), "unrun", "trx-unreadable");
                return;
            case "short-failure":
                world.BindResult(run, world.Trx(run, "Failed"), passed: false);
                break;
            case "carry-overridden":
                carry = world.Carry();
                world.Trx(run, "Passed");
                world.Alternate(run, "Failed", offset: 5);
                world.BindResult(run, world.AlternatePath(run), passed: false);
                break;
            case "carry-untouched":
                carry = world.Carry();
                break;
            case "explicit-skip":
                world.Trx(run, "NotExecuted");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(variant), variant, "Unknown evidence case");
        }

        plan = world.Plan(run, carry, impacted);
        AssertCredit(plan, decision, reason, failure);
        if (variant == "carry-overridden")
        {
            var impact = RcImpactSelection.Plan(new RcImpactSelectionFile(Path.Combine(plan.Directory, QualificationRestart.SelectionFile)));
            var regrouped = PsValue.Record(("id", "g-regrouped"), ("classes", new object[] { EvidenceWorld.Class }));
            RcImpactSelection.SelectChunks(impact, "tests/Antiphon.Tests", [regrouped], [], "antiphon").ShouldBe([regrouped]);
        }
    }

    [Test]
    public void C2301_Review_cumulative_flags_do_not_reopen_finished_chunks()
    {
        AssertMasterBytes(MasterGolden("LegacyRc21"), publish: true);
    }

    [Test]
    [Arguments("summary", "failed", "current-timeout")]
    [Arguments("timing", "failed", "current-timeout")]
    [Arguments("both", "failed", "current-timeout")]
    [Arguments("foreign", "unrun", "attempt-ambiguous")]
    [Arguments("torn", "unrun", "attempt-ambiguous")]
    public void C2301_Review_green_trx_cannot_clear_terminal_timeout(string source, string decision, string reason)
    {
        using var world = new EvidenceWorld();
        var run = world.Run();
        var trx = world.Trx(run, "Passed");
        world.BindResult(run, trx, passed: true);
        if (source is "timing" or "both" or "foreign")
            world.Terminal(run, "antiphon", "g-one", timeout: true, foreign: source == "foreign");
        if (source is "summary" or "both" or "torn")
            world.Close(run, source == "torn", new { id = "antiphon", chunk = "g-one", timedOut = true, skipped = false, result = "FAIL", trx });
        var plan = world.Plan(run, world.Carry());
        AssertCredit(plan, decision, reason);
        var impact = RcImpactSelection.Plan(new RcImpactSelectionFile(Path.Combine(plan.Directory, QualificationRestart.SelectionFile)));
        var chunk = NightlyChunkWorld.Chunk("g-one", EvidenceWorld.Class);
        RcImpactSelection.SelectChunks(impact, "tests/Antiphon.Tests", [chunk], [], "antiphon").ShouldBe([chunk]);
    }

    [Test]
    public void C2301_Review_incremental_reentry_refuses_competing_failure()
    {
        using var world = new EvidenceWorld();
        var run = world.Run(incremental: true);
        AssertCredit(world.Incremental(run, "legacy-competition"), "unrun", "attempt-ambiguous");
    }

    [Test]
    [Arguments("before-seal")]
    [Arguments("remaining-work")]
    [Arguments("completed")]
    public void C2301_Incremental_reentry_uses_the_bound_candidate_logs(string stop)
    {
        using var world = new EvidenceWorld();
        world.ResumeCandidate(stop);
    }

    [Test]
    public void C2301_Review_command_and_methodless_failures_lead_impact_dispatch()
    {
        using var world = new EvidenceWorld();
        var run = world.Run();
        world.Terminal(run, "scripts", "all", timeout: false);
        world.Close(run, false, new { id = "scripts", chunk = "all", skipped = false, timedOut = false, exitCode = 1, result = "FAIL" });
        var plan = world.Plan(run);
        plan.Code.ShouldBe(0, plan.Err);
        plan.Restart("run").Select(Id).ShouldBe(["all", "g-one"], plan.Out);
        AssertSummary(plan, "COUNTS failed=1 unrun=1 impacted-passed=0 skipped-passed=0 carried=0",
            "EVIDENCE scripts/all verdict=FAILED reason=current-failure");
        var seedPath = Path.Combine(plan.Directory, QualificationRestart.SeedFile);
        var seed = StoppedSeedFiles.Read(seedPath, "");
        PsValue.AsArray(PsValue.Prop(seed, "failedTests")).ShouldBeEmpty();
        world.Plan(null, seed: seedPath).Restart("run").First()!["why"]!.GetValue<string>().ShouldBe("failed");
        var impact = RcImpactSelection.Plan(new RcImpactSelectionFile(Path.Combine(plan.Directory, QualificationRestart.SelectionFile)));
        using var fixture = new NightlyChunkWorld();
        var launched = new List<string>();
        NightlyDispatch.RunImpact(new NightlyRunState { Host = fixture.Host, LogRoot = fixture.LogRoot },
            new NightlyDispatchSteps
            {
                Prepare = (id, _) => new NightlyPreparedSuite(fixture.Suite(id, id != "scripts"),
                    [id == "scripts" ? NightlyChunkWorld.Chunk() : NightlyChunkWorld.Chunk("g-one", EvidenceWorld.Class)]),
                RunChunk = (_, chunk) => launched.Add(PsValue.Str(PsValue.Prop(chunk, "id"))),
                Complete = _ => { },
            }, ["antiphon", "scripts"], impact, [], [], "", seed, "");
        launched.ShouldBe(["all", "g-one"]);
    }

    [Test]
    public void C2301_Review_foreign_class_withholds_only_its_chunk()
    {
        using var world = new EvidenceWorld();
        var golden = MasterGolden("LegacyRc21");
        var run = world.Install(golden);
        var path = Path.Combine(run, "antiphon-g-passed.trx");
        File.WriteAllText(path, File.ReadAllText(path).Replace(EvidenceWorld.Class, "Other.ForeignTests", StringComparison.Ordinal));
        var result = world.Plan(run, Path.Combine(world.Root, "carry.json"),
            oldSha: golden["oldSha"]!.GetValue<string>(), newSha: golden["master"]!.GetValue<string>());
        result.Code.ShouldBe(0, result.Err);
        AssertSummary(result, "COUNTS failed=1 unrun=2 impacted-passed=1 skipped-passed=1 carried=1",
            "EVIDENCE antiphon/g-passed verdict=UNRUN reason=trx-class-unplanned");
        var owed = result.Restart("run").Single(row => Id(row) == "g-passed")!;
        owed["classes"]!.AsArray().Single()!.GetValue<string>().ShouldBe(EvidenceWorld.Class);
        result.Restart("run").First()!["why"]!.GetValue<string>().ShouldBe("failed");
    }

    [Test]
    public void C2301_Review_unavailable_marker_keeps_dispatching_without_stale_credit()
    {
        using var world = new EvidenceWorld();
        var run = world.Run();
        var trx = world.Trx(run, "Passed");
        var oldBytes = File.ReadAllBytes(trx);
        var marker = Path.Combine(run, "antiphon-g-one.chunk-attempt.json");
        Directory.CreateDirectory(marker);
        var native = FakeTestHost.NativePass(NightlyChunkWorld.Rows, NightlyChunkWorld.Nodes);
        using var fixture = new NightlyChunkWorld(launch => launch.Arguments.Contains("antiphon-g-one.trx")
            ? new NightlyLaunchResult { ExitCode = 1, Pid = 2, ChildrenExited = true, LogText = FakeTestHost.InvocationLog }
            : native(launch));
        var context = fixture.Context();
        var runner = new NightlySuiteRunner(new NightlyRunState
        {
            Host = fixture.Host, LogRoot = run, RepoRoot = context.RepoRoot, Policy = context.Policy, PolicyHash = context.PolicyHash,
            InvocationId = "rc-stopped", Sha = EvidenceWorld.OldSha, Profile = context.Profile, Attempt = "2", StartedAt = context.StartedAt,
            Platform = context.Platform, ProduceDiscovery = request => { fixture.Discoveries.Add(request); return null; },
        });
        var suite = new NightlyPreparedSuite(fixture.Suite(), [NightlyChunkWorld.Chunk("g-one"), NightlyChunkWorld.Chunk("g-next")]);
        runner.RunChunk(suite, suite.Chunks[0]);
        File.ReadAllBytes(trx).ShouldBe(oldBytes);
        Directory.Delete(marker);
        AssertCredit(world.Plan(run), "unrun", "attempt-ambiguous");
        runner.RunChunk(suite, suite.Chunks[1]);
        fixture.Launcher.Launches.Count.ShouldBe(2);
        File.Exists(Path.Combine(run, "antiphon-g-next.chunk-attempt.json")).ShouldBeTrue();
    }

    [Test]
    public void C2301_Ordinary_layout_matches_the_master_planner_bytes()
    {
        AssertMasterBytes(MasterGolden());
        AssertMasterBytes(MasterGolden("LegacyRc21"));
    }

    private static void AssertMasterBytes(JsonNode golden, bool publish = false)
    {
        using var world = new EvidenceWorld();
        var run = world.Install(golden);
        if (publish)
        {
            var scope = new TestPhasePublicationScope();
            var timing = Path.Combine(world.Root, "timing-abcdef21");
            var context = TestPhasePublication.Open(run, timing, "abcdef21", "2", "", golden["oldSha"]!.GetValue<string>(),
                "abcdef21", false, false, scope);
            context.Refused.ShouldBeFalse(context.Reason);
            try
            {
                foreach (var chunk in new[] { "g-failed", "g-passed", "g-impacted" })
                {
                    // Publication sees the cumulative flags *before* applying this chunk's exit.
                    var verdict = PsValue.Record(("ExitCode", chunk == "g-failed" ? 1 : 0), ("coverageComplete", true),
                        ("testsPassed", chunk == "g-failed"));
                    TestPhaseManifests.WriteExecuted(verdict, run, Path.Combine(run, "antiphon-" + chunk + ".trx"),
                        "antiphon", chunk, "abcdef21", "2", 60, context, scope).ShouldBeTrue();
                }
                TestPhasePublication.CompleteProjection(context, "failed", scope);
            }
            finally { TestPhasePublication.Close(context); }
            TestPhasePublication.ReadExecutedPrefix(run, timing, "").Complete.ShouldBeTrue();
        }
        var plan = world.Plan(run, Path.Combine(world.Root, "carry.json"),
            oldSha: golden["oldSha"]!.GetValue<string>(), newSha: golden["master"]!.GetValue<string>());
        plan.Code.ShouldBe(golden["exitCode"]!.GetValue<int>(), plan.Err);
        plan.Err.ShouldBe(golden["stderr"]!.GetValue<string>());

        var files = golden["files"]!.AsObject();
        var recordedSeed = files[QualificationRestart.SeedFile]!.GetValue<string>();
        var expectedEnvelope = JsonNode.Parse(recordedSeed)!;
        var recordedStamp = expectedEnvelope["createdAtUtc"]!.GetValue<string>();
        var recordedHash = expectedEnvelope["contentHash"]!.GetValue<string>();
        string ContentHash() => StoppedSeedFiles.ContentHash(NightlyJson.ParseText(expectedEnvelope.ToJsonString(), 1024, true));
        ContentHash().ShouldBe(recordedHash, "the recorded master envelope pins the hash algorithm");

        var seedBytes = File.ReadAllBytes(Path.Combine(plan.Directory, QualificationRestart.SeedFile));
        var actualStamp = JsonNode.Parse(seedBytes)!["createdAtUtc"]!.GetValue<string>();
        DateTime.TryParseExact(actualStamp, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var utc)
            .ShouldBeTrue("the exporter writes the live clock as a round-trip timestamp");
        utc.Kind.ShouldBe(DateTimeKind.Utc);
        expectedEnvelope["createdAtUtc"] = actualStamp;
        // The recorded master bytes end lines in LF. The seed, selection and carry come from System.Text.Json's indented
        // writers, which end lines with Environment.NewLine, so on Windows they are compared with CRLF. The summary is
        // written with "\n" on every platform and is compared as recorded.
        static string NativeLines(string text) => text.Replace("\n", Environment.NewLine, StringComparison.Ordinal);
        var expectedSeed = Encoding.UTF8.GetBytes(NativeLines(recordedSeed.Replace(recordedStamp, actualStamp, StringComparison.Ordinal)
            .Replace(recordedHash, ContentHash(), StringComparison.Ordinal)));
        seedBytes.ShouldBe(expectedSeed, QualificationRestart.SeedFile);

        var recordedDigest = Digest(Encoding.UTF8.GetBytes(recordedSeed));
        var expectedDigest = Digest(expectedSeed);
        var capturedOutput = golden["output"]!.GetValue<string>();
        string Rebind(string bytes) => bytes.Replace(capturedOutput + "/", plan.Directory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            .Replace(recordedDigest, expectedDigest, StringComparison.Ordinal);

        Encoding.UTF8.GetBytes(plan.Out).ShouldBe(Encoding.UTF8.GetBytes(Rebind(golden["stdout"]!.GetValue<string>())), "stdout");
        File.ReadAllBytes(Path.Combine(plan.Directory, QualificationRestart.SummaryFile))
            .ShouldBe(Encoding.UTF8.GetBytes(Rebind(files[QualificationRestart.SummaryFile]!.GetValue<string>())), QualificationRestart.SummaryFile);
        foreach (var name in new[] { QualificationRestart.SelectionFile, QualificationRestart.CarryFile })
            File.ReadAllBytes(Path.Combine(plan.Directory, name)).ShouldBe(Encoding.UTF8.GetBytes(NativeLines(Rebind(files[name]!.GetValue<string>()))), name);
    }

    [Test]
    public void C2301_Legacy_seed_without_raw_run_reopens_pass_and_carry()
    {
        using var world = new EvidenceWorld();
        var golden = MasterGolden();
        var seedPath = Path.Combine(world.Root, "legacy-seed.json");
        File.WriteAllText(seedPath, golden["files"]![QualificationRestart.SeedFile]!.GetValue<string>());
        File.WriteAllText(Path.Combine(world.Root, "impact.json"), golden["inputs"]!["impact.json"]!.GetValue<string>());
        var carryPath = Path.Combine(world.Root, "carry.json");
        File.WriteAllText(carryPath, golden["inputs"]!["carry.json"]!.GetValue<string>());
        var plan = world.Plan(null, carryPath, oldSha: golden["oldSha"]!.GetValue<string>(),
            newSha: golden["master"]!.GetValue<string>(), seed: seedPath);

        plan.Code.ShouldBe(0, plan.Err);
        plan.Restart("run").Select(row => (Id(row), row!["why"]!.GetValue<string>()))
            .ShouldBe([("g-failed", "failed"), ("g-passed", "unrun"), ("g-carried", "unrun")], plan.Out);
        plan.Restart("skip").ShouldBeEmpty();
        plan.Carry()["chunks"]!.AsArray().ShouldBeEmpty();
        // CARD-2741: a seed alone names no planned cases, so the carry entry matches no chunk.
        AssertSummary(plan, "COUNTS failed=1 unrun=2 impacted-passed=0 skipped-passed=0 carried=0",
            "EVIDENCE antiphon/g-passed verdict=UNRUN reason=seed-credit-unverified");
    }

    private static JsonNode MasterGolden(string fixture = "Master")
    {
        using var stream = typeof(QualificationRestartTests).Assembly.GetManifestResourceStream($"C2301.RestartPlanner.{fixture}.json")!;
        return JsonNode.Parse(stream)!;
    }

    private static void AssertCredit(PlanResult plan, string decision, string reason, string? failure = null)
    {
        plan.Code.ShouldBe(0, plan.Err);
        var selected = plan.Restart("run");
        var skipped = plan.Restart("skip");
        var credit = decision is "skip" or "carry";
        if (credit)
        {
            selected.ShouldBeEmpty(plan.Out);
            skipped.Select(Id).ShouldBe(["g-one"], plan.Out);
            skipped[0]!["passedSha"]!.GetValue<string>().ShouldBe(decision == "carry" ? EvidenceWorld.CarrySha : EvidenceWorld.OldSha);
        }
        else
        {
            selected.Select(Id).ShouldBe(["g-one"], plan.Out);
            selected[0]!["why"]!.GetValue<string>().ShouldBe(decision, plan.Out);
            skipped.ShouldBeEmpty(plan.Out);
        }
        JsonNode.DeepEquals(plan.Carry()["chunks"], skipped).ShouldBeTrue("carry must agree with the restart skip rows");
        var counts = $"COUNTS failed={Count("failed")} unrun={Count("unrun")} impacted-passed={Count("impacted")} skipped-passed={(credit ? 1 : 0)} carried={Count("carry")}";
        var evidence = $"EVIDENCE antiphon/g-one verdict={decision.ToUpperInvariant()} reason={reason}";
        AssertSummary(plan, counts, reason.Length == 0 ? [] : [evidence]);
        var seed = StoppedSeedFiles.Read(Path.Combine(plan.Directory, QualificationRestart.SeedFile), "");
        var methods = PsValue.AsArray(PsValue.Prop(seed, "failedTests"))
            .Select(row => (PsValue.Str(PsValue.Prop(row, "chunk")), PsValue.Str(PsValue.Prop(row, "className")), PsValue.Str(PsValue.Prop(row, "method"))));
        methods.ShouldBe(failure is null ? [] : [("g-one", EvidenceWorld.Class, failure)], plan.Out);

        int Count(string why) => why == decision ? 1 : 0;
    }

    private static void AssertSummary(PlanResult plan, string counts, params string[] reasons)
    {
        foreach (var text in new[] { plan.Out, File.ReadAllText(Path.Combine(plan.Directory, QualificationRestart.SummaryFile)) })
        {
            var lines = text.ReplaceLineEndings().Split(Environment.NewLine);
            lines[1].ShouldBe(counts, text);
            lines.Where(line => line.StartsWith("EVIDENCE ", StringComparison.Ordinal)).ShouldBe(reasons, text);
            lines.Skip(2).Take(reasons.Length).ShouldBe(reasons, text);
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // g-fail failed, g-hit and g-cold passed, g-never never started.
    private static readonly (string Chunk, string Class, string? Outcome)[] Standard =
    [
        ("g-fail", "Fx.RedTests", "Failed"), ("g-hit", "Fx.HitTests", "Passed"), ("g-cold", "Fx.ColdTests", "Passed"), ("g-never", "Fx.NeverTests", null),
    ];

    private static string Id(JsonNode? row) => row!["chunk"]!.GetValue<string>();

    private sealed record PlanResult(int Code, string Out, string Err, string Directory)
    {
        public JsonArray Restart(string list) =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(Directory, QualificationRestart.SelectionFile)))!["restart"]![list]!.AsArray();

        public JsonObject Carry() => JsonNode.Parse(File.ReadAllText(Path.Combine(Directory, QualificationRestart.CarryFile)))!.AsObject();
    }

    private sealed class EvidenceWorld : IDisposable
    {
        private const string Candidate = "rc-fixture";
        private const string RunId = "rc-stopped";
        private const string Chunk = "g-one";
        private const string Suite = "antiphon";
        private const string Attempt = "2";
        private const string PlanFile = "groups-planned-antiphon.json";
        private const string TrxFile = "antiphon-g-one.trx";
        private static readonly DateTime Started = new(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        public static readonly string OldSha = new('a', 40);
        private static readonly string NewSha = new('b', 40);
        public static readonly string CarrySha = new('c', 40);
        public const string Class = "Fixture.ReaderTests";

        public string Root { get; } = Directory.CreateTempSubdirectory("c2301-").FullName;
        private string Impact => Path.Combine(Root, "impact.json");
        private int plans;

        public string Run(string[]? planned = null, string name = RunId, bool incremental = false)
        {
            var path = incremental
                ? Path.Combine(Root, "candidates", Candidate, "attempts", name, "incremental-tests-2")
                : Path.Combine(Root, name);
            var run = Directory.CreateDirectory(path).FullName;
            WriteJson(Path.Combine(run, "owner.json"), new { runId = name, candidateId = Candidate, sha = OldSha, startedAt = Stamp(Started) });
            WriteJson(Path.Combine(run, PlanFile), new
            {
                version = 1, runId = name, attempt = Attempt, suite = Suite, sourceDigest = OldSha,
                groups = new[] { new { chunk = Chunk, classes = new[] { Class }, plannedTestIds = planned ?? [Chunk] } },
            });
            return run;
        }

        public string Trx(string directory, string outcome, int offset = 0)
        {
            Directory.CreateDirectory(directory);
            var start = Started.AddMinutes(offset);
            var finish = start.AddMinutes(1);
            var path = Path.Combine(directory, TrxFile);
            var summary = outcome == "Failed" ? "Failed" : "Completed";
            var executed = outcome == "NotExecuted" ? 0 : 1;
            File.WriteAllText(path, $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                <Times start="{Stamp(start)}" finish="{Stamp(finish)}"/>
                <ResultSummary outcome="{summary}"><Counters total="1" executed="{executed}"/></ResultSummary>
                <TestDefinitions><UnitTest id="{Chunk}"><TestMethod className="{Class}" name="Read"/></UnitTest></TestDefinitions>
                <Results><UnitTestResult testId="{Chunk}" outcome="{outcome}"/></Results></TestRun>
                """);
            File.SetLastWriteTimeUtc(path, finish);
            return path;
        }

        private static string AlternateDirectory(string run) => Path.Combine(run, ".watch-qual-verdicts", "9b71223166e443f29ab85bfd8e54b7b0");

        public string AlternatePath(string run) => Path.Combine(AlternateDirectory(run), TrxFile);

        public void Alternate(string run, string outcome, int offset) => Trx(AlternateDirectory(run), outcome, offset);

        public void BindResult(string run, string trx, bool passed)
        {
            var scope = new TestPhasePublicationScope();
            var context = TestPhasePublication.Open(run, "", RunId, Attempt, Suite, OldSha, RunId, false, false, scope);
            context.Refused.ShouldBeFalse(context.Reason);
            try
            {
                var verdict = PsValue.Record(("ExitCode", passed ? 0 : 1), ("coverageComplete", true), ("testsPassed", passed));
                TestPhaseManifests.WriteExecuted(verdict, run, trx, Suite, Chunk, RunId, Attempt, 60, context, scope)
                    .ShouldBeTrue("the real manifest writer must bind the chosen TRX");
                TestPhasePublication.CompleteProjection(context, passed ? "passed" : "failed", scope);
            }
            finally { TestPhasePublication.Close(context); }
            var prefix = TestPhasePublication.ReadExecutedPrefix(run, "", "");
            prefix.Complete.ShouldBeTrue(prefix.Reason);
            prefix.Chunks.ShouldContain(Chunk);
        }

        public void LaterLaunch(string run, bool timeout = false)
        {
            // Preserve the investigation's later launch timing record and the previous root TRX.
            WriteJson(Path.Combine(run, "antiphon-g-one.timing.json"), new
            {
                suite = Suite, chunk = Chunk, runId = RunId, attempt = Attempt, startedAt = Stamp(Started.AddMinutes(5)),
                lastPhase = timeout ? "timeout" : "run", lastPhaseUtc = Stamp(Started.AddMinutes(6)),
                why = timeout ? "timeout" : "", trx = Path.Combine(run, TrxFile),
            });
        }

        public void Terminal(string run, string suite, string chunk, bool timeout, bool foreign = false)
        {
            QualificationTiming.Update(new ChunkTimingUpdate
            {
                LogRoot = run, Suite = suite, Chunk = chunk, RunId = RunId, Attempt = Attempt,
                TimingRoot = foreign ? Path.Combine(Root, "timing-other") : "",
                StartedAt = Stamp(Started), LastPhase = timeout ? "timeout" : "complete",
                Why = timeout ? "completed-but-hung" : "script-failed", Terminal = true,
                TrxPath = timeout ? Path.Combine(run, TrxFile) : "",
            }, Started.AddMinutes(2));
            File.Exists(Path.Combine(run, suite + "-" + chunk + ".timing.json")).ShouldBeTrue();
        }

        public void Close(string run, bool torn, params object[] suites)
        {
            var text = System.Text.Json.JsonSerializer.Serialize(new
            {
                startedAt = Stamp(Started), completedAt = Stamp(Started.AddMinutes(3)), sha = OldSha, runId = RunId,
                selection = new { mode = "Full" }, timingRoot = "", timingChunks = Array.Empty<object>(), outcome = "TESTS", suites,
            });
            File.WriteAllText(Path.Combine(run, "summary.json"), torn ? text[..^3] : text);
        }

        public void Active(string run, string state)
        {
            WriteJson(Path.Combine(run, "groups-planned-index.json"), new
            {
                version = 1, runId = RunId, attempt = Attempt,
                suites = new[] { new { suite = Suite, file = PlanFile, sourceDigest = OldSha } },
            });
            QualificationHeartbeat.WriteActiveChunkIdentity(run, Suite, Chunk, RunId, Attempt).Written.ShouldBeTrue();
            if (state == "Idle")
                QualificationHeartbeat.WriteActiveChunkIdentity(run, Suite, Chunk, RunId, Attempt, state).Written.ShouldBeTrue();
        }

        public string Carry()
        {
            var carry = Path.Combine(Root, "carry.json");
            WriteJson(carry, new
            {
                format = QualificationRestart.CarryFormat, sha = OldSha, sourceRunId = "rc-earlier",
                chunks = new[] { new { suite = Suite, chunk = "g-earlier", classes = new[] { Class }, passedSha = CarrySha, cases = RcImpactSelection.CaseDigest([Chunk]) } },
            });
            return carry;
        }

        private static RcPlannedChunk NativeChunk() => new()
        {
            Id = Suite + "/" + Chunk, Suite = Suite, Project = "tests/Antiphon.Tests/Antiphon.Tests.csproj",
            Classes = [Class], Cases = [Chunk], ContentDigest = new('d', 64),
        };

        private NightlyRunOptions BindCandidate(string run, string timing)
        {
            var checkout = Path.Combine(Root, "checkout");
            using var repo = new Repository(Repository.Init(checkout));
            var author = new Signature("Fixture", "fixture@example.invalid", Started);
            var sha = repo.Commit("fixture", author, author, new CommitOptions { AllowEmptyCommit = true }).Sha;
            var dir = Directory.CreateDirectory(RcIncrementalCut.IncrementalRoot(Root)).FullName;
            var approval = Path.Combine(dir, "approval.json");
            WriteJson(approval, new
            {
                format = RcIncrementalCut.ApprovalFormat, replayVerdictDigest = new string('a', 64),
                selectorHash = RcIncrementalCut.SelectorHash, trustPolicyHash = "absent", shadowRunIds = new[] { "one", "two" },
            });
            WriteJson(Path.Combine(dir, "last-full-sweep.json"), new { completedUtc = Stamp(Started.AddHours(-1)) });
            var inventoryPath = Path.Combine(dir, "inventory.json");
            var inventoryDigest = RcChunkReceipt.Seal(inventoryPath, sha, 1, []);
            var owed = new Dictionary<string, string>();
            var owedDigest = RcComparisonBaseline.OwedDigest(owed);
            WriteJson(Path.Combine(dir, "comparison.json"), new { sha, inventoryPath, inventoryDigest, owed, owedDigest });
            return RcIncrementalCut.BindTests(new NightlyTestsOptions
            {
                ReleaseRoot = Root, CandidateId = Candidate, LogRoot = run, TimingRoot = timing, ExpectedSha = sha,
                RunId = RunId, Attempt = 2, RequestedSelectionMode = "Incremental",
                SelectionAttemptPath = Path.Combine(Path.GetDirectoryName(run)!, "selection-attempt.json"),
                IncrementalApprovalDigest = Digest(File.ReadAllBytes(approval)), IncrementalBaselineSha = sha,
                IncrementalInventoryPath = inventoryPath, IncrementalInventoryDigest = inventoryDigest, IncrementalOwedDigest = owedDigest,
            }, checkout, sha, "rc", "windows", Started);
        }

        public void ResumeCandidate(string stop)
        {
            var candidate = ReleaseGateCredit.CandidateRoot(Root, Candidate);
            var run = Directory.CreateDirectory(Path.Combine(candidate, "attempts", RunId, "incremental-tests-" + Attempt)).FullName;
            var timing = NightlyPaths.TimingRoot("", Path.Combine(candidate, "logs"), RunId);
            var options = BindCandidate(run, timing);
            var sha = options.ExpectedSha;
            // NightlyTests writes no owner for Incremental. Only the timing directory gets the native plan.
            var nodes = new[] { new PlainObject(("ClassName", Class), ("Type", "ReaderTests"), ("Method", "Read"), ("Uid", Chunk)) };
            TestPhaseManifests.WritePlanned(new TestPhasePlannedRequest
            {
                LogRoot = run, RunId = RunId, Attempt = Attempt, Suite = Suite, SourceDigest = sha, DiscoveryNodes = nodes,
                Groups = new[] { new PlainObject(("id", Chunk), ("classes", new[] { Class }), ("nodes", nodes)) },
            }, new TestPhasePublicationScope { QualificationTimingRoot = timing });
            var native = NativeChunk();
            var remaining = new RcPlannedChunk { Id = "scripts/all" };
            RcPlannedChunk[] roster = stop == "remaining-work" ? [native, remaining] : [native];
            var ledger = Path.Combine(run, "rc-chunk-receipts.json");
            var trx = Trx(run, "Passed");
            var trxDigest = Digest(File.ReadAllBytes(trx));
            QualificationTiming.Update(new ChunkTimingUpdate
            {
                LogRoot = run, TimingRoot = timing, RunId = RunId, Attempt = Attempt, Suite = Suite, Chunk = Chunk,
                TrxPath = trx, StartedAt = Stamp(Started), CompletedAt = Stamp(Started.AddMinutes(2)), LastPhase = "complete", Terminal = true,
            }, Started.AddMinutes(2));
            RcIncrementalExecution Execute(Func<RcPlannedChunk, IDictionary> launch) =>
                RcIncrementalCut.Execute(options, roster, run, launch, "windows");
            IDictionary First(RcPlannedChunk chunk) => chunk == native ? new OrderedDictionary
            {
                ["result"] = "pass", ["runId"] = RunId, ["attempt"] = Attempt, ["exitCode"] = 0,
                ["skipped"] = false, ["trx"] = trx, ["trxDigest"] = trxDigest,
            } : throw new InvalidOperationException("stopped after first append");
            if (stop == "remaining-work")
                Should.Throw<InvalidOperationException>(() => Execute(First)).Message.ShouldBe("stopped after first append");
            else
            {
                Execute(First).AllGreen.ShouldBeTrue();
                if (stop == "before-seal") File.Delete(ledger); // Snapshot after the last append, before ledger publication.
                else WriteJson(Path.Combine(run, "summary.json"), new
                {
                    startedAt = Stamp(Started), completedAt = Stamp(Started.AddMinutes(3)), sha, runId = RunId,
                    selection = new { attempt = Attempt }, timingRoot = timing, timingChunks = Array.Empty<object>(),
                    outcome = "SUCCESS", suites = new[] { new { id = Suite, chunk = Chunk, result = "pass", trx, trxDigest } },
                });
            }
            var resumed = Execute(chunk =>
            {
                chunk.ShouldBe(remaining, "a journaled pass must not launch again");
                return new OrderedDictionary { ["result"] = "pass", ["exitCode"] = 0 };
            });
            resumed.AllGreen.ShouldBeTrue(resumed.Refusal);
            resumed.Launched.ShouldBe(stop == "remaining-work" ? new[] { remaining.Id } : Array.Empty<string>());
            if (stop == "remaining-work") return;

            var sealedBytes = File.ReadAllBytes(ledger);
            RcIncrementalExecution Reenter() => Execute(_ => throw new InvalidOperationException("relaunched a sealed chunk"));
            var foreign = Directory.CreateDirectory(Path.Combine(Root, "candidates", "other", "logs", "timing-" + RunId)).FullName;
            options.TimingRoot = foreign;
            Should.Throw<NightlyRefusal>(() => Reenter()).Message.ShouldBe(stop == "completed" ? "seed-timing-conflict" : "seed-timing-outside");
            options.TimingRoot = timing;
            Alternate(run, "Failed", 1);
            var competing = Reenter();
            competing.AllGreen.ShouldBeFalse();
            competing.Refusal.ShouldBe("incremental-ledger-closed:" + native.Id);
            File.ReadAllBytes(ledger).ShouldBe(sealedBytes);
        }

        public PlanResult Incremental(string run, string variant)
        {
            var roster = NativeChunk();
            var inventory = Path.Combine(Root, "inventory.json");
            var options = new NightlyRunOptions
            {
                RunId = RunId, Attempt = 2, RequestedSelectionMode = "Incremental", SelectionMode = "Full",
                ExpectedSha = OldSha, Profile = "rc", IncrementalBaselineSha = OldSha, IncrementalInventoryPath = inventory,
                IncrementalInventoryDigest = RcChunkReceipt.Seal(inventory, OldSha, 1, []),
                IncrementalOwedDigest = RcComparisonBaseline.OwedDigest(new Dictionary<string, string>()),
            };
            var journal = Path.Combine(run, "incremental-launches.jsonl");
            if (variant == "legacy-competition")
            {
                var trx = Trx(run, "Passed");
                var first = RcIncrementalCut.Execute(options, [roster], run, _ => new OrderedDictionary
                {
                    ["result"] = "pass", ["runId"] = RunId, ["attempt"] = Attempt, ["exitCode"] = 0,
                    ["skipped"] = false, ["trx"] = trx, ["trxDigest"] = Digest(File.ReadAllBytes(trx)),
                }, "windows");
                first.AllGreen.ShouldBeTrue(first.Refusal);
                AssertCredit(Plan(run), "skip", "");
                RcIncrementalExecution Resume() => RcIncrementalCut.Execute(options, [roster], run,
                    _ => throw new InvalidOperationException("relaunched a sealed chunk"), "windows");
                Resume().AllGreen.ShouldBeTrue();
                Alternate(run, "Failed", 5);
                var competing = Plan(run);
                var refused = Resume();
                refused.Refusal.ShouldBe("incremental-ledger-closed:" + roster.Id);
                refused.AllGreen.ShouldBeFalse();
                return competing;
            }
            var offset = 0;
            var clock = new FakeTimeProvider(Started);
            var native = FakeTestHost.NativePass([new NightlyTrxRow(Chunk, Class, "Read")],
                [new NightlyTestNode(Chunk, "ReaderTests", "Read", "Fixture")]);
            using var chunkWorld = new NightlyChunkWorld(launch =>
            {
                var result = native(launch);
                Trx(run, "Passed", offset);
                clock.Advance(TimeSpan.FromMinutes(2));
                return result;
            });
            var context = chunkWorld.Context();
            context.Host = chunkWorld.Fixture.Host(launcher: chunkWorld.Launcher, clock: clock);
            context.LogRoot = run;
            context.StartedAt = Started;
            context.TimingRoot = "";
            context.PhaseTimingDirectory = "";
            context.InvocationId = RunId;
            context.Attempt = Attempt;
            context.ChunkReceiptVersion = RcChunkReceipt.Version;
            IDictionary Launch(int minutes)
            {
                offset = minutes;
                clock.SetUtcNow(Started.AddMinutes(minutes));
                var outcome = NightlyChunkRunner.Run(context, chunkWorld.Suite(), NightlyChunkWorld.Chunk(Chunk, Class));
                outcome.Error.ShouldBeNull();
                var receipt = outcome.Row!;
                PsValue.Str(receipt["result"]).ShouldBe("pass");
                var marker = JsonNode.Parse(File.ReadAllText(Path.Combine(run, Suite + "-" + Chunk + ".chunk-attempt.json")))!;
                marker["outcome"]!.GetValue<string>().ShouldBe("passed");
                receipt["launchId"] = marker["launchId"]!.GetValue<string>();
                receipt["launchTrxDigest"] = marker["trxDigest"]!.GetValue<string>();
                return receipt;
            }
            if (variant == "incremental-stale-row")
            {
                var secondChunk = new RcPlannedChunk { Id = "scripts/final-chunk" };
                RcPlannedChunk[] entries = [roster, secondChunk];
                var interruptedAfterAppend = Should.Throw<InvalidOperationException>(() =>
                    RcIncrementalCut.Execute(options, entries, run, chunk =>
                        chunk.Id == roster.Id ? Launch(0) : throw new InvalidOperationException("before ledger seal"), "windows"));
                interruptedAfterAppend.Message.ShouldBe("before ledger seal");
                var ledger = Path.Combine(run, "rc-chunk-receipts.json");
                File.Exists(ledger).ShouldBeFalse();
                File.ReadLines(journal).Count().ShouldBe(1);
                var oldJournal = File.ReadAllBytes(journal);
                Launch(5);
                File.ReadAllBytes(journal).ShouldBe(oldJournal, "the retained journal precedes the second generation");
                var stale = Plan(run);
                var repaired = RcIncrementalCut.Execute(options, entries, run, chunk => chunk.Id == roster.Id
                    ? Launch(10) : new OrderedDictionary { ["result"] = "pass", ["exitCode"] = 0 }, "windows");
                repaired.Launched.ShouldBe([roster.Id, secondChunk.Id], repaired.Refusal);
                File.ReadLines(journal).Count().ShouldBe(3);
                AssertCredit(Plan(run), "skip", "");
                var reused = RcIncrementalCut.Execute(options, entries, run, _ => throw new InvalidOperationException("duplicate launch"), "windows");
                reused.AllGreen.ShouldBeTrue(reused.Refusal);
                reused.Launched.ShouldBeEmpty();

                var sealedLedger = File.ReadAllBytes(ledger);
                Launch(15);
                var closed = RcIncrementalCut.Execute(options, entries, run,
                    _ => throw new InvalidOperationException("launched into a sealed attempt"), "windows");
                closed.Refusal.ShouldBe("incremental-ledger-closed:" + roster.Id);
                File.ReadAllBytes(ledger).ShouldBe(sealedLedger);
                return stale;
            }

            const string interrupted = "fixture stopped before Incremental journal append";
            var crash = Should.Throw<InvalidOperationException>(() => RcIncrementalCut.Execute(options, [roster], run, _ =>
            {
                Launch(0);
                throw new InvalidOperationException(interrupted);
            }, "windows"));
            crash.Message.ShouldBe(interrupted);
            File.Exists(journal).ShouldBeFalse();

            PlanResult? beforeAppend = null;
            var second = RcIncrementalCut.Execute(options, [roster], run, _ =>
            {
                var receipt = Launch(5);
                File.Exists(journal).ShouldBeFalse();
                beforeAppend = Plan(run);
                return receipt;
            }, "windows");
            second.Launched.ShouldBe([roster.Id], second.Refusal);
            second.AllGreen.ShouldBeTrue(second.Refusal);
            File.ReadLines(journal).Count().ShouldBe(1);
            if (variant == "incremental-before-append") return beforeAppend!;
            if (variant == "incremental-abnormal")
            {
                var entry = JsonNode.Parse(File.ReadAllText(journal))!;
                entry["exitCode"] = 7;
                entry["processExitTolerated"] = true;
                File.WriteAllText(journal, entry.ToJsonString() + "\n");
                return Plan(run);
            }
            var credited = Plan(run);
            var markerPath = Path.Combine(run, Suite + "-" + Chunk + ".chunk-attempt.json");
            var sealedBytes = File.ReadAllBytes(markerPath);
            var changed = JsonNode.Parse(sealedBytes)!;
            changed["sourceSha"] = new string('e', 40);
            File.WriteAllText(markerPath, changed.ToJsonString());
            AssertCredit(Plan(run), "unrun", "attempt-ambiguous");
            changed = JsonNode.Parse(sealedBytes)!;
            changed["baselineDigest"] = changed["trxDigest"]!.GetValue<string>();
            File.WriteAllText(markerPath, changed.ToJsonString());
            AssertCredit(Plan(run), "unrun", "attempt-ambiguous");
            return credited;
        }

        public string Install(JsonNode golden)
        {
            var mtime = DateTime.Parse(golden["inputMtime"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            foreach (var (name, contents) in golden["inputs"]!.AsObject())
            {
                var path = Path.Combine(Root, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var text = contents!.GetValue<string>();
                // The archived input used a short class name. Today's pass names the same full
                // class as the manifest. Keep all four original output byte assertions below.
                if (name == "carry.json") text = text.Replace("\"CarryTests\"", "\"Fixture.CarryTests\"", StringComparison.Ordinal);
                File.WriteAllText(path, text);
                File.SetLastWriteTimeUtc(path, mtime);
            }
            return Path.Combine(Root, golden["runDirectory"]?.GetValue<string>() ?? "run");
        }

        public PlanResult Plan(string? run, string? carry = null, bool impacted = false, string? oldSha = null, string? newSha = null, string? seed = null)
        {
            oldSha ??= OldSha;
            newSha ??= NewSha;
            if (!File.Exists(Impact))
                WriteJson(Impact, new
                {
                    ok = true, mode = "release-uncapped", schema = 1, complete = true,
                    classes = impacted ? new[] { new { @class = Class, project = "tests/Antiphon.Tests" } } : [],
                    filters = Array.Empty<object>(), owed = Array.Empty<object>(),
                });
            var directory = Path.Combine(Root, "plan-" + ++plans);
            List<string> args = ["--old-sha", oldSha, "--new-sha", newSha, "--repo", Root, "--impacted", Impact, "--output-directory", directory];
            if (run != null) args.AddRange(["--stopped-run-directory", run]);
            if (seed != null) args.AddRange(["--seed", seed]);
            if (carry != null) args.AddRange(["--carry", carry]);
            using var stdout = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
            using var stderr = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
            var code = QualificationRestart.Run(args, stdout, stderr, (_, argv) => argv switch
            {
                ["rev-parse", "--verify", "--quiet", var revision] when revision == oldSha + "^{commit}" => new NightlyGitResult(0, oldSha),
                ["rev-parse", "--verify", "--quiet", var revision] when revision == newSha + "^{commit}" => new NightlyGitResult(0, newSha),
                ["merge-base", "--is-ancestor", var before, var after] when before == oldSha && after == newSha => new NightlyGitResult(0, ""),
                _ => throw new InvalidOperationException("Unexpected planner git request: " + string.Join(' ', argv)),
            }, (_, _, _, _) =>
            {
                // These exporter fixtures have no release store. Supply independent proof
                // for finished groups and the prior pass. C2607 exercises the real store.
                var golden = oldSha != OldSha;
                var pass = new RcRestartChunk
                {
                    Suite = Suite, Chunk = "g-earlier", Cases = RcImpactSelection.CaseDigest([golden ? "g-carried" : Chunk]),
                    Classes = [golden ? "Fixture.CarryTests" : Class],
                    PassedSha = golden ? "c2f2de21ba9a821879fe351324479b4865906bd9" : CarrySha,
                };
                return new("rc-earlier", new Dictionary<(string, string), RcRestartChunk> { [(Suite, pass.Cases)] = pass }, (_, _, _) => { });
            });
            return new PlanResult(code, stdout.ToString(), stderr.ToString(), directory);
        }

        private static void WriteJson(string path, object value) => File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(value));

        private static string Stamp(DateTime value) => value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        public void Dispose() => ReadOnlyDirectory.Delete(Root);
    }

    private sealed class World : IDisposable
    {
        private readonly DateTime now = DateTime.UtcNow;

        private readonly NightlyGit? simulatedGit;
        private readonly Dictionary<string, QualificationRestart.PassProof> retained = new();

        public World(bool simulated = false)
        {
            Root = Path.Combine(Path.GetTempPath(), "qr-" + Guid.NewGuid().ToString("N"));
            Repo = Directory.CreateDirectory(Path.Combine(Root, "repo")).FullName;
            if (simulated)
            {
                (A, B, C, D) = (new string('a', 40), new string('b', 40), new string('c', 40), new string('d', 40));
                simulatedGit = (_, args) => args[0] switch
                {
                    "rev-parse" => new(0, args[^1][..40]),
                    "merge-base" => new(args.Contains(C) ? 1 : 0, ""),
                    _ => throw new InvalidOperationException(args[0]),
                };
                return;
            }
            Git("init", "-q", "-b", "main");
            A = Commit("a");
            B = Commit("b");
            D = Commit("d");
            Git("checkout", "-q", "-b", "side", A);
            C = Commit("c");
        }

        public string Root { get; }

        public string Repo { get; }

        public string A { get; }

        public string B { get; }

        public string C { get; }

        public string D { get; }

        /// <summary>A stopped run of the antiphon suite pinned at sha: one chunk per row, a TRX when the chunk ran (Outcome).</summary>
        public string StoppedRun(string name, string sha, params (string Chunk, string Class, string? Outcome)[] chunks)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Root, "runs", name)).FullName;
            var started = now.AddHours(-2);
            var groups = new JsonArray(chunks.Select(c => (JsonNode)new JsonObject
            {
                ["chunk"] = c.Chunk, ["classes"] = c.Class.Length == 0 ? new JsonArray() : new JsonArray(c.Class),
                ["plannedTestIds"] = new JsonArray(c.Chunk),
            }).ToArray());
            File.WriteAllText(Path.Combine(dir, "groups-planned-antiphon.json"),
                new JsonObject { ["version"] = 1, ["runId"] = name, ["attempt"] = "1", ["suite"] = "antiphon", ["sourceDigest"] = sha, ["groups"] = groups }.ToJsonString());
            File.WriteAllText(Path.Combine(dir, "owner.json"),
                new JsonObject { ["runId"] = name, ["candidateId"] = "rc-fixture", ["sha"] = sha, ["startedAt"] = Stamp(started) }.ToJsonString());
            for (var i = 0; i < chunks.Length; i++)
            {
                var (chunk, cls, outcome) = chunks[i];
                if (outcome == null) continue;
                var start = started.AddMinutes(i);
                File.WriteAllText(Path.Combine(dir, "antiphon-" + chunk + ".trx"),
                    "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Times start=\"" + Stamp(start) + "\" finish=\""
                    + Stamp(start.AddSeconds(60)) + "\" /><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" /></ResultSummary>"
                    + "<TestDefinitions><UnitTest id=\"" + chunk + "\"><TestMethod className=\"" + cls + "\" name=\"Run\" /></UnitTest></TestDefinitions>"
                    + "<Results><UnitTestResult testId=\"" + chunk + "\" outcome=\"" + outcome + "\" /></Results></TestRun>");
            }
            return dir;
        }

        /// <summary>A stopped run whose groups all passed: one planned manifest per suite, one TRX result per planned case.</summary>
        public string StoppedGroups(string name, string sha, params (string Suite, string Chunk, string? Class, string[] Cases)[] groups)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Root, "runs", name)).FullName;
            var started = now.AddHours(-2);
            foreach (var suite in groups.GroupBy(g => g.Suite))
                File.WriteAllText(Path.Combine(dir, "groups-planned-" + suite.Key + ".json"), new JsonObject
                {
                    ["version"] = 1, ["runId"] = name, ["attempt"] = "1", ["suite"] = suite.Key, ["sourceDigest"] = sha,
                    ["groups"] = new JsonArray(suite.Select(g => (JsonNode)new JsonObject
                    {
                        ["chunk"] = g.Chunk, ["classes"] = g.Class == null ? new JsonArray() : new JsonArray(g.Class),
                        ["plannedTestIds"] = new JsonArray(g.Cases.Select(c => (JsonNode)c).ToArray()),
                    }).ToArray()),
                }.ToJsonString());
            File.WriteAllText(Path.Combine(dir, "owner.json"),
                new JsonObject { ["runId"] = name, ["candidateId"] = "rc-fixture", ["sha"] = sha, ["startedAt"] = Stamp(started) }.ToJsonString());
            for (var i = 0; i < groups.Length; i++)
            {
                var (suite, chunk, _, cases) = groups[i];
                var start = started.AddMinutes(i);
                string Cls(string uid) => uid[..uid.LastIndexOf('.')];
                string Method(string uid) => uid[(uid.LastIndexOf('.') + 1)..];
                File.WriteAllText(Path.Combine(dir, suite + "-" + chunk + ".trx"),
                    "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Times start=\"" + Stamp(start) + "\" finish=\""
                    + Stamp(start.AddSeconds(60)) + "\" /><ResultSummary outcome=\"Completed\"><Counters total=\"" + cases.Length + "\" executed=\""
                    + cases.Length + "\" /></ResultSummary><TestDefinitions>"
                    + string.Concat(cases.Select(c => "<UnitTest id=\"" + c + "\"><TestMethod className=\"" + Cls(c) + "\" name=\"" + Method(c) + "\" /></UnitTest>"))
                    + "</TestDefinitions><Results>"
                    + string.Concat(cases.Select(c => "<UnitTestResult testId=\"" + c + "\" outcome=\"Passed\" />")) + "</Results></TestRun>");
            }
            return dir;
        }

        /// <summary>An impacted-classes --release-uncapped --json document selecting these classes of tests/Antiphon.Tests.</summary>
        public string Impacted(params string[] classes)
        {
            var path = Path.Combine(Root, "impacted-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, new JsonObject
            {
                ["ok"] = true, ["mode"] = "release-uncapped", ["schema"] = 1, ["complete"] = true,
                ["classes"] = new JsonArray(classes.Select(c => (JsonNode)new JsonObject { ["class"] = c, ["project"] = "tests/Antiphon.Tests" }).ToArray()),
                ["filters"] = new JsonArray(), ["owed"] = new JsonArray(),
            }.ToJsonString());
            return path;
        }

        public PlanResult Plan(string run, string oldSha, string newSha, string impacted, string? carry = null)
        {
            var directory = Path.Combine(Root, "out-" + Guid.NewGuid().ToString("N"));
            List<string> args = ["--stopped-run-directory", run, "--old-sha", oldSha, "--new-sha", newSha, "--repo", Repo, "--impacted", impacted, "--output-directory", directory];
            if (carry != null) args.AddRange(["--carry", carry]);
            var output = new StringWriter();
            var error = new StringWriter();
            var code = QualificationRestart.Run(args, output, error, simulatedGit,
                (_, _, _, _) => retained.GetValueOrDefault(oldSha)
                    ?? new("", new Dictionary<(string, string), RcRestartChunk>(), (_, _, _) => { }));
            if (code == 0)
            {
                // Model the attempt's retained selection separately from the operator's carry copy.
                var path = Path.Combine(directory, QualificationRestart.SelectionFile);
                var selected = RcImpactSelection.Plan(new RcImpactSelectionFile(path));
                retained[newSha] = new(Path.GetFileName(run), selected.Restart.Skip.ToDictionary(c => (c.Suite, c.Cases)), (_, _, _) => { });
            }
            return new PlanResult(code, output.ToString(), error.ToString(), directory);
        }

        public void Dispose()
        {
            try { ReadOnlyDirectory.Delete(Root); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string Stamp(DateTime value) => value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        private string Commit(string name)
        {
            File.WriteAllText(Path.Combine(Repo, name + ".txt"), name);
            Git("add", ".");
            Git("-c", "user.name=fixture", "-c", "user.email=fixture@example.invalid", "commit", "-q", "-m", name);
            return Git("rev-parse", "HEAD").Trim();
        }

        private string Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-C");
            start.ArgumentList.Add(Repo);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var git = Process.Start(start)!;
            var text = git.StandardOutput.ReadToEnd();
            var err = git.StandardError.ReadToEnd();
            git.WaitForExit();
            if (git.ExitCode != 0) throw new InvalidOperationException("git " + string.Join(' ', args) + ": " + err);
            return text;
        }
    }
}
