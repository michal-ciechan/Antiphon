using System.Text.Json.Nodes;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;
using static Antiphon.SessionRunner.Tests.C0824WorkspaceSlotColdResetTests;

namespace Antiphon.SessionRunner.Tests;

/// <summary>A cold reset deletes build output, so it reaches only the slots it names: never all of them, and never on a schedule.</summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)]
public sealed class NamedSlotColdResetTests
{
    [Test]
    [Arguments("all")]
    [Arguments("all with a slot")]
    [Arguments("no list")]
    [Arguments("empty list")]
    [Arguments("blank slot")]
    public async Task A_cold_reset_without_named_slots_is_refused(string form, CancellationToken ct)
    {
        // An older server can still send all: true. It must neither wipe a Free slot nor mark a leased one.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        await Release(pool, a, TaskA);
        PlantNative(a.Path);
        PlantNative(b.Path);
        var (slots, all) = form switch
        {
            "all" => ((IReadOnlyList<string>?)null, true),
            "all with a slot" => ([a.SlotId], true),
            "no list" => (null, false),
            "empty list" => ([], false),
            _ => ([a.SlotId, " "], false),
        };

        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
            pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(), slots, all, "rc", "rc qualification"), ct));

        refusal.Message.ShouldContain(WorkspaceSlotCodes.ColdResetNeedsSlots);
        NativePresent(a.Path);
        NativePresent(b.Path);
        pool.Ledger().Slots.ShouldAllBe(slot => slot.ColdResetPending == null && slot.LastColdReset == null);
    }

    [Test]
    public async Task A_named_cold_reset_leaves_the_other_slots_warm(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        await Release(pool, a, TaskA);
        await Release(pool, b, TaskB);
        PlantNative(a.Path);
        PlantNative(b.Path);

        var response = await pool.ColdResetAsync(
            new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(), [a.SlotId], false, "op", "stale output"), ct);

        response.Slots.ShouldHaveSingleItem().SlotId.ShouldBe(a.SlotId);
        NativeAbsent(a.Path);
        NativePresent(b.Path);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_weekly_mark_of_an_older_runner_never_wipes_a_slot(bool leased, CancellationToken ct)
    {
        // Older runners marked every slot "schedule:<time>" once a week. The mark must not wipe the slot at its release
        // or at its next lease, and an operator's own request must stay.
        using var scratch = Create();
        var before = scratch.Pool(Settings(settings => settings.ScheduledExecute = true));
        var a = await before.LeaseAsync(scratch.RequestA(), ct);
        var b = await before.LeaseAsync(scratch.RequestB(), ct);
        if (!leased)
            await Release(before, a, TaskA);
        var asked = Guid.NewGuid();
        await before.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(asked, [b.SlotId], false, "op", "stale output"), ct);
        PlantNative(a.Path);
        var path = Path.Combine(before.LedgerRoot, "ledger.json");
        var ledger = JsonNode.Parse(File.ReadAllText(path))!;
        ledger["lastScheduledBoundary"] = "2026-11-08T02:00:00+00:00";
        ledger["scheduledMarks"] = 1;
        ledger["slots"]!.AsArray().Single(slot => (string?)slot!["id"] == a.SlotId)!["coldResetPending"] =
            JsonNode.Parse("""
                {"requestId":"schedule:2026-11-08T02:00:00.0000000+00:00","requester":"schedule","reason":"scheduled cold reset","at":"2026-11-08T02:00:01+00:00"}
                """);
        File.WriteAllText(path, ledger.ToJsonString());

        var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true));
        await pool.StartAsync(ct);
        scratch.Clock.Advance(TimeSpan.FromDays(15));
        await pool.MaintainAsync(ct);
        if (leased)
            await Release(pool, a, TaskA);
        var next = await pool.LeaseAsync(scratch.RequestC(), ct);

        next.Path.ShouldBe(a.Path);
        NativePresent(a.Path);
        pool.Ledger().Slot(a.SlotId)!.LastResetKind.ShouldBe("warm");
        pool.Ledger().Slot(b.SlotId)!.ColdResetPending!.RequestId.ShouldBe(asked.ToString("D"));
        File.ReadAllText(path).ShouldNotContain("schedule:");
    }
}
