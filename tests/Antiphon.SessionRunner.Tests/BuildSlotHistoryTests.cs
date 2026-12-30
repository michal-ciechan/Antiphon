using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
        using var free = await host.Http.DeleteAsync($"build-slots/{blocker.LeaseId}");
        free.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        time.Advance(TimeSpan.FromSeconds(5));
        var grant = await GrantAsync(host, 102, "compile");
        (await GrantAsync(host, 102, "compile")).LeaseId.ShouldBe(grant.LeaseId);
        time.Advance(TimeSpan.FromSeconds(20));
        using var released = await host.Http.DeleteAsync($"build-slots/{grant.LeaseId}");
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
    }

    [Test]
    public async Task Rejects_overlong_windows_and_excludes_expired_events()
    {
        var time = new FakeTimeProvider(Start);
        await using var host = await OpenAsync(time);
        var old = await GrantAsync(host, 101, "expired");
        using var released = await host.Http.DeleteAsync($"build-slots/{old.LeaseId}");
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

    private static Task<BuildSlotTestHost> OpenAsync(FakeTimeProvider time)
    {
        var liveness = new BuildSlotBrokerTests.FakeLiveness();
        liveness.Start(101, Start.UtcDateTime);
        liveness.Start(102, Start.UtcDateTime);
        return BuildSlotTestHost.StartAsync(new()
        {
            ["SessionRunner:BuildSlots:MaxConcurrent"] = "1",
            ["SessionRunner:BuildSlots:HistoryEnabled"] = "true",
        }, liveness, time: time);
    }

    private static BuildSlotRequest Request(int pid, string label) => new(pid, Start.UtcDateTime, label);

    private static async Task<BuildSlotGrant> GrantAsync(BuildSlotTestHost host, int pid, string label)
    {
        using var response = await host.Http.PostAsJsonAsync("build-slots", Request(pid, label));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<BuildSlotGrant>())!;
    }
}
