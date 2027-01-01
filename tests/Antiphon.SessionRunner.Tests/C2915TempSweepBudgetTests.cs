using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C1677TempSweepTests;

namespace Antiphon.SessionRunner.Tests;

/// <summary>CARD-2915. All roots are private. No test sweeps the real /tmp.</summary>
[Category("Integration")]
[Timeout(60_000)]
[NativeLinuxOnly("CARD-2915 uses private Linux FIFOs and native evidence inventories")]
public sealed class C2915TempSweepBudgetTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task Dead_fifos_leave_the_first_tick_for_old_logs(bool execute, bool emergency, CancellationToken ct)
    {
        using var scratch = new Scratch();
        Pipes(scratch, 200);
        var logs = new[] { Hex32() + ".ansi.log", Hex32() + ".ansi.log" };
        foreach (var name in logs)
            C1896TempSweepPolicyTests.Log(scratch, name, 240);
        // A zero-byte first turn in another family must wait for the second log.
        var empty = "c1514-" + Hex32();
        scratch.Entry(empty, TimeSpan.FromDays(12), files: 0);

        var limit = emergency ? 200 : 128;
        var response = await Sweep(scratch).SweepAsync(C1896TempSweepPolicyTests.Enabled("session-ansi", execute) with
        {
            MaxEntries = limit,
            Evidence = new([], 168, [], emergency),
        }, ct);

        response.Root.ShouldBe(scratch.Tmp);
        response.Removed.ShouldBe(limit);
        var verdict = execute ? TempSweepCodes.Removed : TempSweepCodes.WouldRemove;
        var acted = response.Candidates.Where(candidate => candidate.Verdict == verdict).ToList();
        acted.Take(2).Select(row => row.Name).ShouldBe(logs.Order(StringComparer.Ordinal));
        acted[2].Name.ShouldBe(empty);
        acted.Count(row => row.Family == RunnerEvidenceRetention.Diagnostics).ShouldBe(limit - 3);
        foreach (var name in logs)
            File.Exists(Path.Combine(scratch.Tmp, name)).ShouldBe(!execute);
        Directory.EnumerateFiles(scratch.Tmp, "clr-debug-pipe-*").Count().ShouldBe(execute ? 200 - (limit - 3) : 200);
        if (!execute)
            scratch.Holders.Calls.ShouldBe(limit);
        Family(response, RunnerTempSweep.SessionAnsi, 2, 8, 2, 8);
        Family(response, RunnerEvidenceRetention.Diagnostics, 200, 0, limit - 3, 0);
    }

    [Test]
    public async Task Production_preview_lists_both_roots_and_probes_only_the_fitting_logs(CancellationToken ct)
    {
        using var scratch = new Scratch();
        Pipes(scratch, 40);
        var settings = new SessionRunnerSettings { SessionLogPath = Path.Combine(scratch.Root, "logs") };
        Directory.CreateDirectory(settings.SessionLogPath);
        for (var i = 0; i < 12; i++)
        {
            var log = Path.Combine(settings.SessionLogPath, Hex32() + ".ansi.log");
            File.WriteAllText(log, "ansi");
            scratch.Age(log, TimeSpan.FromDays(10));
        }
        scratch.Entry("c1514-" + Hex32(), TimeSpan.FromDays(10), files: 1, size: 100);
        await using var runtime = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance);
        var sweep = RunnerTempSweep.CreateForRunner(Path.Combine(scratch.Root, "worktrees-retiring"), scratch.Tmp,
            settings, runtime, new RunnerWorkspaceService(scratch.Root, scratch.Root), holders: scratch.Holders);
        var response = await sweep.SweepAsync(C1896TempSweepPolicyTests.Enabled("session-ansi", false) with
        {
            MaxEntries = 4, MaxBytes = 16, Evidence = new([], 168, []),
        }, ct);

        scratch.Holders.Calls.ShouldBe(4);
        response.Complete.ShouldBeTrue();
        Family(response, RunnerTempSweep.SessionAnsi, 12, 48, 4, 16);
        Family(response, RunnerEvidenceRetention.Diagnostics, 40, 0, 0, 0);
        Family(response, "c1514", 1, 100, 0, 0);
    }

    [Test]
    public async Task Oversized_held_and_reopened_receipts_are_found_but_never_promised(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var owners = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var names = owners.Select(id => "task-" + id.ToString("N")).ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            var path = Directory.CreateDirectory(Path.Combine(scratch.Root, "evidence", names[i])).FullName;
            File.WriteAllBytes(Path.Combine(path, "receipt"), new byte[i == 0 ? 64 : i == 1 ? 8 : 0]);
            scratch.Age(path, TimeSpan.FromDays(10));
        }
        scratch.Holders.Next = path => path.EndsWith(names[1], StringComparison.Ordinal)
            ? new(true, [new WorkspaceSlotHolder(12, "held", "fd")]) : new(true, []);
        var response = await Sweep(scratch, terminal: id => id != owners[2]).SweepAsync(
            Request(false, maxBytes: 48) with { Evidence = new(owners, 168, []) }, ct);

        Single(response, names[0]).Reason.ShouldBe(TempSweepCodes.TickBound);
        Single(response, names[1]).Reason.ShouldBe(TempSweepCodes.LiveProcess);
        Single(response, names[2]).Reason.ShouldBe("owner_not_terminal");
        response.Removed.ShouldBe(0);
        Family(response, RunnerEvidenceRetention.Receipts, 3, 72, 0, 0);
    }

    [Test]
    [Arguments(5, 10)]
    [Arguments(1, 1)]
    public async Task Deferred_pass_keeps_both_original_deadlines(int advance, int sweepMinutes, CancellationToken ct)
    {
        using var scratch = new Scratch();
        Pipes(scratch, 2);
        var trigger = scratch.Entry("c1514-" + Hex32(), TimeSpan.FromDays(10), files: 1);
        scratch.Owner = path =>
        {
            if (path == trigger) scratch.Clock.Advance(TimeSpan.FromMinutes(advance));
            return Uid;
        };
        var response = await Sweep(scratch, new TempSweepLimits { TimeBudget = TimeSpan.FromMinutes(sweepMinutes) })
            .SweepAsync(Request(false) with { Evidence = new([], 168, []) }, ct);

        response.Candidates.ShouldNotContain(row => row.Family == RunnerEvidenceRetention.Diagnostics
            && row.Verdict == TempSweepCodes.WouldRemove);
        scratch.Holders.Calls.ShouldBe(sweepMinutes == 1 ? 0 : 1);
    }

    [Test]
    public async Task Deadline_during_listing_is_distinct_from_a_shortened_report(CancellationToken ct)
    {
        using var scratch = new Scratch();
        Pipes(scratch, 3);
        scratch.Owner = _ =>
        {
            scratch.Clock.Advance(TimeSpan.FromMinutes(5));
            return Uid;
        };
        var response = await Sweep(scratch).SweepAsync(Request(false) with { Evidence = new([], 168, []) }, ct);
        response.Complete.ShouldBeFalse();
        scratch.Holders.Calls.ShouldBe(0);
        response.Removed.ShouldBe(0);
    }

    [Test]
    public async Task Evidence_details_cannot_displace_a_registered_refusal(CancellationToken ct)
    {
        using var scratch = new Scratch();
        foreach (var name in new[] { "task-01234567", "task-89abcdef" })
            Directory.CreateDirectory(Path.Combine(scratch.Root, "evidence", name));
        var clone = "antiphon-d3005598-land.bIYSW6";
        scratch.Entry(clone, TimeSpan.FromDays(3));

        var response = await Sweep(scratch, new TempSweepLimits { MaxReportedKept = 1 })
            .SweepAsync(Request(false) with { Evidence = new([], 168, []) }, ct);

        Single(response, clone).Reason.ShouldBe("owner_not_terminal");
        response.Candidates.Count(row => row.Family == RunnerEvidenceRetention.Receipts).ShouldBe(1);
        response.Truncated.ShouldBeTrue();
        response.Complete.ShouldBeTrue();
    }

    [Test]
    public async Task Held_empty_entries_exhaust_the_pass_without_probing_the_whole_backlog(CancellationToken ct)
    {
        using var scratch = new Scratch();
        Pipes(scratch, 30);
        scratch.Holders.Next = _ => new(true, [new WorkspaceSlotHolder(12, "held", "fd")]);
        var response = await Sweep(scratch).SweepAsync(Request(false, maxEntries: 3) with { Evidence = new([], 168, []) }, ct);
        scratch.Holders.Calls.ShouldBe(3);
        response.Removed.ShouldBe(0);
        response.Complete.ShouldBeTrue();
        Family(response, RunnerEvidenceRetention.Diagnostics, 30, 0, 0, 0);
    }

    private static RunnerTempSweep Sweep(Scratch scratch, TempSweepLimits? limits = null, Func<Guid, bool>? terminal = null) =>
        new(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders, path => scratch.Owner(path),
            Uid, scratch.Clock, limits ?? new TempSweepLimits(), _ => false, Path.Combine(scratch.Root, "worktrees-retiring"))
        { OwnerIsTerminal = (id, _) => Task.FromResult(terminal?.Invoke(id) == true) };

    private static void Family(PhoneHomeTempSweepResponse response, string family, int found, long bytes, int now, long nowBytes)
    {
        var row = response.Families.ShouldNotBeNull().Single(item => item.Family == family);
        var wire = JsonSerializer.SerializeToElement(row, PhoneHomeFraming.Json);
        wire.GetProperty("foundCount").GetInt32().ShouldBe(found);
        wire.GetProperty("foundBytes").GetInt64().ShouldBe(bytes);
        wire.GetProperty("wouldRemoveNowCount").GetInt32().ShouldBe(now);
        wire.GetProperty("wouldRemoveNowBytes").GetInt64().ShouldBe(nowBytes);
    }

    private static void Pipes(Scratch scratch, int count)
    {
        Path.GetFullPath(scratch.Tmp).TrimEnd('/').ShouldNotBe("/tmp");
        for (var i = 0; i < count; i++)
        {
            var fifo = Path.Combine(scratch.Tmp, $"clr-debug-pipe-{int.MaxValue}-{i}-in");
            Mkfifo(fifo, 0x180).ShouldBe(0);
            scratch.Age(fifo, TimeSpan.FromHours(49));
        }
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo(string path, uint mode);
}
