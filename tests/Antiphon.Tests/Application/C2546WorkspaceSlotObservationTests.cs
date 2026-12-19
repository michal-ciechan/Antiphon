using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using Rig = Antiphon.Tests.Application.RemoteWorkspacePreparerFixture.Rig;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>] // One loopback host and one clock. Epoch changes must be exclusive.
[Timeout(35_000)] // CARD-1660 loaded Linux p95 17.2 s, provisional proxy for CARD-2546.
public sealed class C2546WorkspaceSlotObservationTests
{
    private const string Redirect = "server2-temp";
    private static readonly Guid RedirectStore = Guid.NewGuid();
    private static readonly Guid RedirectBoot = Guid.NewGuid();
    private const string Kind = "WorkspaceSlotTransitionStuck";
    private const string Field = "workspaceSlotTransitions";
    private static readonly FakeTimeProvider Clock = new(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
    private static PhoneHomeTestHost _host = null!;

    [Before(Class)]
    public static async Task Start()
    {
        await TestDbFixture.Lifecycle.EnsureReadyAsync();
        using var phase = TestTiming.BeginFixturePhase("c2546", TestPhaseKind.HostStartup, "phone-home");
        _host = await PhoneHomeTestHost.StartAsync(Clock, configureRunnerSettings: Configure);
    }

    [After(Class)]
    public static async Task Stop()
    {
        using var phase = TestTiming.BeginFixturePhase("c2546", TestPhaseKind.HostShutdown, "phone-home");
        if (_host is not null) await _host.DisposeAsync();
    }

    private static void Configure(PhoneHomeRunnerSettings settings)
    {
        settings.Runners[settings.AllowedRunnerId] = RollingRunnerSettings.Entry("source", settings.SharedSecret);
        settings.Runners[Redirect] = RollingRunnerSettings.Entry("redirect", settings.SharedSecret);
    }

    private static async Task<PhoneHomeScriptedPeer> ConnectRedirectAsync()
    {
        var peer = await _host.ConnectPeerAsync(runnerId: Redirect, storeId: RedirectStore, bootId: RedirectBoot);
        _host.Directory.MarkRecovered(_host.Directory.SnapshotLive(Redirect));
        return peer;
    }

    [Test]
    public async Task EveryDeferredAnswerIsLoggedAndStillOwed(CancellationToken ct)
    {
        var reconciler = new RecordingLogger<WorkspaceSlotReleaseService>();
        var drain = new RecordingLogger<AgentTaskDispatcher>();
        var capabilities = new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false,
            Features: [RunnerCapabilityFeatures.WorkspaceSlotV1]);
        await using var peer = await _host.ConnectPeerAsync(capabilities: capabilities);
        var live = _host.Directory.SnapshotLive(_host.AllowedRunnerId).ShouldNotBeNull();
        await using var rig = await Rig.StartAsync(s => s.WorkspaceSlotsEnabled = true,
            transport: new(Clock, _host, peer, live), runnerSettings: Configure,
            configure: services =>
            {
                services.AddScoped<WorkspaceSlotReleaseService>();
                services.AddSingleton<ILogger<WorkspaceSlotReleaseService>>(reconciler);
                services.AddSingleton<ILogger<AgentTaskDispatcher>>(drain);
            });
        var terminal = await rig.SeedAsync(task =>
        {
            Bind(task, "ws-02");
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = rig.Now;
        });
        var unanswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.SilentWhen(frame => frame.Operation == PhoneHomeOperation.WorkspaceSlotRelease && unanswered.TrySetResult());
        using (var disconnected = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var pass = Reconcile(disconnected.Token);
            try { await Task.WhenAny(pass, unanswered.Task).WaitAsync(ct); }
            finally { disconnected.Cancel(); }
            await Should.ThrowAsync<OperationCanceledException>(() => pass);
            unanswered.Task.IsCompletedSuccessfully.ShouldBeTrue();
        }
        await StillOwed(terminal, "ws-02");

        // Terminal retries see an aged answer, then an old peer without age, then proof of settlement.
        var responses = new Queue<object>([
            new { outcome = "deferred", slotId = "ws-02", generation = 3, detail = "release in progress", ageSeconds = 321 },
            new { outcome = "deferred", slotId = "ws-02", generation = 3, detail = "2" },
            new { outcome = "already_free", slotId = "ws-02", generation = 3 },
            new { outcome = "deferred", slotId = "ws-01", generation = 3, detail = "1", ageSeconds = 42 },
            new { outcome = "released", slotId = "ws-01", generation = 3 },
        ]);
        peer.Reply = frame => frame.Operation == PhoneHomeOperation.WorkspaceSlotRelease && responses.TryDequeue(out var body)
            ? new(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(body, PhoneHomeFraming.Json)) : null;
        for (var i = 0; i < 2; i++)
        {
            (await Reconcile(ct)).ShouldBe(0);
            await StillOwed(terminal, "ws-02");
        }
        (await Reconcile(ct)).ShouldBe(1);
        var settled = await rig.ReadTaskAsync(terminal);
        settled.RemoteWorktreePath.ShouldBeNull();
        settled.RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);

