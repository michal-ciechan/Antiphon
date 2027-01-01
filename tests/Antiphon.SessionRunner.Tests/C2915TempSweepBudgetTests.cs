using System.Runtime.InteropServices;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C1677TempSweepTests;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2915. Zero-byte debugger FIFOs must not spend the tick that old logs need,
/// and a dry run still names every eligible family when the removal limit is full.
/// The fixture is a private directory; the sweep root is never the real /tmp.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)]
public sealed class C2915TempSweepBudgetTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [NativeLinuxOnly("CARD-2915 uses private Linux FIFOs and never sweeps the real /tmp")]
    public async Task Dead_fifos_leave_the_first_tick_for_old_logs(bool execute, bool emergency, CancellationToken ct)
    {
        using var scratch = new Scratch();
        var root = scratch.Tmp.Replace('\\', '/');
        Path.GetFullPath(root).TrimEnd('/').ShouldNotBe("/tmp");
        for (var i = 0; i < 200; i++)
        {
            var fifo = Path.Combine(scratch.Tmp, $"clr-debug-pipe-{int.MaxValue}-{i}-in");
            Mkfifo(fifo, 0x180).ShouldBe(0);
            scratch.Age(fifo, TimeSpan.FromHours(49));
        }

        var logs = new[] { Hex32() + ".ansi.log", Hex32() + ".ansi.log" };
        foreach (var name in logs)
            C1896TempSweepPolicyTests.Log(scratch, name, 240);

        var sweep = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            _ => Uid, Uid, scratch.Clock, new TempSweepLimits(), _ => false,
            retiringRoot: Path.Combine(scratch.Root, "worktrees-retiring"));
        var response = await sweep.SweepAsync(C1896TempSweepPolicyTests.Enabled("session-ansi", execute) with
        {
            MaxEntries = 128,
            Evidence = new EvidenceRetentionRequest([], 168, [], emergency),
        }, ct);

        response.Root.ShouldBe(root);
        var families = response.Families.ShouldNotBeNull();
        var ansi = families.Single(family => family.Family == RunnerTempSweep.SessionAnsi);
        ansi.Count.ShouldBe(2);
        ansi.Bytes.ShouldBe(8);
        var fifos = families.Single(family => family.Family == RunnerEvidenceRetention.Diagnostics);
        fifos.Count.ShouldBe(200);
        fifos.Bytes.ShouldBe(0);
        response.Candidates.Count(candidate => candidate.Family == RunnerEvidenceRetention.Diagnostics
            && candidate.Verdict is TempSweepCodes.Removed or TempSweepCodes.WouldRemove).ShouldBeLessThan(200);

        foreach (var name in logs)
        {
            Single(response, name).Verdict.ShouldBe(execute ? TempSweepCodes.Removed : TempSweepCodes.WouldRemove);
            File.Exists(scratch.Tmp + "/" + name).ShouldBe(!execute);
        }
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo(string path, uint mode);
}
