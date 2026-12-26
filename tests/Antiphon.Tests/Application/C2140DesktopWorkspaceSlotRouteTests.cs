using System.Net;
using System.Net.Http.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2140 S3b-2. The operator routes for runner <c>desktop</c>: the ledger read, and the cold reset and quarantine release
/// forwarded to the direct runner with the advertised store and the coordinates its executor checks, taken from one ledger read.
/// </summary>
[Category("Integration")]
[Timeout(60_000)]
public sealed class C2140DesktopWorkspaceSlotRouteTests
{
    private static readonly Guid Store = Guid.Parse("21400000-0000-4000-8000-000000000001");
    private static readonly Guid Prep1 = Guid.Parse("21400000-0000-4000-8000-0000000000a1");
    private static readonly Guid Prep2 = Guid.Parse("21400000-0000-4000-8000-0000000000a2");
    private static readonly Guid Task1 = Guid.Parse("21400000-0000-4000-8000-0000000000b1");
    private const string DirId = "0123456789ab";

    [Test]
    public async Task C2140_Ledger_read_answers_runner_desktop_with_the_operator_token(CancellationToken ct)
    {
        var direct = new LedgerDirectSlots();
        await using var host = await PhoneHomeTestHost.StartAsync(configureServices: s => s.AddSingleton<IDirectWorkspaceSlotClient>(direct));
        var token = OperatorTokenFile.ReadOrCreate(host.OperatorTokenPath);

        (await GetAsync(host, "desktop", null, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using (var named = await GetAsync(host, "server2", token, ct))
        {
            named.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await named.Content.ReadAsStringAsync(ct)).ShouldContain("workspace_slot_ledger_desktop_only");
        }
        using (var read = await GetAsync(host, "desktop", token, ct))
        {
            read.StatusCode.ShouldBe(HttpStatusCode.OK);
            var view = (await read.Content.ReadFromJsonAsync<WorkspaceSlotLedgerView>(ct)).ShouldNotBeNull();
            view.StoreId.ShouldBe(Store);
            view.Slots.Select(slot => (slot.SlotId, slot.Generation, slot.TaskId)).ShouldBe(direct.Ledger.Slots.Select(slot => (slot.SlotId, slot.Generation, slot.TaskId)));
            view.Quarantines.ShouldHaveSingleItem().DirectoryGeneration.ShouldBe(7);
        }

        direct.Ledger = direct.Ledger with { StoreId = Guid.NewGuid() };
        using (var changed = await GetAsync(host, "desktop", token, ct))
        {
            changed.StatusCode.ShouldBe(HttpStatusCode.Conflict, "a ledger of another store is never answered as the advertised one");
            (await changed.Content.ReadAsStringAsync(ct)).ShouldContain("workspace_slot_runner_unavailable");
        }
        direct.Features = [];
        (await GetAsync(host, "desktop", token, ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict, "no slots advertised: nothing is read");
    }

    [Test]
    public async Task C2140_Desktop_cold_reset_names_one_slot_at_its_ledger_generation(CancellationToken ct)
    {
        var direct = new LedgerDirectSlots();
        await using var host = await PhoneHomeTestHost.StartAsync(configureServices: s => s.AddSingleton<IDirectWorkspaceSlotClient>(direct));
        var token = OperatorTokenFile.ReadOrCreate(host.OperatorTokenPath);
        const string route = "/api/session-runners/desktop/workspace-slots/cold-reset";

        using (var all = await host.PostOperatorAsync(route, new { all = true, reason = "rc qualification", requester = "op" }, token))
            all.StatusCode.ShouldBe(HttpStatusCode.BadRequest, "a cold reset names one slot");
        using (var both = await host.PostOperatorAsync(route, new { slots = new[] { "ws-01", "ws-02" }, reason = "rc qualification", requester = "op" }, token))
            both.StatusCode.ShouldBe(HttpStatusCode.BadRequest, "a cold reset names one slot");
        direct.ColdResets.ShouldBeEmpty();
        using (var one = await host.PostOperatorAsync(route, new { slots = new[] { "ws-01" }, reason = "stale output", requester = "op" }, token))
            one.StatusCode.ShouldBe(HttpStatusCode.OK);
        var sent = direct.ColdResets.ShouldHaveSingleItem();
        sent.StoreId.ShouldBe(Store);
        sent.Request.All.ShouldBeFalse("the direct executor takes named targets only");
        sent.Request.Targets.ShouldBe([new("ws-01", 3, Prep1)], "the named slot at its ledger generation and preparation");
        sent.Request.Slots.ShouldBe(["ws-01"]);
        (sent.Request.Requester, sent.Request.Reason).ShouldBe(("op", "stale output"));
        direct.OperatorTokens.ShouldHaveSingleItem().ShouldBe(token, "the operator token is forwarded for the runner's own check");

        using (var named = await host.PostOperatorAsync(route, new { slots = new[] { "ws-02" }, reason = "one", requester = "op" }, token))
            named.StatusCode.ShouldBe(HttpStatusCode.OK);
        direct.ColdResets[^1].Request.Targets.ShouldBe([new("ws-02", 2, Prep2)]);

        using (var never = await host.PostOperatorAsync(route, new { slots = new[] { "ws-04" }, reason = "never leased", requester = "op" }, token))
            never.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        direct.ColdResets.Count.ShouldBe(2, "a slot with no lease coordinates is refused before anything is sent");
    }

    [Test]
    public async Task C2140_Desktop_quarantine_release_proves_the_open_directory_generation(CancellationToken ct)
    {
        var direct = new LedgerDirectSlots();
        await using var host = await PhoneHomeTestHost.StartAsync(configureServices: s => s.AddSingleton<IDirectWorkspaceSlotClient>(direct));
        var token = OperatorTokenFile.ReadOrCreate(host.OperatorTokenPath);

        using (var released = await host.PostOperatorAsync($"/api/session-runners/desktop/workspace-slots/quarantine/{DirId}/release",
                   new { disposition = "Pushed", reason = "published", requester = "op" }, token))
        {
            released.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await released.Content.ReadFromJsonAsync<PhoneHomeWorkspaceSlotQuarantineReleaseResponse>(ct))!.Outcome.ShouldBe("removed");
        }
        var sent = direct.QuarantineReleases.ShouldHaveSingleItem();
        sent.StoreId.ShouldBe(Store);
        sent.Request.ShouldBe(new PhoneHomeWorkspaceSlotQuarantineReleaseRequest(DirId, "Pushed", "published (by op)", 7));
        direct.OperatorTokens.ShouldHaveSingleItem().ShouldBe(token);

        using (var closed = await host.PostOperatorAsync("/api/session-runners/desktop/workspace-slots/quarantine/abcdefabcdef/release",
                   new { disposition = "Pushed", reason = "published", requester = "op" }, token))
            closed.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using (var invalid = await host.PostOperatorAsync($"/api/session-runners/desktop/workspace-slots/quarantine/{DirId}/release",
                   new { disposition = "Discard", reason = "published", requester = "op" }, token))
            invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        direct.QuarantineReleases.Count.ShouldBe(1, "a directory that is not open, or an unknown disposition, sends nothing");
    }

    private static async Task<HttpResponseMessage> GetAsync(PhoneHomeTestHost host, string runner, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/session-runners/{runner}/workspace-slots");
        if (token is not null)
            request.Headers.TryAddWithoutValidation(OperatorTokenFile.Header, token);
        return await host.Http.SendAsync(request, ct);
    }

    /// <summary>The direct runner: a fixed ledger, and a record of each forwarded operator action.</summary>
    private sealed class LedgerDirectSlots : IDirectWorkspaceSlotClient
    {
        public string[] Features { get; set; } = [RunnerCapabilityFeatures.WorkspaceSlotV1];
        public WorkspaceSlotLedgerView Ledger { get; set; } = new(Store,
        [
            new("ws-01", "Leased", 3, Prep1, Task1, "feat/card-task-21400001", new string('a', 40), "/slots/worktrees/ws-01", DateTimeOffset.UnixEpoch, false, null),
            new("ws-02", "Free", 2, Prep2, null, null, null, "/slots/worktrees/ws-02", null, false, null),
            new("ws-03", "Failed", 1, Guid.NewGuid(), null, null, null, "/slots/worktrees/ws-03", null, false, "broken"),
            new("ws-04", "Free", 0, null, null, null, null, "/slots/worktrees/ws-04", null, false, null),
            new("ws-05", "Leased", 4, Guid.NewGuid(), Guid.NewGuid(), "feat/card-task-21400005", null, "/slots/worktrees/ws-05", null, true, null),
        ],
        [new(DirId, "ws-01", 7, "/slots/worktrees/ws-01.q1", Task1, "feat/card-task-21400001", new string('b', 40), "unpushed", 10, DateTimeOffset.UnixEpoch)]);
        public List<DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotColdResetRequest>> ColdResets { get; } = [];
        public List<DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotQuarantineReleaseRequest>> QuarantineReleases { get; } = [];
        public List<string?> OperatorTokens { get; } = [];

        public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
            Task.FromResult<RunnerCapabilitiesDto?>(new RunnerCapabilitiesDto("ModernConPty", "ModernConPty", "test", false,
                Features: Features, Platform: RunnerPlatformWire.Windows, WorkspaceStoreId: Store));
        public Task<WorkspaceSlotLedgerView> GetWorkspaceSlotLedgerAsync(CancellationToken ct) => Task.FromResult(Ledger);
        public Task<PhoneHomeWorkspaceMirrorResponse> LeaseWorkspaceSlotAsync(PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PhoneHomeWorkspacePublishResponse> PublishWorkspaceSlotAsync(DirectWorkspaceSlotPublish request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseWorkspaceSlotAsync(
            DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest> request, CancellationToken ct) => throw new NotSupportedException();

        public Task<PhoneHomeWorkspaceSlotColdResetResponse> ColdResetWorkspaceSlotsAsync(
            DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotColdResetRequest> request, string? operatorToken, CancellationToken ct)
        {
            ColdResets.Add(request);
            OperatorTokens.Add(operatorToken);
            return Task.FromResult(new PhoneHomeWorkspaceSlotColdResetResponse(request.Request.RequestId,
                [.. request.Request.Targets!.Select(target => new PhoneHomeWorkspaceSlotColdResetOutcome(target.SlotId, "pending"))]));
        }

        public Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> ReleaseWorkspaceSlotQuarantineAsync(
            DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotQuarantineReleaseRequest> request, string? operatorToken, CancellationToken ct)
        {
            QuarantineReleases.Add(request);
            OperatorTokens.Add(operatorToken);
            return Task.FromResult(new PhoneHomeWorkspaceSlotQuarantineReleaseResponse(request.Request.DirId, "removed"));
        }
    }
}
