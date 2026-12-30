using System.Reflection;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1984: the script-model classes of this assembly keep the lane rules that ScriptModelSpawnLaneTests states and tests
/// (W-3 family floor, W-4 process starts, W-10 executables, W-11 checkout writers, W-5 fixed temp paths).
/// </summary>
[Category("Unit")]
public sealed class ServerStackScriptLaneTests
{
    private static readonly string[] Families = ["RollingProductionMountTests", "RollingVolumeRecycleCensusChurnTests", "RollingVolumeRecycleScriptTests"];

    // D-5 keep list: their children ran in the shared checkout and wrote there. Unit 65 made the rolling deploy a command in
    // process on a temporary checkout; the entries stay on the strict lane, because a lane move is its own change.
    private static readonly HashSet<string> StrictKeep =
    [
        "RollingVolumeRecycleScriptTests.C1087_Read_failures_name_their_cause",
        "RollingVolumeRecycleScriptTests.C1087_Project_resolves_by_repository_identity",
        "RollingVolumeRecycleScriptTests.C1693_Retire_temp_census_ignores_standing_runner_churn_between_passes",
        "RollingVolumeRecycleScriptTests.C1087_Census_filters_open_work_and_pending_lands",
        "RollingVolumeRecycleScriptTests.C1087_Check_census_phase_is_read_only",
        "RollingVolumeRecycleScriptTests.C1008_Present_or_unknown_temp_keeps_null_refusal",
        "RollingVolumeRecycleScriptTests.C1008_Busy_routed_and_land_in_flight_refuse",
        "RollingVolumeRecycleScriptTests.C1353_Wrapper_waits_for_a_bound_land_then_proceeds",
        "RollingVolumeRecycleScriptTests.C1008_Same_sha_and_partial_retries_are_safe",
        "RollingVolumeRecycleScriptTests.C1008_Wrapper_option_manifest_is_strict",
        "RollingVolumeRecycleScriptTests.C1008_Wrapper_refusal_receipts_do_not_leak_secrets",
        "RollingVolumeRecycleScriptTests.C1008_Retired_absent_null_is_accepted",
        "RollingVolumeRecycleScriptTests.C1008_Wrapper_retired_absent_null_is_accepted",
        "RollingVolumeRecycleScriptTests.C1317_Census_tolerates_a_task_that_settles_without_a_land",
        "RollingVolumeRecycleScriptTests.C1319_Census_tolerates_a_pass0_settled_task_that_leaves_before_pass1",
        "RollingVolumeRecycleScriptTests.C1324_Census_tolerates_a_no_land_task_that_appears_in_pass1",
        "RollingVolumeRecycleScriptTests.C1326_Census_refuses_a_land_timestamp_or_land_pending_appearance",
        "RollingVolumeRecycleScriptTests.C1361_Wrapper_census_tolerates_open_status_changes_between_list_and_detail",
        "RollingVolumeRecycleScriptTests.C1361_Wrapper_census_tolerates_open_status_changes_between_passes",
        "RollingVolumeRecycleScriptTests.C1697_Wrapper_standing_census_compares_only_rows_bound_to_server2",
        "RollingVolumeRecycleScriptTests.C1371_Census_distinguishes_cross_read_count_drift_from_malformed_counts",
        "RollingVolumeRecycleScriptTests.C1374_Wrapper_census_recovers_transient_reads",
        "RollingVolumeRecycleScriptTests.C1008_Host_proof_admits_only_an_authenticated_private_origin",
    ];

    private static Assembly Own => typeof(ServerStackScriptLaneTests).Assembly;

    // The assembly has no other limiter check: this walks every test method, so a new class cannot be forgotten.
    [Test]
    public void Methods_that_start_a_process_carry_a_limiter()
    {
        var misses = ScriptModelLaneRules.ProcessStartsWithoutLimiter(Own);
        misses.ShouldBeEmpty("give each [ParallelLimiter<ProcessSpawnLimit>]:" + Environment.NewLine + string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void Rolling_families_use_the_wide_lane()
    {
        var misses = ScriptModelLaneRules.LaneMisses(Own, Families, StrictKeep);
        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void Unlimited_rolling_methods_reach_no_process_start()
    {
        var hits = ScriptModelLaneRules.UnlimitedProcessStarts(Own, Families);
        hits.ShouldBeEmpty(string.Join(Environment.NewLine, hits));
    }

    [Test]
    public void Wide_lane_rolling_methods_write_no_executable_in_process()
    {
        var methods = ScriptModelLaneRules.WideLaneMethods(Own, Families).ToArray();
        methods.ShouldNotBeEmpty("the rolling families have wide-lane methods");
        var findings = methods.SelectMany(method => ScriptModelLaneRules.InProcessExecutableWrites(method)).Distinct(StringComparer.Ordinal).ToArray();
        findings.ShouldBeEmpty(string.Join(Environment.NewLine, findings));
    }

    [Test]
    public void Wide_lane_rolling_methods_reach_no_checkout_writer()
    {
        var findings = ScriptModelLaneRules.WideLaneCheckoutWriters(Own, Families);
        findings.ShouldBeEmpty(string.Join(Environment.NewLine, findings));
    }

    [Test]
    public void Rolling_sources_and_fixtures_name_no_fixed_temp_path()
    {
        var findings = ScriptModelLaneRules.FixedTempPaths(DockerStackDocuments.RepoRoot, SourceFiles());
        findings.ShouldBeEmpty(string.Join(Environment.NewLine, findings));
    }

    // CARD-2894: TUnit lets the explicit limiter win unless it is cleared first. When that was missed, the 361 isolated
    // remote script models ran one at a time and the class took 40 minutes. Nothing else turns red for that.
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>, LinuxRemoteScript]
    public void LinuxRemoteScript_replaces_the_strict_limiter_on_Linux_only()
    {
        var limiter = TestContext.Current!.Parallelism.Limiter.ShouldNotBeNull();
        if (OperatingSystem.IsLinux())
            limiter.ShouldNotBeOfType<ProcessSpawnLimit>("the isolated models run on their own wider limiter");
        else
            limiter.ShouldBeOfType<ProcessSpawnLimit>("elsewhere the shell models stay one at a time");
    }

    private static IEnumerable<string> SourceFiles()
    {
        var root = DockerStackDocuments.RepoRoot;
        foreach (var family in Families)
            yield return Path.Combine(root, "tests", "Antiphon.ServerStack.Tests", "Scripts", family + ".cs");
        foreach (var world in new[] { "C1008HostFixture.cs", "C1008WrapperFixture.cs" })
            yield return Path.Combine(root, "tests", "Antiphon.Tests.Support.Scripts", "Scripts", world);
        foreach (var prefix in new[] { "c1008-", "c1087-", "c1105-", "c1192-" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "scripts", "fixtures"), prefix + "*").Order(StringComparer.Ordinal))
                yield return file;
    }
}