        // An occupied redirect admits the rebind but prevents any follow-on preparation.
        await using var target = await ConnectRedirectAsync();
        await rig.SeedOccupantAsync(SessionStatus.Running);
        await using (var db = rig.NewDb())
        {
            var occupant = await db.AgentSessions.SingleAsync(ct);
            occupant.RunnerId = Redirect;
            occupant.RunnerStoreId = RedirectStore;
            await db.SaveChangesAsync(ct);
        }
        var queued = await rig.SeedAsync(task => Bind(task, "ws-01"));
        _host.Directory.ApplyState(rig.RunnerId, new(true, Clock.GetUtcNow(), "drain", Redirect, false, null, null, null));
        try
        {
            await rig.TickAsync();
            await StillOwed(queued, "ws-01");
            (await rig.EventsAsync(queued, AgentTaskEventType.Held)).ShouldContain(e =>
                e.Detail == DispatchHoldDetails.WorkspaceSlotReleasePending(rig.RunnerId, "ws-01", 3, Redirect));
            await rig.TickAsync();
            var moved = await rig.ReadTaskAsync(queued);
            moved.RunnerId.ShouldBe(Redirect);
            moved.RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);
            moved.RemoteWorktreePath.ShouldBeNull();
            target.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(0);
            target.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBe(0);
        }
        finally { _host.Directory.ApplyState(rig.RunnerId, new(false, null, null, null, false, null, null, null)); }

        var requests = peer.Incoming.Where(f => f.Operation == PhoneHomeOperation.WorkspaceSlotRelease)
            .Select(f => f.Payload!.Value.Deserialize<PhoneHomeWorkspaceSlotReleaseRequest>(PhoneHomeFraming.Json)!).ToArray();
        requests.Length.ShouldBe(6);
        requests.Take(4).ShouldAllBe(r => r == new PhoneHomeWorkspaceSlotReleaseRequest("ws-02", 3, terminal, true));
        requests.Skip(4).ShouldAllBe(r => r == new PhoneHomeWorkspaceSlotReleaseRequest("ws-01", 3, queued, false));
        peer.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(0);
        var terminalLogs = Deferred(reconciler.Entries);
        var drainLogs = Deferred(drain.Entries);
        terminalLogs.Length.ShouldBe(2, "one structured log per received terminal deferral");
        drainLogs.Length.ShouldBe(1, "one structured log per received drain deferral");
        AssertLog(terminalLogs[0], terminal, "ws-02", "321", "progress");
        AssertLog(terminalLogs[1], terminal, "ws-02", "unknown", "2");
        AssertLog(drainLogs[0], queued, "ws-01", "42", "1");

        async Task<int> Reconcile(CancellationToken token)
        {
            await using var scope = rig.Provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<WorkspaceSlotReleaseService>().ReconcileAsync(token);
        }

        async Task StillOwed(Guid task, string slot)
        {
            var row = await rig.ReadTaskAsync(task);
            row.RemoteWorktreePath.ShouldBe("/work/worktrees/" + slot);
            row.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();
            row.RunnerId.ShouldBe(rig.RunnerId);
            row.RemoteWorkspaceSlotId.ShouldBe(slot);
            row.RemoteWorkspaceSlotGeneration.ShouldBe(3);
            (await rig.EventsAsync(task, AgentTaskEventType.Warning)).ShouldNotContain(e =>
                e.Detail != null && (e.Detail.Contains(WorkspaceSlotCodes.ReleaseUnknown) || e.Detail.Contains(WorkspaceSlotCodes.ReleaseStuck)));
        }

        static void Bind(AgentTask task, string slot)
        {
            task.RemoteWorktreePath = "/work/worktrees/" + slot;
            task.RemoteWorkspaceSlotId = slot;
            task.RemoteWorkspaceSlotGeneration = 3;
        }

        static RecordingLogEntry[] Deferred(List<RecordingLogEntry> logs) =>
            logs.Where(e => e.Message.Contains("deferred", StringComparison.OrdinalIgnoreCase)).ToArray();

        void AssertLog(RecordingLogEntry line, Guid task, string slot, string age, string reason)
        {
            var fields = line.State.ToDictionary(StringComparer.OrdinalIgnoreCase);
            fields["Runner"].ShouldBe(rig.RunnerId);
            fields["Slot"].ShouldBe(slot);
            fields["Generation"]!.ToString().ShouldBe("3");
            fields["Task"]!.ToString().ShouldBe(task.ToString());
            fields["AgeSeconds"]!.ToString().ShouldBe(age);
            fields["Reason"]!.ToString()!.ShouldContain(reason);
        }
    }

    [Test]
    public async Task HeartbeatDrivesStatusAndAttentionOnlyForLiveEpoch(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var attention = new AttentionService(new AttentionStore(db), _host.Local,
            Options.Create(new SupervisionSettings()), Options.Create(new DelegationSettings { WorkspaceSlotsEnabled = true }),
            Clock, NullLogger<AttentionService>.Instance, runnerDirectory: _host.Directory);
        var id = _host.AllowedRunnerId;
        // Attention reads inventory for both runners. Establish it even when this case runs first.
        await using var target = await ConnectRedirectAsync();
        await using var peer = await _host.ConnectPeerAsync();
        _host.Directory.MarkRecovered(_host.Directory.SnapshotLive(id));
        var since = Clock.GetUtcNow().AddSeconds(-300);
        object[] sample =
        [
            new { slotId = "ws-07", generation = 4, state = "Leasing", sinceUtc = since, ageSeconds = 300 },
            new { slotId = "ws-08", generation = 6, state = "Releasing", sinceUtc = since.AddSeconds(-57), ageSeconds = 357 },
        ];
        await Emit(peer, sample);
        var observed = await Status();
        var feed = await Read();
        var status = observed.ShouldNotBeNull("live status must expose the heartbeat sample").AsArray();
        status.Count.ShouldBe(2);
        var rows = Delays(feed);
        rows.Length.ShouldBe(2);
        Count(feed).ShouldBe(2);
        Check("ws-07", 4, "Leasing", since, 300);
        Check("ws-08", 6, "Releasing", since.AddSeconds(-57), 357);
        var filtered = await Read(AlertSeverity.Error);
        Delays(filtered).ShouldBeEmpty();
        Count(filtered).ShouldBe(2);

        Clock.Advance(TimeSpan.FromSeconds(1));
        await Emit(peer, [new { slotId = "ws-07", generation = 4, state = "Leasing", sinceUtc = since, ageSeconds = 301 }]);
        var updated = Delays(await Read()).ShouldHaveSingleItem();
        updated.ConditionKey.ShouldBe(rows.Single(r => r.SinceUtc == since.UtcDateTime).ConditionKey);
        (updated.Headline + updated.Evidence).ShouldContain("301");
        await Emit(peer, []);
        (await Status()).ShouldNotBeNull().AsArray().Count.ShouldBe(0);
        await NoWarnings();

        await Emit(peer, sample);
        await Emit(peer, null);
        await Unknown();
        await Emit(peer, sample);
        Count(await Read()).ShouldBe(2);
        await using var next = await _host.ConnectPeerAsync();
        next.Epoch.ShouldBeGreaterThan(peer.Epoch);
        var live = _host.Directory.SnapshotLive(id).ShouldNotBeNull();
        _host.Directory.MarkRecovered(live);
        await Unknown();
        await Emit(next, sample, epoch: peer.Epoch);
        await Unknown();
        await Emit(next, sample);
        Count(await Read()).ShouldBe(2);
        Clock.Advance(TimeSpan.FromSeconds(91));
        await Unknown();
        await using var final = await _host.ConnectPeerAsync();
        var last = _host.Directory.SnapshotLive(id).ShouldNotBeNull();
        _host.Directory.MarkRecovered(last);
        await Emit(final, sample);
        Count(await Read()).ShouldBe(2);
        _host.Directory.Disconnect(last, "test-end");
        await Unknown();

        async Task Emit(PhoneHomeScriptedPeer sender, object[]? items, long? epoch = null)
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "heartbeat and health barrier");
            object payload = items is null ? new { capacity = 1 } : new { capacity = 1, workspaceSlotTransitions = items };
            await sender.EmitAsync(new(PhoneHomeFrameKind.Heartbeat, epoch ?? sender.Epoch, Guid.NewGuid(),
                Payload: JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json)));
            var connection = _host.Directory.SnapshotLive(id).ShouldNotBeNull();
            (await new PhoneHomeRunnerClient(connection).GetHealthAsync(ct)).ShouldNotBeNull();
        }

        async Task<JsonNode?> Status()
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "runner status");
            var json = await _host.Http.GetFromJsonAsync<JsonObject>($"/api/session-runners/{id}/status", ct);
            return json.ShouldNotBeNull()[Field];
        }

        Task<AttentionDto> Read(AlertSeverity? floor = null) =>
            attention.GetAsync(ct, includeProgressProbe: false, minSeverity: floor);

        static AttentionItemDto[] Delays(AttentionDto dto) => dto.Items.Where(row => row.Kind.ToString() == Kind).ToArray();
        static int Count(AttentionDto dto) => dto.KindCounts!.Where(row => row.Kind.ToString() == Kind).Sum(row => row.Count);

        async Task NoWarnings()
        {
            var current = await Read();
            Delays(current).ShouldBeEmpty();
            Count(current).ShouldBe(0);
        }

        async Task Unknown()
        {
            // Expiry must work before a status read can mark the connection ineligible.
            await NoWarnings();
            (await Status()).ShouldBeNull();
        }

        void Check(string slot, int generation, string state, DateTimeOffset start, int age)
        {
            var item = status.Single(node => node!["slotId"]!.GetValue<string>() == slot)!;
            item["state"]!.GetValue<string>().ShouldBe(state);
            item["generation"]!.GetValue<int>().ShouldBe(generation);
            item["sinceUtc"]!.GetValue<DateTimeOffset>().ShouldBe(start);
            item["ageSeconds"]!.GetValue<int>().ShouldBe(age);
            var row = rows.Single(r => r.SinceUtc == start.UtcDateTime);
            ((int)row.Kind).ShouldBe(68);
            row.Severity.ShouldBe(AlertSeverity.Warning);
            row.Actions.ShouldBeEmpty();
            var key = row.ConditionKey.ShouldNotBeNull();
            key.ShouldContain(id);
            key.Replace("-", "").ShouldContain(_host.StoreId.ToString("N"));
            key.ShouldContain(slot);
            key.Split(':').ShouldContain(generation.ToString());
            var text = row.Title + row.Headline + row.Evidence;
            text.ShouldContain(slot);
            text.ShouldContain(state);
            text.ShouldContain(age.ToString());
        }
    }
}
