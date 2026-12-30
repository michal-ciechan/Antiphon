using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Time.Testing;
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
        using var queued = await host.Http.PostAsJsonAsync("build-slots", Request(102, "compile"));
        queued.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        time.Advance(TimeSpan.FromSeconds(10));
        using var poll = await host.Http.PostAsJsonAsync("build-slots", Request(102, "compile"));
        poll.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using var free = await host.Http.DeleteAsync("build-slots/" + blocker.LeaseId);
        free.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        time.Advance(TimeSpan.FromSeconds(5));
        var grant = await GrantAsync(host, 102, "compile");
        (await GrantAsync(host, 102, "compile")).LeaseId.ShouldBe(grant.LeaseId);
        time.Advance(TimeSpan.FromSeconds(20));
        using var released = await host.Http.DeleteAsync("build-slots/" + grant.LeaseId);
        released.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var response = await host.Http.GetAsync(Window);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var rows = json.RootElement.GetProperty("events").EnumerateArray()
            .Where(row => row.GetProperty("label").GetString() == "compile").ToArray();
        rows.Select(row => row.GetProperty("kind").GetString()).ShouldBe(["requested", "granted", "released"]);
        var requestId = rows[0].GetProperty("requestId").GetGuid();
        requestId.ShouldNotBe(Guid.Empty);
        rows.All(row => row.GetProperty("requestId").GetGuid() == requestId).ShouldBeTrue();
        rows[1].GetProperty("leaseId").GetGuid().ShouldBe(grant.LeaseId!.Value);
        rows[2].GetProperty("leaseId").GetGuid().ShouldBe(grant.LeaseId.Value);
        rows[0].GetProperty("atUtc").GetDateTimeOffset().ShouldBe(Start.AddSeconds(1));
        rows[1].GetProperty("atUtc").GetDateTimeOffset().ShouldBe(Start.AddSeconds(16));
        rows[1].GetProperty("waitSeconds").GetDouble().ShouldBe(15);
        rows[2].GetProperty("atUtc").GetDateTimeOffset().ShouldBe(Start.AddSeconds(36));
        rows[2].GetProperty("heldSeconds").GetDouble().ShouldBe(20);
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

        long busyMs = 2_000;
        var activity = new BuildSlotDiskActivity("/work", clock, path => path switch
        {
            "/proc/self/mountinfo" => ["31 19 253:0 /host-work /work ro - ext4 /dev/dm-0 rw"],
            "/proc/diskstats" =>
            [
                "8 0 sda 1 2 3 4 5 6 7 8 9 9999999 11",
                "253 0 dm-0 1 2 3 4 5 6 7 8 9 " + busyMs.ToString(CultureInfo.InvariantCulture) + " 11"
            ],
            _ => throw new ArgumentException(path),
        });
        activity.Read().ShouldBe(("dm-0", (double?)null));
        clock.Advance(TimeSpan.FromMinutes(1));
        busyMs += 18_000;
        activity.Read().ShouldBe(("dm-0", (double?)30));
        clock.Advance(TimeSpan.FromMinutes(1));
        busyMs = 1;
        activity.Read().ShouldBe(("dm-0", (double?)null));
    }

    private static Task<BuildSlotTestHost> OpenAsync(FakeTimeProvider time)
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
        return BuildSlotTestHost.StartAsync(settings, liveness,
            new BuildSlotBrokerTests.FakeMemory { AvailableBytes = 64L * 1024 * 1024 * 1024 }, time);
    }

    private static BuildSlotRequest Request(int pid, string label) => new(pid, Start.UtcDateTime, label);

    private static async Task<BuildSlotGrant> GrantAsync(BuildSlotTestHost host, int pid, string label)
    {
        using var response = await host.Http.PostAsJsonAsync("build-slots", Request(pid, label));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<BuildSlotGrant>())!;
    }
}
