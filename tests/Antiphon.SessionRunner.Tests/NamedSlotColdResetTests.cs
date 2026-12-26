using System.Text.Json.Nodes;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;
using static Antiphon.SessionRunner.Tests.C0824WorkspaceSlotColdResetTests;

namespace Antiphon.SessionRunner.Tests;

/// <summary>A cold reset deletes build output, so one request reaches one named slot: never more, and never on a schedule.</summary>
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
    [Arguments("two slots")]
    [Arguments("one slot twice")]
    public async Task A_cold_reset_needs_exactly_one_slot(string form, CancellationToken ct)
    {
        // An older server can still send all: true or a list. It must neither wipe a Free slot nor mark a leased one.
        // One slot named twice is refused as well: the rule is one entry, so that nobody has to compare names.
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
            "two slots" => ([a.SlotId, b.SlotId], false),
            "one slot twice" => ([a.SlotId, a.SlotId], false),
            _ => ([" "], false),
        };

        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
            pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(), slots, all, "rc", "rc qualification"), ct));

        refusal.Message.ShouldContain(WorkspaceSlotCodes.ColdResetNeedsOneSlot);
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

    // An older server turns "all" into one target for each slot of the desktop runner.
    [Test]
    [Arguments("two targets")]
    [Arguments("one target twice")]
    [Arguments("two names")]
    [Arguments("one name twice")]
    public async Task A_direct_cold_reset_needs_exactly_one_slot(string form, CancellationToken ct)
    {
        using var scratch = Create();
        using var direct = await Direct.CreateAsync(scratch, ct);
        var (a, b) = (direct.Targets[0], direct.Targets[1]);
        IReadOnlyList<WorkspaceSlotColdResetTarget> targets = form switch
        {
            "two targets" => [a, b],
            "one target twice" => [a, a],
            _ => [a],
        };
        IReadOnlyList<string> slots = form switch
        {
            "two names" => [a.SlotId, b.SlotId],
            "one name twice" => [a.SlotId, a.SlotId],
            _ => [.. targets.Select(target => target.SlotId)],
        };

        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => direct.Pool.ColdResetDirectAsync(
            new(Guid.NewGuid(), slots, false, "rc", "rc qualification", targets), ct));

        refusal.Message.ShouldContain(WorkspaceSlotCodes.ColdResetNeedsOneSlot);
        NativePresent(direct.Leases[0].Path);
        NativePresent(direct.Leases[1].Path);
        direct.Pool.Ledger().Slots.ShouldAllBe(slot => slot.ColdResetPending == null && slot.LastColdReset == null);
    }

    // An older runner took one request for the whole pool and left its id on every slot it could not reset at once.
    // Each case is that ledger as the older runner left it, read by this runner.
    [Test]
    [Arguments("fence held")]
    [Arguments("leased")]
    [Arguments("last slot left")]
    public async Task A_whole_pool_request_of_an_older_runner_never_wipes_a_slot(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        var fence = Path.Combine(scratch.Root, "native-run.lock");
        if (shape == "fence held")
            File.WriteAllText(fence, "held");
        var settings = Settings(options => options.RcFencePath = fence);
        var before = scratch.Pool(settings);
        var a = await before.LeaseAsync(scratch.RequestA(), ct);
        var b = await before.LeaseAsync(scratch.RequestB(), ct);
        if (shape != "leased")
            await Release(before, a, TaskA);
        if (shape == "fence held")
            await Release(before, b, TaskB);
        PlantNative(a.Path);
        PlantNative(b.Path);
        var request = Guid.NewGuid().ToString("D");
        Store(before, slots =>
        {
            Row(slots, a)[shape == "last slot left" ? "lastColdReset" : "coldResetPending"] = Mark(request);
            Row(slots, b)["coldResetPending"] = Mark(request);
        });

        var log = new List<string>();
        var pool = scratch.Pool(settings, logger: new ListLogger<RunnerWorkspaceSlotPool>(log));
        await pool.StartAsync(ct);
        if (shape == "fence held")
            File.Delete(fence);
        scratch.Clock.Advance(TimeSpan.FromDays(1));
        await pool.MaintainAsync(ct);
        if (shape == "leased")
            await Release(pool, a, TaskA);
        if (shape != "fence held")
            await Release(pool, b, TaskB);
        var next = await pool.LeaseAsync(scratch.RequestC(), ct);
        next.Path.ShouldBe(a.Path);
        (await pool.LeaseAsync(scratch.Extra(1), ct)).Path.ShouldBe(b.Path);

        NativePresent(a.Path);
        NativePresent(b.Path);
        pool.Ledger().Slots.ShouldAllBe(slot => slot.ColdResetPending == null);
        log.Where(line => line.Contains("Dropped the pending cold reset " + request, StringComparison.Ordinal))
            .ShouldHaveSingleItem().ShouldContain(shape == "last slot left" ? b.SlotId : a.SlotId + "," + b.SlotId);
    }

    [Test]
    public async Task A_request_for_one_slot_and_a_cold_lease_survive_the_upgrade(CancellationToken ct)
    {
        using var scratch = Create();
        var before = scratch.Pool();
        var a = await before.LeaseAsync(scratch.RequestA(), ct);
        var b = await before.LeaseAsync(scratch.RequestB(), ct);
        PlantNative(a.Path);
        PlantNative(b.Path);
        Store(before, slots =>
        {
            Row(slots, a)["coldResetPending"] = Mark(Guid.NewGuid().ToString("D"));
            Row(slots, a)["lastColdReset"] = Mark(Guid.NewGuid().ToString("D"));
            Row(slots, b)["coldResetPending"] = Mark("lease:" + Guid.NewGuid().ToString("D"));
        });

        var log = new List<string>();
        var pool = scratch.Pool(logger: new ListLogger<RunnerWorkspaceSlotPool>(log));
        await pool.StartAsync(ct);
        await Release(pool, a, TaskA);
        await Release(pool, b, TaskB);

        NativeAbsent(a.Path);
        NativeAbsent(b.Path);
        log.ShouldNotContain(line => line.Contains("Dropped the pending cold reset", StringComparison.Ordinal));
    }

    // A direct request keeps its targets, so the last slot is recognised even without another slot's record.
    [Test]
    public async Task A_direct_whole_pool_request_of_an_older_runner_never_wipes_the_last_slot(CancellationToken ct)
    {
        using var scratch = Create();
        using var direct = await Direct.CreateAsync(scratch, ct, release: false);
        var request = Guid.NewGuid();
        var last = direct.Leases[1];
        Store(direct.Pool, (slots, ledger) =>
        {
            var mark = Mark(request.ToString("D"));
            mark["boundToLease"] = true;
            Row(slots, last)["coldResetPending"] = mark;
            ledger["directColdResetReceipts"] = new JsonObject
            {
                [request.ToString("D")] = new JsonObject
                {
                    ["targets"] = new JsonArray(direct.Targets.Select(target => (JsonNode)new JsonObject
                    {
                        ["slotId"] = target.SlotId, ["generation"] = target.Generation, ["preparationId"] = target.PreparationId,
                    }).ToArray()),
                    ["completed"] = new JsonObject { [direct.Leases[0].SlotId] = "quarantined" },
                },
            };
        });

        await Release(direct.Pool, last, TaskB);

        NativePresent(last.Path);
        direct.Pool.Ledger().Slot(last.SlotId)!.LastResetKind.ShouldBe("warm");
    }

    private static JsonObject Mark(string request) => new()
    {
        ["requestId"] = request, ["requester"] = "rc", ["reason"] = "rc qualification", ["at"] = "2026-12-25T02:00:01+00:00",
    };

    private static JsonNode Row(JsonArray slots, WorkspaceSlotLease lease) => slots.Single(slot => (string?)slot!["id"] == lease.SlotId)!;

    private static void Store(RunnerWorkspaceSlotPool pool, Action<JsonArray> change) => Store(pool, (slots, _) => change(slots));

    private static void Store(RunnerWorkspaceSlotPool pool, Action<JsonArray, JsonNode> change)
    {
        var path = Path.Combine(pool.LedgerRoot, "ledger.json");
        var ledger = JsonNode.Parse(File.ReadAllText(path))!;
        change(ledger["slots"]!.AsArray(), ledger);
        File.WriteAllText(path, ledger.ToJsonString());
    }

    /// <summary>A direct pool with two slots that hold native output, free or still leased.</summary>
    private sealed class Direct : IDisposable
    {
        internal required RunnerWorkspaceSlotPool Pool { get; init; }
        internal List<WorkspaceSlotLease> Leases { get; } = [];
        internal List<WorkspaceSlotColdResetTarget> Targets { get; } = [];

        internal static async Task<Direct> CreateAsync(C0824SlotScratch scratch, CancellationToken ct, bool release = true)
        {
            var store = Guid.NewGuid();
            var service = scratch.Service();
            service.BindRecipient("desktop", store);
            var direct = new Direct { Pool = scratch.Pool(service: service) };
            direct.Pool.OpenDirect(() => store);
            foreach (var request in new[] { scratch.RequestA(), scratch.RequestB() })
            {
                var lease = await direct.Pool.LeaseAsync(request with { BoundAttempt = 1 }, ct);
                PlantNative(lease.Path);
                direct.Leases.Add(lease);
                direct.Targets.Add(new(lease.SlotId, lease.Generation, request.PreparationId));
            }
            if (release)
            {
                await Release(direct.Pool, direct.Leases[0], TaskA);
                await Release(direct.Pool, direct.Leases[1], TaskB);
            }
            return direct;
        }

        public void Dispose() => Pool.Dispose();
    }
}
