using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
public sealed class BuildSlotHistoryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 30, 7, 0, 0, TimeSpan.Zero);
    private const string Window = "build-slots/history?from=2026-12-30T07:00:00Z&to=2026-12-30T08:00:00Z";

    [Test]
    public async Task Polls_and_retries_preserve_one_request_with_real_wait_and_release()
    {
        var time = new FakeTimeProvider(Start);
        await using var host = await OpenAsync(time);
        var blocker = await GrantAsync(host, 101, "holder");
        time.Advance(TimeSpan.FromSeconds(1));
        using var queued = await host.Http.PostAsJsonAsync("build-slots", Request(102, "build"));
        queued.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        time.Advance(TimeSpan.FromSeconds(10));
        using var poll = await host.Http.PostAsJsonAsync("build-slots", Request(102, "build"));
        poll.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using var free = await host.Http.DeleteAsync("build-slots/" + blocker.LeaseId);
        free.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        time.Advance(TimeSpan.FromSeconds(5));
        var grant = await GrantAsync(host, 102, "build");
        (await GrantAsync(host, 102, "build")).LeaseId.ShouldBe(grant.LeaseId);
        time.Advance(TimeSpan.FromSeconds(20));
        using var released = await host.Http.DeleteAsync("build-slots/" + grant.LeaseId);
        released.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var response = await host.Http.GetAsync(Window);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var rows = json.RootElement.GetProperty("events").EnumerateArray()
            .Where(row => row.GetProperty("label").GetString() == "build").ToArray();
        rows.Select(row => row.GetProperty("kind").GetString()).ShouldBe(["requested", "busy", "granted", "released"]);
        var requestId = rows[0].GetProperty("requestId").GetGuid();
        requestId.ShouldNotBe(Guid.Empty);
        rows.All(row => row.GetProperty("requestId").GetGuid() == requestId).ShouldBeTrue();
        rows[2].GetProperty("leaseId").GetGuid().ShouldBe(grant.LeaseId!.Value);
        rows[3].GetProperty("leaseId").GetGuid().ShouldBe(grant.LeaseId.Value);
        rows[0].GetProperty("atUtc").GetDateTimeOffset().ShouldBe(Start.AddSeconds(1));
        rows[1].GetProperty("atUtc").GetDateTimeOffset().ShouldBe(Start.AddSeconds(1));
        rows[2].GetProperty("atUtc").GetDateTimeOffset().ShouldBe(Start.AddSeconds(16));
        rows[2].GetProperty("waitSeconds").GetDouble().ShouldBe(15);
        rows[3].GetProperty("atUtc").GetDateTimeOffset().ShouldBe(Start.AddSeconds(36));
        rows[3].GetProperty("heldSeconds").GetDouble().ShouldBe(20);
        var startupSample = json.RootElement.GetProperty("samples").EnumerateArray().First();
        startupSample.GetProperty("diskDevice").ValueKind.ShouldBe(JsonValueKind.Null);
        startupSample.GetProperty("diskBusyPercent").ValueKind.ShouldBe(JsonValueKind.Null);
        startupSample.GetProperty("cpuPercent").ValueKind.ShouldBe(JsonValueKind.Null);
        if (OperatingSystem.IsLinux())
        {
            startupSample.GetProperty("load1").GetDouble().ShouldBeGreaterThanOrEqualTo(0);
            startupSample.GetProperty("memoryAvailableMiB").GetInt64().ShouldBeGreaterThan(0);
        }
    }

    [Test]
    public async Task A_stalled_snapshot_or_expiry_cannot_delay_a_free_slot()
    {
        var time = new FakeTimeProvider(Start);
        var history = new BuildSlotHistory(time);
        var broker = new BuildSlotBroker(Options.Create(new BuildSlotSettings()), new BuildSlotBrokerTests.FakeLiveness(),
            new BuildSlotBrokerTests.FakeMemory(), time, NullLogger<BuildSlotBroker>.Instance, history);
        Task<bool> grant;
        bool completed;
        lock (history.ReaderGate)
        {
            grant = Task.Factory.StartNew(() => broker.TryAcquire(Request(101, "build"), out _),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            completed = grant.Wait(TimeSpan.FromSeconds(2));
        }
        (await grant).ShouldBeTrue();
        completed.ShouldBeTrue("admission must finish while observation is stalled");
        history.Read(Start, Start.AddMinutes(1), Start).Events.Select(e => e.Kind).ShouldBe(["requested", "granted"]);
    }

    [Test]
    public void Overflow_counts_lost_events_and_retains_the_newest_in_order()
    {
        var history = new BuildSlotHistory(new FakeTimeProvider(Start));
        var first = new BuildSlotHistoryEvent(Start, "requested", Guid.NewGuid(), null, "build");
        history.Record(first);
        var middle = first with { AtUtc = Start.AddSeconds(1) };
        for (var i = 1; i < BuildSlotHistory.EventCapacity; i++)
            history.Record(middle);
        var last = first with { AtUtc = Start.AddSeconds(2), Kind = "granted" };
        history.Record(last);
        var page = history.Read(Start, Start.AddMinutes(1), last.AtUtc);
        page.EventsTruncated.ShouldBeTrue();
        page.Events.Count.ShouldBe(BuildSlotHistory.EventCapacity);
        page.Events[0].ShouldBe(middle);
        page.Events[^1].ShouldBe(last);
        var recent = history.Read(last.AtUtc, Start.AddMinutes(1), last.AtUtc);
        recent.EventsTruncated.ShouldBeFalse();
        recent.Events.ShouldBe([last]);
        JsonSerializer.SerializeToElement(recent, JsonSerializerOptions.Web)
            .GetProperty("droppedEvents").GetInt64().ShouldBe(1);
    }

    [Test]
    public async Task History_keeps_only_controlled_categories_even_on_release()
    {
        await using var host = await OpenAsync(new FakeTimeProvider(Start));
        foreach (var (label, expected) in new[]
        {
            ("tool private-argument", "other"), ("build:private-project", "build"),
            ("CP-1@private-project", "checkpoint row"), ("test", "test"), ("index", "index")
        })
        {
            var grant = await GrantAsync(host, 101, label);
            using var release = await host.Http.DeleteAsync("build-slots/" + grant.LeaseId);
            release.StatusCode.ShouldBe(HttpStatusCode.NoContent);
            var page = (await host.Http.GetFromJsonAsync<BuildSlotHistoryPage>(Window))!;
            page.Events.TakeLast(3).Select(e => e.Label).ShouldBe([expected, expected, expected]);
        }
    }

    [Test]
    public async Task Refusals_preserve_the_first_reason_across_polls_and_abandonment()
    {
        var clock = new FakeTimeProvider(Start);
        var memory = new BuildSlotBrokerTests.FakeMemory { AvailableBytes = 1 };
        await using var host = await OpenAsync(clock, memory);
        using var invalid = await host.Http.PostAsJsonAsync("build-slots", Request(0, "private-argument"));
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var blank = await host.Http.PostAsJsonAsync("build-slots", Request(101, " "));
        blank.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var missing = await host.Http.PostAsJsonAsync("build-slots", new BuildSlotRequest(103, null, "build"));
        missing.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var empty = await host.Http.PostAsJsonAsync<BuildSlotRequest?>("build-slots", null);
        empty.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        foreach (var pid in new[] { 101, 102, 101, 102 })
        {
            using var poll = await host.Http.PostAsJsonAsync("build-slots", Request(pid, "test"));
            poll.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        memory.AvailableBytes = 64L * 1024 * 1024 * 1024;
        await GrantAsync(host, 101, "test");
        clock.Advance(TimeSpan.FromSeconds(61));
        host.Broker.Sweep();
        var events = (await host.Http.GetFromJsonAsync<BuildSlotHistoryPage>(Window))!.Events;
        var requests = events.GroupBy(e => e.RequestId).ToArray();
        requests.Select(group => string.Join(",", group.Select(e => e.Kind))).ShouldBe([
            "invalid", "invalid", "invalid", "invalid", "requested,memory_floor,granted", "requested,busy,abandoned"]);
        requests.All(group => group.Key != Guid.Empty).ShouldBeTrue();
        requests[4].Last().WaitSeconds.ShouldBe(4);
        requests[5].Last().WaitSeconds.ShouldBe(2);
        events.Any(e => e.Label.Contains("private")).ShouldBeFalse();
    }

    [Test]
    public async Task Rejects_overlong_windows_and_excludes_expired_events()
    {
        var time = new FakeTimeProvider(Start);
        await using var host = await OpenAsync(time);
        var old = await GrantAsync(host, 101, "expired");
        using var released = await host.Http.DeleteAsync("build-slots/" + old.LeaseId);
        released.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        time.Advance(TimeSpan.FromDays(7) + TimeSpan.FromSeconds(1));
        await GrantAsync(host, 102, "retained");

        using var overlong = await host.Http.GetAsync(
            "build-slots/history?from=2026-12-30T07:00:00Z&to=2027-01-06T07:00:01Z");
        overlong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var response = await host.Http.GetAsync(Window);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("events").GetArrayLength().ShouldBe(0);
        json.RootElement.GetProperty("retainedFromUtc").GetDateTimeOffset().ShouldBe(Start.AddSeconds(1));
    }

    [Test]
    public void Disk_busy_uses_the_work_device_and_elapsed_time()
    {
        var clock = new FakeTimeProvider(Start);
        static IEnumerable<string> UnexpectedRead(string path) => throw new InvalidOperationException(path);
        var absent = new BuildSlotDiskActivity(null, clock, UnexpectedRead);
        var empty = new BuildSlotDiskActivity("", clock, UnexpectedRead);
        absent.Read().ShouldBe(((string?)null, (double?)null));
        empty.Read().ShouldBe(((string?)null, (double?)null));
        new BuildSlotDiskActivity(null, clock, UnexpectedRead, hostDevice: "").Read().ShouldBe(((string?)null, (double?)null));

        long busyMs = 2_000;
        IEnumerable<string> Counters(string path) => path switch
        {
            "/proc/self/mountinfo" => ["31 19 253:0 /host-work /work ro - ext4 /dev/dm-0 rw"],
            "/proc/diskstats" =>
            [
                "8 0 sda 1 2 3 4 5 6 7 8 9 9999999 11",
                "253 0 dm-0 1 2 3 4 5 6 7 8 9 " + busyMs.ToString(CultureInfo.InvariantCulture) + " 11"
            ],
            _ => throw new ArgumentException(path),
        };
        var activity = new BuildSlotDiskActivity("/work", clock, Counters);
        var broker = new BuildSlotDiskActivity(null, clock,
            path => path == "/proc/diskstats" ? Counters(path) : UnexpectedRead(path), hostDevice: "253:0");
        activity.Read().ShouldBe(("dm-0", (double?)null));
        broker.Read().ShouldBe(("dm-0", (double?)null));
        clock.Advance(TimeSpan.FromMinutes(1));
        busyMs += 18_000;
        activity.Read().ShouldBe(("dm-0", (double?)30));
        broker.Read().ShouldBe(("dm-0", (double?)30));
        clock.Advance(TimeSpan.FromMinutes(1));
        busyMs = 1;
        activity.Read().ShouldBe(("dm-0", (double?)null));
        broker.Read().ShouldBe(("dm-0", (double?)null));
    }

    private static Task<BuildSlotTestHost> OpenAsync(FakeTimeProvider time, BuildSlotBrokerTests.FakeMemory? memory = null)
    {
        var liveness = new BuildSlotBrokerTests.FakeLiveness();
        liveness.Start(101, Start.UtcDateTime);
        liveness.Start(102, Start.UtcDateTime);
        var settings = new Dictionary<string, string?>
        {
            ["SessionRunner:BuildSlots:MaxConcurrent"] = "1",
            ["SessionRunner:BuildSlots:HistoryEnabled"] = "true",
        };
        settings.ContainsKey("SessionRunner:BuildSlots:HistoryDiskMount").ShouldBeFalse();
        settings.ContainsKey("SessionRunner:BuildSlots:HistoryDiskDevice").ShouldBeFalse();
        return BuildSlotTestHost.StartAsync(settings, liveness,
            memory ?? new BuildSlotBrokerTests.FakeMemory { AvailableBytes = 64L * 1024 * 1024 * 1024 }, time);
    }

    private static BuildSlotRequest Request(int pid, string label) => new(pid, Start.UtcDateTime, label);

    private static async Task<BuildSlotGrant> GrantAsync(BuildSlotTestHost host, int pid, string label)
    {
        using var response = await host.Http.PostAsJsonAsync("build-slots", Request(pid, label));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<BuildSlotGrant>())!;
    }
}
