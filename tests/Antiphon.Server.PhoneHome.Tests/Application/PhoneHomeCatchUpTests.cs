using System.Net.WebSockets;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.TestHelpers.PhoneHomeHostedRunner;

namespace Antiphon.Tests.Application;

[Category("Integration"), Category("Slow")]
public sealed class PhoneHomeCatchUpTests
{
    [Test]
    public async Task Busy_reconnect_serves_live_sessions_before_history_and_does_not_overflow()
    {
        await using var world = await World.CreateAsync();
        await using var peer = await world.Host.ConnectPeerAsync();
        var live = await world.Host.WaitLiveAsync();
        var history = world.Seed(peer, 300, ended: true);
        var working = world.Seed(peer, 6);
        await world.Db.SaveChangesAsync();
        var start = world.Clock.GetUtcNow();
        var sent = 0;
        var requests = new List<Guid>();
        TimeSpan? ready = null;
        peer.ReplyAsync = async frame =>
        {
            if (frame.Operation != PhoneHomeOperation.Transcript) return null;
            if (live.DispatchEligible) ready ??= world.Clock.GetUtcNow() - start;
            var id = Requested(frame);
            requests.Add(id);
            world.Clock.Advance(TimeSpan.FromMilliseconds(250));
            // Alternate 27 and 28 output frames per quarter second over the actual socket.
            try
            {
                while (sent < requests.Count * 110 / 4)
                {
                    var session = working[sent % working.Length];
                    await OutputAsync(peer, session, ++sent);
                }
                if (working.Contains(id))
                {
                    await peer.EmitTranscriptAsync(Entry(id, 1), peer.Epoch);
                    await peer.EmitTranscriptAsync(Entry(id, 2), peer.Epoch);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
            return null;
        };

        await world.Pump.RunCycleAsync(world.Stop.Token);
        // Every update of a replayed session is observed, so the bound is for progress, not for the whole pass.
        for (var read = 51; read <= 306; read += 51)
            await UntilAsync(() => !live.SocketOpen || peer.RequestCount(PhoneHomeOperation.Transcript) >= read,
                $"the history pass reaches request {read} or the connection breaks");
        var elapsed = world.Clock.GetUtcNow() - start;
        live.SocketOpen.ShouldBeTrue($"cut after {elapsed.TotalSeconds}s, {live.ReceivedEvents} admitted, ready={ready}");
        live.OverflowAt.ShouldBeNull();
        ready.ShouldBe(TimeSpan.FromSeconds(1.5));
        requests.Take(6).ShouldBe(working, ignoreOrder: true);
        await UntilAsync(async () => live.PendingEvents == 0 &&
            await world.Db.TranscriptEntries.CountAsync(t => history.Contains(t.AgentSessionId)) == 300,
            "all historical records commit and the FIFO drains");
        sent.ShouldBe(8415);
        live.ReceivedEvents.ShouldBe(sent + 12L);
        var accounting = live.AccountingSnapshot();
        accounting.ReleasedEvents.ShouldBe(accounting.ReceivedEvents);
        accounting.ReleasedPayloadBytes.ShouldBe(accounting.ReceivedPayloadBytes);
        foreach (var id in working)
            (await world.RowsAsync(id)).ShouldBe([Key(id, 1), Key(id, 2)]);
    }

    [Test]
    public async Task One_session_can_drain_while_another_is_ending_inside_replay()
    {
        await using var world = await World.CreateAsync();
        await using var peer = await world.Host.ConnectPeerAsync();
        var live = await world.Host.WaitLiveAsync();
        var ids = world.Seed(peer, 2);
        await world.Db.SaveChangesAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.SilentWhen(frame =>
        {
            if (frame.Operation != PhoneHomeOperation.Transcript || Requested(frame) != ids[1]) return false;
            held.TrySetResult();
            return true;
        });
        var cycle = world.Pump.RunCycleAsync(world.Stop.Token);
        try
        {
            await held.Task.WaitAsync(LoadTimeoutBounds.PhoneHomeSignalWait);
            var request = peer.Incoming.Last(f => f.Operation == PhoneHomeOperation.Transcript);
            for (var i = 1; i <= 24; i++) await OutputAsync(peer, ids[1], i);
            await peer.EmitTranscriptAsync(Entry(ids[1], 2), peer.Epoch);
            await peer.EmitAsync(new(PhoneHomeFrameKind.Event, peer.Epoch, Guid.Empty,
                EventName: SessionRunnerEventNames.SessionExited, Payload: JsonSerializer.SerializeToElement(
                    new RunnerSessionExitedEvent(ids[1], 0, "Exited", 24, world.Generation), PhoneHomeFraming.Json)));
            await peer.EmitTranscriptAsync(Entry(ids[0], 2), peer.Epoch);
            await UntilAsync(() => live.ReceivedEvents == 27, "all arrivals accounted for");
            live.PendingEvents.ShouldBeLessThanOrEqualTo(4, "at most one pending screen delta per recovering session");
            await UntilAsync(async () => (await world.RowsAsync(ids[0])).Length == 2, "independent session released");
            (await world.RowsAsync(ids[1])).ShouldBeEmpty();
            live.KnownLiveSessions().ShouldContain(ids[1]);
            await peer.EmitAsync(new(PhoneHomeFrameKind.Result, peer.Epoch, request.RequestId, request.Operation,
                JsonSerializer.SerializeToElement(peer.Transcripts[ids[1]], PhoneHomeFraming.Json)));
            (await cycle).ShouldBeTrue();
            await UntilAsync(() => live.PendingEvents == 0, "the queued exit follows its transcript");
            live.KnownLiveSessions().ShouldNotContain(ids[1]);
            foreach (var id in ids) (await world.RowsAsync(id)).ShouldBe([Key(id, 1), Key(id, 2)]);
        }
        finally
        {
            world.Stop.Cancel();
            try { await cycle; } catch (OperationCanceledException) { }
        }
    }

    [Test]
    public async Task Replacement_resumes_at_the_cut_and_rechecks_changed_and_unproved_history()
    {
        await using var world = await World.CreateAsync();
        await using var first = await world.Host.ConnectPeerAsync();
        var old = await world.Host.WaitLiveAsync();
        var ids = world.Seed(first, 5, ended: true);
        await world.Db.SaveChangesAsync();
        first.Transcripts[ids[1]] = first.Transcripts[ids[1]] with { TerminalComplete = false };
        var cut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.SilentWhen(f =>
        {
            if (f.Operation != PhoneHomeOperation.Transcript || Requested(f) != ids[3]) return false;
            cut.TrySetResult();
            return true;
        });
        var cycle = world.Pump.RunCycleAsync(world.Stop.Token);
        await cut.Task.WaitAsync(LoadTimeoutBounds.PhoneHomeSignalWait);
        await using var second = await world.Host.ConnectPeerAsync();
        var current = await world.Host.WaitLiveAsync();
        second.Sessions.AddRange(first.Sessions);
        second.Sessions[2] = second.Sessions[2] with { LastSequence = 42 };
        foreach (var id in ids) second.Transcripts[id] = first.Transcripts[id];
        foreach (var id in ids.Skip(1).Take(2))
            second.Transcripts[id] = new(id, [Entry(id, 1), Entry(id, 2)], 2, true, world.Generation);
        await cycle;
        old.DispatchEligible.ShouldBeFalse();
        await UntilAsync(async () => current.DispatchEligible || await world.Pump.RunCycleAsync(world.Stop.Token),
            "replacement admitted after prior observers joined");
        await second.EmitTranscriptAsync(Entry(ids[3], 9), old.Epoch);
        await second.EmitTranscriptAsync(Entry(ids[3], 2), second.Epoch);
        await UntilAsync(async () => current.PendingEvents == 0 && (await world.RowsAsync(ids[3])).Length == 2
            && (await world.RowsAsync(ids[1])).Length == 2 && (await world.RowsAsync(ids[4])).Length == 1,
            "resumed history persisted through its last request");
        var asked = second.Incoming.Where(f => f.Operation == PhoneHomeOperation.Transcript).Select(Requested).ToArray();
        asked.ShouldBe([ids[2], ids[3], ids[4], ids[1]]);
        (await world.RowsAsync(ids[0])).ShouldBe([Key(ids[0], 1)]);
        foreach (var id in ids.Skip(1).Take(3)) (await world.RowsAsync(id)).ShouldBe([Key(id, 1), Key(id, 2)]);
    }

    [Test]
    public async Task Two_failed_epochs_surface_one_reason_during_grace_and_recovery_clears_it()
    {
        await using var world = await World.CreateAsync();
        var alarms = new RunnerAlarmState();
        var options = Options.Create(new AlarmSettings());
        var coordinator = new RunnerAlarmCoordinator(world.Host.Directory,
            new RunnerStateAlarmExclusion(world.Host.Directory, options), alarms, null!, new RunnerAlarmStore(world.Db),
            null!, new CompletionNoteFlushQueue(), options, NullLogger<RunnerAlarmCoordinator>.Instance);
        var feed = new AttentionService(new AttentionStore(world.Db), world.Host.Local, Options.Create(new SupervisionSettings()),
            Options.Create(new DelegationSettings()), world.Clock, NullLogger<AttentionService>.Instance, alarms: alarms);
        async Task<AttentionItemDto[]> RowsAsync()
        {
            await coordinator.EvaluateRunnersAsync(world.Clock.GetUtcNow(), CancellationToken.None);
            var result = await feed.GetAsync(CancellationToken.None, includeProgressProbe: false);
            return result.Items.Where(i => i.Kind == AttentionKind.RunnerUnavailable).ToArray();
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await using var peer = await world.Host.ConnectPeerAsync();
            var live = await world.Host.WaitLiveAsync();
            world.Host.Directory.Disconnect(live, PhoneHomeProblemTypes.EventOverflow);
            world.Host.Directory.Disconnect(live, "late");
            var rows = await RowsAsync();
            alarms.Current.Episodes.Single().RaisedAt.ShouldBeNull("caller notification grace is unchanged");
            if (attempt == 1) rows.ShouldBeEmpty();
            else rows.ShouldHaveSingleItem().Evidence.ShouldContain(PhoneHomeProblemTypes.EventOverflow);
        }
        await using var recovered = await world.Host.ConnectPeerAsync();
        (await world.Pump.RunCycleAsync(world.Stop.Token)).ShouldBeTrue();
        (await RowsAsync()).ShouldBeEmpty();
        world.Host.Directory.Disconnect(await world.Host.WaitLiveAsync(), "transport_abort");
        (await RowsAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task A_session_that_ended_during_the_outage_is_read_before_dispatch_opens()
    {
        // Reconciliation closes such a row from the List alone once the runner is eligible, and the dead-session
        // sweep then fails the task without another read, because the end is proven.
        await using var world = await World.CreateAsync();
        await using var peer = await world.Host.ConnectPeerAsync();
        var history = world.Seed(peer, 3, ended: true);
        var late = world.Seed(peer, 1, ended: true, closed: false).Single();
        await world.Db.SaveChangesAsync();
        peer.SilentWhen(f => f.Operation == PhoneHomeOperation.Transcript && Requested(f) == history[0]);

        (await world.Pump.RunCycleAsync(world.Stop.Token)).ShouldBeTrue();
        (await world.RowsAsync(late)).ShouldBe([Key(late, 1)], "its last records must be stored before anyone may judge it");
        (await world.RowsAsync(history[1])).ShouldBeEmpty("closed history still waits behind eligibility");
    }

    [Test]
    public async Task Screen_output_of_a_replayed_session_is_complete_while_history_still_runs()
    {
        // Agent mentions exist only in this output, so what is dropped here is never routed.
        await using var world = await World.CreateAsync();
        await using var peer = await world.Host.ConnectPeerAsync();
        var live = await world.Host.WaitLiveAsync();
        var history = world.Seed(peer, 1, ended: true);
        var working = world.Seed(peer, 1).Single();
        await world.Db.SaveChangesAsync();
        peer.SilentWhen(f => f.Operation == PhoneHomeOperation.Transcript && Requested(f) == history[0]);
        (await world.Pump.RunCycleAsync(world.Stop.Token)).ShouldBeTrue();

        for (var i = 1; i <= 300; i++) await OutputAsync(peer, working, i);
        await UntilAsync(() => live.ReceivedEvents == 300 && live.PendingEvents == 0, "the burst is observed");
        world.OutputDeltas(working).ShouldBe(300);
        var accounting = live.AccountingSnapshot();
        accounting.ReleasedEvents.ShouldBe(accounting.ReceivedEvents);
        accounting.ReleasedPayloadBytes.ShouldBe(accounting.ReceivedPayloadBytes);
    }

    [Test]
    public async Task A_lease_that_lapses_as_recovery_is_published_does_not_strand_history()
    {
        var reader = new StatusReader();
        await using var world = await World.CreateAsync(reader);
        await using var peer = await world.Host.ConnectPeerAsync();
        var live = await world.Host.WaitLiveAsync();
        var history = world.Seed(peer, 1, ended: true).Single();
        var working = world.Seed(peer, 1).Single();
        await world.Db.SaveChangesAsync();
        peer.ReplyAsync = frame =>
        {
            if (frame.Operation == PhoneHomeOperation.Transcript && Requested(frame) == working)
                world.Clock.Advance(TimeSpan.FromSeconds(91));
            return Task.FromResult<PhoneHomeFrame?>(null);
        };
        reader.Changed = () => world.Host.Directory.Status(world.Host.AllowedRunnerId);

        await world.Pump.RunCycleAsync(world.Stop.Token);
        live.DispatchEligible.ShouldBeFalse("the lease ran out before the first reader looked");
        await peer.EmitTranscriptAsync(Entry(history, 2), peer.Epoch);
        await UntilAsync(async () => (await world.RowsAsync(history)).Length == 2 && live.PendingEvents == 0,
            "history is read and its held events are released");
        await peer.EmitAsync(new(PhoneHomeFrameKind.Heartbeat, peer.Epoch, Guid.Empty));
        await UntilAsync(async () => live.DispatchEligible || await world.Pump.RunCycleAsync(world.Stop.Token),
            "the renewed lease recovers");
    }

    private sealed class StatusReader : IRunnerEligibilityObserver
    {
        public Action? Changed { get; set; }
        void IRunnerEligibilityObserver.Changed(string runnerId) => Changed?.Invoke();
    }

    private static Guid Requested(PhoneHomeFrame f) => f.Payload!.Value.GetProperty("sessionId").GetGuid();
    private static string Key(Guid id, int n) => $"{id:N}-{n}";
    private static RunnerTranscriptEvent Entry(Guid id, int n) =>
        new(id, n, TranscriptKinds.AssistantText, Key(id, n), null, null, "assistant", $"message-{n}", null, null, null, null, null);
    private static Task OutputAsync(PhoneHomeScriptedPeer peer, Guid id, int sequence) =>
        peer.EmitAsync(new(PhoneHomeFrameKind.Event, peer.Epoch, Guid.Empty, EventName: SessionRunnerEventNames.SessionOutput,
            Payload: JsonSerializer.SerializeToElement(new RunnerOutputEvent(id, sequence, "paint"), PhoneHomeFraming.Json)));

    private sealed class World : IAsyncDisposable
    {
        private IsolatedTestSchema _schema = null!;
        private BridgeQueueHarness _runtime = null!;
        public AppDbContext Db { get; private set; } = null!;
        public PhoneHomeTestHost Host { get; private set; } = null!;
        public PhoneHomeRecoveryPump Pump { get; private set; } = null!;
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        public DateTime Generation { get; } = SessionGeneration.Normalize(DateTime.UtcNow);
        public CancellationTokenSource Stop { get; } = new();

        public static async Task<World> CreateAsync(IRunnerEligibilityObserver? observer = null)
        {
            var w = new World();
            w._schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var connection = w._schema.ConnectionString;
            w.Db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
            w.Host = await PhoneHomeTestHost.StartAsync(w.Clock, connectionString: connection, observer: observer);
            w._runtime = await BridgeQueueHarness.CreateAsync(new() { ConnectionString = connection });
            w.Pump = new(w.Host.Directory, Options.Create(new PhoneHomeRunnerSettings { Enabled = true }),
                w._runtime.Provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<PhoneHomeRecoveryPump>.Instance);
            return w;
        }

        public Guid[] Seed(PhoneHomeScriptedPeer peer, int count, bool ended = false, bool closed = true)
        {
            var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
            foreach (var id in ids)
            {
                Db.AgentSessions.Add(new AgentSession
                {
                    Id = id, DefinitionName = "grok", AgentKind = AgentKind.Grok, Cwd = "/work", Cols = 80, Rows = 24,
                    Status = ended && closed ? SessionStatus.Stopped : SessionStatus.Running, CreatedAt = Generation,
                    StartedAt = Generation, LastSeenAt = Generation, RunnerId = Host.AllowedRunnerId,
                    RunnerStoreId = Host.StoreId, RunnerCwd = "/work"
                });
                peer.Sessions.Add(new(id, 1, Generation, ended ? "Exited" : "Running", null, "", 17, AcceptedStartedAt: Generation));
                peer.Transcripts[id] = new(id, [Entry(id, 1)], 1, ended, Generation);
            }
            return ids;
        }

        public Task<string?[]> RowsAsync(Guid id) => Db.TranscriptEntries.Where(t => t.AgentSessionId == id)
            .OrderBy(t => t.Sequence).Select(t => t.Uuid).ToArrayAsync();

        public int OutputDeltas(Guid id) => _runtime.EventBus.PublishedEvents
            .Count(e => e.EventName == "AgentTextDelta" && e.Group == AgentSessionGroups.Session(id));

        public async ValueTask DisposeAsync()
        {
            Stop.Cancel();
            await Pump.EndPumpForTest();
            Stop.Dispose();
            await Host.DisposeAsync();
            await Db.DisposeAsync();
            await _runtime.DisposeAsync();
            await _schema.DisposeAsync();
        }
    }
}
