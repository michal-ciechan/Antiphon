using Antiphon.Tests.Scripts;
using System.Diagnostics;
using System.Reflection;
using Antiphon.Tests.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using static Antiphon.Tests.TestHelpers.ScriptModelLaneRules;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-1984. W-1 pins the width formula, W-2 proves the lane overlaps, W-3 pins the family
/// floor, W-4 walks compiled bodies, and W-5 rejects a fixed temp path. Round 2 (review B-1):
/// W-10 rejects an executable written in process, and W-11 rejects a checkout-writing driver.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public class ScriptModelSpawnLaneTests
{
    // D-5 keep list. Each one started a child whose working directory is the shared checkout and
    // that wrote there (deploy-server2.ps1 -Rolling, or the host-proof pwsh writer). Round 2 (W-11)
    // returned the two HostJq methods that ran it through C1025RolloutFixture. Unit 65: the rolling
    // deploy is the deploy-server2 command in process, in a temporary checkout; the entries stay on
    // the strict lane, and the jq rosters' four methods are gone with their drivers.
    private static readonly HashSet<string> StrictKeep =
    [
        "HostJqPrerequisiteScriptTests.C1025_Preflight_precedes_every_phase",
        "HostJqPrerequisiteScriptTests.C1025_Preflight_is_fresh_for_each_entry",
    ];

    // S1 floor was HostJq. S2 appends the three Rolling classes. Two of them, and the rolling entries of the keep list, are in
    // Antiphon.ServerStack.Tests now; ServerStackScriptLaneTests holds them to the same rules.
    private static readonly string[] Families =
    [
        "HostJqPrerequisiteScriptTests",
        "RollingProductionMountTests",
    ];

    [Test]
    [Arguments(24, "", "", false, 6)]
    [Arguments(4, "", "", false, 2)]
    [Arguments(8, "", "", false, 2)]
    [Arguments(16, "", "", false, 4)]
    [Arguments(64, "", "", false, 6)]
    [Arguments(24, "2", "", false, 2)]
    [Arguments(24, "6", "", false, 6)]
    [Arguments(24, "12", "", false, 6)]
    [Arguments(24, "6", "1", false, 1)]
    [Arguments(24, "6", "0", false, 1)]
    [Arguments(24, "6", "9", false, 8)]
    [Arguments(24, "6", "x", false, 6)]
    [Arguments(24, "6", "", true, 1)]
    public void Lane_width_is_six_on_a_24_core_linux_host(
        int processorCount, string slotCpu, string overrideValue, bool isWindows, int expected)
    {
        var slot = slotCpu.Length == 0 ? null : slotCpu;
        var over = overrideValue.Length == 0 ? null : overrideValue;
        ScriptModelSpawnLimit.Resolve(processorCount, over, slot, isWindows).ShouldBe(expected);
    }

    private static readonly TaskCompletionSource ProbeA =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static readonly TaskCompletionSource ProbeB =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static int ProbeGaveUp;

    // W-2 needs width 2 or more, which only Linux has (D-3; rc run a6278259 chunk antiphon-all-group-134
    // timed out on Windows). The rc profile excludes both probes on Windows.
    [Test]
    [Timeout(150_000)]
    [ParallelLimiter<ScriptModelSpawnLimit>]
    [NativeLinuxOnly("Linux-only by construction: the probes must run at the same time to prove ScriptModelSpawnLimit is at least 2 wide, and CARD-1984 D-3 makes the lane 1 wide on Windows, so the second probe cannot start until the first gives up. W-1 pins the Windows width of 1. The case remains required on Linux.")]
    public async Task Probe_A_overlaps_probe_B() => await Overlap(ProbeA, ProbeB);

    [Test]
    [Timeout(150_000)]
    [ParallelLimiter<ScriptModelSpawnLimit>]
    [NativeLinuxOnly("Linux-only by construction: the probes must run at the same time to prove ScriptModelSpawnLimit is at least 2 wide, and CARD-1984 D-3 makes the lane 1 wide on Windows, so the second probe cannot start until the first gives up. W-1 pins the Windows width of 1. The case remains required on Linux.")]
    public async Task Probe_B_overlaps_probe_A() => await Overlap(ProbeB, ProbeA);

    private static async Task Overlap(TaskCompletionSource mine, TaskCompletionSource peer)
    {
        // TUnit holds each lane permit until its probe finishes. The peer must signal
        // before this probe gives up, proving that both permits were held at once.
        mine.TrySetResult();
        if (Volatile.Read(ref ProbeGaveUp) != 0)
            throw new InvalidOperationException("peer already gave up");
        var completed = await Task.WhenAny(peer.Task, Task.Delay(TimeSpan.FromSeconds(120))).ConfigureAwait(false);
        if (completed != peer.Task)
        {
            Interlocked.Exchange(ref ProbeGaveUp, 1);
            throw new TimeoutException("peer did not arrive within 120s");
        }

        if (Volatile.Read(ref ProbeGaveUp) != 0)
            throw new InvalidOperationException("peer already gave up");
    }

    [Test]
    public void Script_model_families_use_the_wide_lane()
    {
        var misses = LaneMisses(typeof(ScriptModelSpawnLaneTests).Assembly, Families, StrictKeep);
        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void Unlimited_script_model_methods_reach_no_process_start()
    {
        var hits = UnlimitedProcessStarts(typeof(ScriptModelSpawnLaneTests).Assembly, Families);
        hits.ShouldBeEmpty(string.Join(Environment.NewLine, hits));
    }

    [Test]
    public void Unlimited_script_model_methods_reject_a_method_that_reaches_process_start()
    {
        var method = typeof(ProcessStartFixture).GetMethod(nameof(ProcessStartFixture.Reach), BindingFlags.Public | BindingFlags.Static);
        method.ShouldNotBeNull();
        ReachesProcessStart(method).ShouldBeTrue();
    }

    private static class ProcessStartFixture
    {
        public static void Reach()
        {
            using var process = Process.Start(new ProcessStartInfo("true") { UseShellExecute = false });
            _ = process;
        }
    }

    // W-10 (round 2, review B-1). A Process.Start anywhere in this process forks a copy of every open
    // descriptor that lives until that child's exec, and Linux refuses to exec a file that is open for
    // writing anywhere (ETXTBSY). A wide-lane method must not write a file in process that a child then
    // execs; FixtureExecutable creates executables from a child instead. A walked body is a finding when
    // it writes in process and, in the same body, sets a unix mode, names a chmod, or calls a mode
    // helper, or when a "#!" literal or a string-returning "#!" builder reaches an in-process write
    // before any FixtureExecutable call. FixtureExecutable itself is not walked.
    [Test]
    public void Wide_lane_methods_write_no_executable_in_process()
    {
        var findings = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var method in WideLaneMethods(typeof(ScriptModelSpawnLaneTests).Assembly, Families))
        {
            foreach (var finding in InProcessExecutableWrites(method))
                findings.Add(finding);
        }

        findings.ShouldBeEmpty(string.Join(Environment.NewLine, findings));
    }

    [Test]
    [Arguments(nameof(ExecutableWriteFixture.Write_mode_then_start))]
    [Arguments(nameof(ExecutableWriteFixture.Write_then_child_chmod))]
    [Arguments(nameof(ExecutableWriteFixture.Write_shebang))]
    [Arguments(nameof(ExecutableWriteFixture.Write_built_script_then_start))]
    [Arguments(nameof(ExecutableWriteFixture.Copy_then_mode_helper))]
    [Arguments(nameof(ExecutableWriteFixture.Write_shebang_async))]
    public void In_process_executable_write_is_a_finding(string name)
    {
        InProcessExecutableWrites(FixtureMethod(typeof(ExecutableWriteFixture), name)).ShouldNotBeEmpty(name);
    }

    [Test]
    [Arguments(nameof(ExecutableWriteFixture.Materialize_then_start))]
    [Arguments(nameof(ExecutableWriteFixture.Write_then_interpret))]
    [Arguments(nameof(ExecutableWriteFixture.Materialize_built_script_and_write_data))]
    public void Out_of_process_or_interpreted_script_is_not_a_finding(string name)
    {
        InProcessExecutableWrites(FixtureMethod(typeof(ExecutableWriteFixture), name)).ShouldBeEmpty(name);
    }

    // Walked, never run.
    private static class ExecutableWriteFixture
    {
        public static void Write_mode_then_start(string path)
        {
            File.WriteAllText(path, "exit 0\n");
            File.SetUnixFileMode(path, (UnixFileMode)Convert.ToInt32("755", 8));
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
        }

        public static void Write_then_child_chmod(string path)
        {
            File.WriteAllText(path, "exit 0\n");
            using var chmod = Process.Start(new ProcessStartInfo("chmod") { UseShellExecute = false, ArgumentList = { "0755", path } });
        }

        public static void Write_shebang(string path) => File.WriteAllText(path, "#!/usr/bin/bash\nexit 0\n");

        public static void Write_built_script_then_start(string path)
        {
            File.WriteAllText(path, Script());
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
        }

        public static void Copy_then_mode_helper(string source, string path)
        {
            File.Copy(source, path);
            MakeExecutable(path);
        }

        public static async Task Write_shebang_async(string path) => await File.WriteAllTextAsync(path, "#!/bin/sh\nexit 0\n");

        public static void Materialize_then_start(string path)
        {
            FixtureExecutable.Write(path, "#!/usr/bin/bash\nexit 0\n");
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
        }

        public static void Write_then_interpret(string path)
        {
            File.WriteAllText(path, "exit 0\n");
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/bash") { UseShellExecute = false, ArgumentList = { path } });
        }

        public static void Materialize_built_script_and_write_data(string root)
        {
            FixtureExecutable.Write(Path.Combine(root, "tool"), Script());
            File.WriteAllText(Path.Combine(root, "state.json"), "{}");
        }

        private static string Script() => "#!/usr/bin/bash\nexit 0\n";

        private static void MakeExecutable(string path) => File.SetUnixFileMode(path, (UnixFileMode)Convert.ToInt32("755", 8));
    }

    [Test]
    public void Wide_lane_methods_reach_no_checkout_writer()
    {
        var findings = WideLaneCheckoutWriters(typeof(ScriptModelSpawnLaneTests).Assembly, Families);
        findings.ShouldBeEmpty(string.Join(Environment.NewLine, findings));
    }

    [Test]
    public void Checkout_writer_reach_is_a_finding()
    {
        ReachedCheckoutWriters(FixtureMethod(typeof(CheckoutWriterFixture), nameof(CheckoutWriterFixture.Reach))).ShouldNotBeEmpty();
    }

    private static class CheckoutWriterFixture
    {
        // The rule matches by name. A stand-in keeps this class off every path the real fixture's
        // file reads in tests/derived-impact-index.json; the red run at aed5c821 found the real reach.
        private sealed class C1008WrapperFixture : IDisposable
        {
            public Task Run(string phase) => Task.FromResult(phase);

            public void Dispose()
            {
            }
        }

        public static async Task Reach()
        {
            using var wrapper = new C1008WrapperFixture();
            await wrapper.Run("retire-temp");
        }
    }

    private static MethodBase FixtureMethod(Type type, string name)
    {
        var method = type.GetMethod(name, BindingFlags.Public | BindingFlags.Static);
        method.ShouldNotBeNull(name);
        return method;
    }

    [Test]
    public void Wide_lane_sources_name_no_fixed_temp_path()
    {
        var findings = FixedTempPaths(CheckpointFixtures.RepoRoot, WideLaneSourceFiles());
        findings.ShouldBeEmpty(string.Join(Environment.NewLine, findings));
    }

    [Test]
    [Arguments("Directory.CreateDirectory(\"/tmp/foo\")")]
    [Arguments("mkdir -p /tmp/foo")]
    [Arguments("\"/tmp/antiphon-pty-hosts-x\"")]
    [Arguments("\"/tmp/c1105-audit-x\"")]
    [Arguments("x.ShouldContain(\"ok\"); File.WriteAllText(\"/tmp/foo\", \"\")")]
    public void Fixed_temp_literal_is_a_finding(string source)
    {
        FixedTempFindings(source).ShouldNotBeEmpty(source);
    }

    // ServerStackScriptLaneTests reads the shared fixtures (scripts/fixtures) and its own classes.
    private static IEnumerable<string> WideLaneSourceFiles() =>
        Families.Select(name => Path.Combine(CheckpointFixtures.RepoRoot, "tests", "Antiphon.Tests", "Scripts", name + ".cs"));
}
