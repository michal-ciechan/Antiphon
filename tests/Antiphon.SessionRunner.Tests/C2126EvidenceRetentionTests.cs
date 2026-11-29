using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C1677TempSweepTests;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class C2126EvidenceRetentionTests
{
    [Test]
    [Arguments("aged-terminal", "removed")]
    [Arguments("dry-run", "would_remove")]
    [Arguments("live-holder", "live_process")]
    [Arguments("symlink", "symlink")]
    [Arguments("wrong-parent", "outside_scope")]
    [Arguments("unfinished-owner", "owner_not_terminal")]
    [Arguments("owner-reopened", "owner_not_terminal")]
    [Arguments("receipt-too-young", "too_young")]
    [Arguments("exempt", "exempt")]
    [NativeLinuxOnly("CARD-2126 uses native Linux no-follow deletion in private fixtures")]
    public async Task Evidence_retention_checks_each_safety_boundary(string scenario, string outcome, CancellationToken ct)
    {
        using var scratch = new Scratch();
        var owner = Guid.NewGuid();
        var leaf = "task-" + owner.ToString("N")[..8];
        var root = Path.Combine(scratch.Root, "review-evidence");
        var target = Path.Combine(root, leaf);
        var outside = Path.Combine(scratch.Root, "outside", leaf);
        var actual = scenario is "symlink" or "wrong-parent" ? outside : target;
        Directory.CreateDirectory(actual);
        File.WriteAllText(Path.Combine(actual, "report.log"), "retained evidence");
        scratch.Age(actual, TimeSpan.FromHours(scenario == "receipt-too-young" ? 48 : 200));
        Directory.CreateDirectory(root);
        if (scenario == "symlink")
            Directory.CreateSymbolicLink(target, outside);
        if (scenario == "live-holder")
            scratch.Holders.Next = _ => new HolderScan(true, [new WorkspaceSlotHolder(4242, "fixture", "fd")]);

        var request = JsonSerializer.Deserialize<PhoneHomeTempSweepRequest>(JsonSerializer.Serialize(new
        {
            mode = scenario == "dry-run" ? TempSweepModes.DryRun : TempSweepModes.Execute,
            requestId = Guid.NewGuid(), minAgeHours = 24, maxEntries = 10, maxBytes = 100_000,
            evidence = new
            {
                owners = scenario == "unfinished-owner" ? Array.Empty<Guid>() : new[] { owner },
                receiptAgeHours = 168,
                exemptions = scenario == "exempt" ? new[] { target } : Array.Empty<string>(),
            },
        }), PhoneHomeFraming.Json)!;
        var sweep = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            _ => Uid, Uid, scratch.Clock, new TempSweepLimits(), _ => false,
            retiringRoot: Path.Combine(scratch.Root, "worktrees-retiring"))
        {
            OwnerIsTerminal = (task, _) => Task.FromResult(task == owner && scenario != "owner-reopened"),
        };
        var response = await sweep.SweepAsync(request, ct);

        if (scenario == "wrong-parent")
            response.Candidates.ShouldNotContain(candidate => candidate.Name == leaf);
        else
        {
            var decision = Single(response, leaf);
            (decision.Reason ?? decision.Verdict).ShouldBe(outcome);
        }
        File.Exists(Path.Combine(actual, "report.log")).ShouldBe(scenario != "aged-terminal");
        response.Candidates.Count(candidate => candidate.Verdict == "removed").ShouldBe(scenario == "aged-terminal" ? 1 : 0);
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 verifies POSIX FIFO type and PID liveness")]
    public async Task Diagnostic_disposition_requires_dead_pid_and_fifo_type(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var live = $"clr-debug-pipe-{Environment.ProcessId}-1-in";
        var dead = $"clr-debug-pipe-{int.MaxValue}-1-in";
        var wrongType = $"clr-debug-pipe-{int.MaxValue}-2-in";
        Mkfifo(Path.Combine(scratch.Tmp, live), 0x180).ShouldBe(0);
        Mkfifo(Path.Combine(scratch.Tmp, dead), 0x180).ShouldBe(0);
        File.WriteAllText(Path.Combine(scratch.Tmp, wrongType), "keep");
        foreach (var name in new[] { live, dead, wrongType })
            File.SetLastWriteTimeUtc(Path.Combine(scratch.Tmp, name), Now.UtcDateTime.AddHours(-49));

        var sweep = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            _ => Uid, Uid, scratch.Clock, new TempSweepLimits(), _ => false,
            retiringRoot: Path.Combine(scratch.Root, "worktrees-retiring"));
        var response = await sweep.SweepAsync(
            Request() with { Evidence = new EvidenceRetentionRequest([], 168, []) }, ct);

        Single(response, live).Reason.ShouldBe(TempSweepCodes.LiveProcess);
        Single(response, dead).Verdict.ShouldBe(TempSweepCodes.Removed);
        Single(response, wrongType).Reason.ShouldBe(TempSweepCodes.UnprovenContent);
        Path.Exists(Path.Combine(scratch.Tmp, dead)).ShouldBeFalse();
        File.ReadAllText(Path.Combine(scratch.Tmp, wrongType)).ShouldBe("keep");
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo(string path, uint mode);
}
