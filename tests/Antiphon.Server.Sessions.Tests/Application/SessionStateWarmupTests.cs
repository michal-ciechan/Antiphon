using Antiphon.Server.Composition;
using System.Data.Common;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
public class SessionStateWarmupTests
{
    [Test]
    public async Task Concurrent_cold_readers_share_one_bounded_statement()
    {
        await using var f = await SessionStateTestFixture.CreateAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            f.Store.ReadBatchAsync([f.SessionId, f.OtherId], default)));
        f.SeedQueries.ShouldBe(1);
        results.ShouldAllBe(r => r.Count == 2 && r[f.SessionId].Readiness == SessionStateReadiness.Ready);
        await f.Store.WarmAsync(default); f.SeedQueries.ShouldBe(1);
        f.Commands.Snapshot()["seed"].ShouldBe(1);
        f.Commands.Snapshot()["pins"].ShouldBe(1);
    }

    [Test]
    public async Task New_container_rebuilds_committed_state_with_a_new_epoch()
    {
        await using var f = await SessionStateTestFixture.CreateAsync();
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1, "UserPrompt"), f.Event(2, "TurnEnd")]);
        var old = await f.Store.ReadAsync(f.SessionId, default);
        await using var restarted = f.NewContainer();
        var store = restarted.GetRequiredService<SessionStateStore>();
        await store.WarmAsync(default);
        var state = await store.ReadAsync(f.SessionId, default);
        state.ServerEpoch.ShouldNotBe(old.ServerEpoch); state.Count.ShouldBe(2); state.Working.ShouldBeFalse();
        state.LastSequence.ShouldBe(old.LastSequence); state.LastEntryId.ShouldBe(old.LastEntryId);
        f.Capture.Clear();
        for (var i = 0; i < 20; i++) await store.ReadAsync(f.SessionId, default);
        f.SeedQueries.ShouldBe(0);
    }

    [Test]
    public async Task Delayed_seed_cannot_overwrite_an_arriving_ingest()
    {
        ControlledLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(decorate: inner => loader = new(inner) { Pause = true });
        var seed = f.Store.ReadAsync(f.SessionId, default);
        await loader!.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var ingest = f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1)]);
        try { ingest.IsCompleted.ShouldBeFalse(); loader.Calls.ShouldBe(1, "the arriving ingest must wait for the existing seed"); }
        finally { loader.Release.TrySetResult(); }
        (await seed).Count.ShouldBe(0); (await ingest).LastStoredSeq.ShouldBe(1);
        var state = await f.Store.ReadAsync(f.SessionId, default);
        state.Count.ShouldBe(1); state.Working.ShouldBeTrue(); f.SeedQueries.ShouldBe(1);
    }

    [Test]
    public async Task Cancelled_waiter_does_not_cancel_or_poison_the_shared_load()
    {
        ControlledLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(decorate: inner => loader = new(inner) { Pause = true });
        using var caller = new CancellationTokenSource();
        var cancelled = f.Store.ReadAsync(f.SessionId, caller.Token);
        await loader!.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        caller.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled);
        var surviving = f.Store.ReadAsync(f.SessionId, default);
        loader.Release.TrySetResult();
        (await surviving).Readiness.ShouldBe(SessionStateReadiness.Ready); f.SeedQueries.ShouldBe(1);
    }

    [Test]
    public async Task Failed_load_throttles_from_completion_then_retries_without_caching_idle()
    {
        var clock = new AdvancingClock();
        ControlledLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock,
            decorate: inner => loader = new(inner) { Pause = true, Fail = true });
        var first = f.Store.ReadAsync(f.SessionId, default);
        await loader!.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(30)); loader.Release.TrySetResult();
        await Should.ThrowAsync<InvalidOperationException>(() => first);
        loader.Fail = false;
        await Should.ThrowAsync<InvalidOperationException>(() => f.Store.ReadAsync(f.SessionId, default));
        loader.Calls.ShouldBe(1);
        clock.Advance(TimeSpan.FromSeconds(6));
        (await f.Store.ReadAsync(f.SessionId, default)).Readiness.ShouldBe(SessionStateReadiness.Ready);
        loader.Calls.ShouldBe(2);
    }

    [Test]
    public async Task Warmup_isolates_a_hanging_session_and_backs_off_from_it()
    {
        var clock = new AdvancingClock();
        OneBadSessionLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock, decorate: inner => loader = new(inner));
        _ = f.Store; // the container builds the loader on first use
        loader!.Bad = f.OtherId;
        var warm = f.Store.WarmAsync(default);
        await loader.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The bad load is still running. Its neighbour can be read and written meanwhile.
        (await f.Store.ReadAsync(f.SessionId, default).WaitAsync(TimeSpan.FromSeconds(5))).Readiness.ShouldBe(SessionStateReadiness.Ready);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1)]).WaitAsync(TimeSpan.FromSeconds(5))).LastStoredSeq.ShouldBe(1);
        warm.IsCompleted.ShouldBeFalse();
        loader.Release.TrySetResult();
        await warm.WaitAsync(TimeSpan.FromSeconds(10));
        await Should.ThrowAsync<TimeoutException>(() => f.Store.ReadAsync(f.OtherId, default));
        loader.BadCalls.ShouldBe(1);

        // The next minute's pass skips it; a later one tries again and, once it loads, it is ordinary.
        clock.Advance(TimeSpan.FromMinutes(1));
        await f.Store.WarmAsync(default);
        loader.BadCalls.ShouldBe(1, "maintenance must not pay for the same failure every minute");
        clock.Advance(TimeSpan.FromMinutes(1.5));
        await f.Store.WarmAsync(default);
        loader.BadCalls.ShouldBe(2);
        clock.Advance(TimeSpan.FromMinutes(2.5));
        await f.Store.WarmAsync(default);
        loader.BadCalls.ShouldBe(2, "the second wait is longer than the first");
        // Only maintenance waits: a reader who needs the session retries it after the ordinary throttle.
        loader.Bad = null;
        (await f.Store.ReadAsync(f.OtherId, default)).Readiness.ShouldBe(SessionStateReadiness.Ready);
    }

    [Test]
    public async Task Batch_read_failure_faults_only_the_session_that_caused_it()
    {
        OneBadSessionLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(decorate: inner => loader = new(inner));
        _ = f.Store; // the container builds the loader on first use
        loader!.Bad = f.OtherId;
        loader.Release.TrySetResult();
        await Should.ThrowAsync<TimeoutException>(() => f.Store.ReadBatchAsync([f.SessionId, f.OtherId], default));
        var calls = loader.Calls;
        (await f.Store.ReadAsync(f.SessionId, default)).Readiness.ShouldBe(SessionStateReadiness.Ready);
        loader.Calls.ShouldBe(calls, "the neighbour is already loaded");
        await Should.ThrowAsync<TimeoutException>(() => f.Store.ReadAsync(f.OtherId, default));
    }

    [Test]
    public async Task Startup_survives_a_session_that_cannot_be_loaded_without_calling_it_ready()
    {
        OneBadSessionLoader? loader = null;
        var log = new RecordingLogger<SessionStateStore>();
        await using var f = await SessionStateTestFixture.CreateAsync(decorate: inner => loader = new(inner),
            configure: services => services.AddSingleton<Microsoft.Extensions.Logging.ILogger<SessionStateStore>>(log));
        _ = f.Store; // the container builds the loader on first use
        loader!.Bad = f.OtherId;
        loader.Release.TrySetResult();
        var warmup = new Antiphon.Server.Infrastructure.Supervision.SessionStateWarmupService(f.Store,
            NullLogger<Antiphon.Server.Infrastructure.Supervision.SessionStateWarmupService>.Instance);
        await warmup.StartAsync(default);
        await warmup.FirstPass.WaitAsync(TimeSpan.FromSeconds(20));
        try
        {
            var calls = loader.Calls;
            (await f.Store.ReadAsync(f.SessionId, default)).Readiness.ShouldBe(SessionStateReadiness.Ready);
            loader.Calls.ShouldBe(calls, "the startup barrier covers every session that did load");
            await Should.ThrowAsync<TimeoutException>(() => f.Store.ReadAsync(f.OtherId, default));
            log.Entries.ShouldContain(e => e.Message.Contains(f.OtherId.ToString()));
            log.Entries.ShouldNotContain(e => e.Message.Contains(f.SessionId.ToString()));
        }
        finally { await warmup.StopAsync(default); }
    }

    [Test]
    public async Task Startup_returns_while_pins_are_unread_and_a_cold_reader_still_sees_the_session_working()
    {
        PausedPinLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(decorate: inner => loader = new(inner));
        await using (var db = f.Db())
        {
            var now = DateTime.UtcNow;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = f.SessionId, Sequence = 1, Kind = "UserPrompt",
                Text = "synthetic work", Timestamp = now, CreatedAt = now
            });
            await db.SaveChangesAsync();
        }
        f.Capture.Clear();
        _ = f.Store;
        var warmup = new Antiphon.Server.Infrastructure.Supervision.SessionStateWarmupService(f.Store,
            NullLogger<Antiphon.Server.Infrastructure.Supervision.SessionStateWarmupService>.Instance);
        var started = warmup.StartAsync(default);
        try
        {
            await loader!.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The web host is registered after this service. StartAsync has to return while the pin
            // read is still outstanding, or listen waits out the whole warm.
            started.IsCompleted.ShouldBeTrue();
            (await f.Store.IsWorkingAsync(f.SessionId, default)).ShouldBeTrue();
            var cold = await f.Store.ReadAsync(f.SessionId, default);
            cold.Working.ShouldBeTrue();
            cold.Count.ShouldBe(1);
            cold.LastKind.ShouldBe("UserPrompt");
            var seeds = f.SeedQueries;
            loader.Release.TrySetResult();
            await warmup.FirstPass.WaitAsync(TimeSpan.FromSeconds(20));
            var warm = await f.Store.ReadAsync(f.SessionId, default);
            warm.Working.ShouldBe(cold.Working);
            warm.Count.ShouldBe(cold.Count);
            warm.LastSequence.ShouldBe(cold.LastSequence);
            warm.LastKind.ShouldBe(cold.LastKind);
            warm.Readiness.ShouldBe(cold.Readiness);
            f.SeedQueries.ShouldBe(seeds + 1, "the session already read is not seeded again; its pinned neighbour is");
        }
        finally
        {
            loader!.Release.TrySetResult();
            await warmup.StopAsync(default);
        }
    }

    [Test]
    public async Task Warmup_stops_after_three_failed_sessions_and_the_next_pass_loads_the_rest()
    {
        var clock = new AdvancingClock();
        FleetLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock, decorate: inner => loader = new(inner));
        var fleet = await AddRunningSessionsAsync(f, 18); // 20 with the fixture's own two
        _ = f.Store;
        loader!.Fail = true;
        await f.Store.WarmAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        // Three failures end the pass; loads that were already under way may still finish.
        loader.Loaded.Count.ShouldBeInRange(3, 6);
        var attempted = loader.Loaded.ToHashSet();

        loader.Fail = false;
        loader.Loaded.Clear();
        clock.Advance(TimeSpan.FromMinutes(1));
        await f.Store.WarmAsync(default);
        loader.Loaded.Order().ShouldBe(fleet.Except(attempted).Order(), "sessions that were never asked for owe no back-off");
        loader.Loaded.Clear();
        clock.Advance(TimeSpan.FromMinutes(1.5));
        await f.Store.WarmAsync(default);
        loader.Loaded.Order().ShouldBe(attempted.Order());
        (await f.Store.ReadBatchAsync(fleet, default)).Values.ShouldAllBe(s => s.Readiness == SessionStateReadiness.Ready);
    }

    [Test]
    public async Task Warmup_runs_at_most_four_loads_at_once()
    {
        FleetLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(decorate: inner => loader = new(inner));
        var fleet = await AddRunningSessionsAsync(f, 18);
        _ = f.Store;
        loader!.Hold = TimeSpan.FromMilliseconds(100);
        await f.Store.WarmAsync(default);
        loader.Loaded.Count.ShouldBe(fleet.Length);
        loader.MaxActive.ShouldBe(4);
    }

    [Test]
    public async Task Warmup_loads_live_sessions_before_ended_ones()
    {
        FleetLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(decorate: inner => loader = new(inner));
        var ended = (await AddRunningSessionsAsync(f, 20)).Except([f.SessionId, f.OtherId]).ToArray();
        await using var db = f.Db();
        await db.AgentSessions.Where(s => ended.Contains(s.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SessionStatus.Failed));
        db.SessionQueuedMessages.AddRange(ended.Select(id => new SessionQueuedMessage
            { Id = Guid.NewGuid(), AgentSessionId = id, Sequence = 1, Body = "owed", CreatedAt = DateTime.UtcNow }));
        await db.SaveChangesAsync();
        var live = (await AddRunningSessionsAsync(f, 6)).ToHashSet();
        _ = f.Store;
        await f.Store.WarmAsync(default);
        loader!.Loaded.Count.ShouldBe(ended.Length + live.Count);
        // Four loads overlap, so up to three ended sessions can be recorded among the last live ones.
        loader.Loaded.Select((id, i) => (id, i)).Where(x => live.Contains(x.id)).Max(x => x.i).ShouldBeLessThan(live.Count + 3);
    }

    [Test]
    public async Task Warmup_back_off_grows_to_thirty_minutes_and_no_further()
    {
        var clock = new AdvancingClock();
        OneBadSessionLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock, decorate: inner => loader = new(inner));
        _ = f.Store;
        loader!.Bad = f.OtherId;
        loader.Release.TrySetResult();
        await f.Store.WarmAsync(default);
        var calls = 1;
        loader.BadCalls.ShouldBe(calls);
        foreach (var minutes in new[] { 2, 4, 8, 16, 30, 30, 30 })
        {
            clock.Advance(TimeSpan.FromMinutes(minutes - 0.5));
            await f.Store.WarmAsync(default);
            loader.BadCalls.ShouldBe(calls, $"still inside the {minutes}-minute wait");
            clock.Advance(TimeSpan.FromMinutes(0.6));
            await f.Store.WarmAsync(default);
            loader.BadCalls.ShouldBe(++calls, $"the {minutes}-minute wait is over");
        }
    }

    [Test]
    public async Task Warmup_does_not_count_a_failure_another_reader_already_had()
    {
        var clock = new AdvancingClock();
        FleetLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock, decorate: inner => loader = new(inner));
        var fleet = await AddRunningSessionsAsync(f, 18);
        _ = f.Store;
        loader!.Fail = true;
        var failed = fleet.Take(5).ToHashSet();
        foreach (var id in failed) await Should.ThrowAsync<TimeoutException>(() => f.Store.ReadAsync(id, default));
        loader.Fail = false;
        loader.Loaded.Clear();
        // Inside the readers' throttle: no query runs for those five, so they neither stop the pass nor back off.
        await f.Store.WarmAsync(default);
        loader.Loaded.Order().ShouldBe(fleet.Except(failed).Order());
        loader.Loaded.Clear();
        clock.Advance(TimeSpan.FromMinutes(1));
        await f.Store.WarmAsync(default);
        loader.Loaded.Order().ShouldBe(failed.Order());
    }

    [Test]
    public async Task An_unread_session_keeps_the_idle_grace_after_its_pin_ends()
    {
        var clock = new AdvancingClock();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock);
        await f.Store.WarmAsync(default);
        for (var minute = 0; minute < 20; minute++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await f.Store.WarmAsync(default);
        }
        await using var db = f.Db();
        await db.AgentSessions.Where(s => s.Id == f.OtherId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SessionStatus.Stopped));
        clock.Advance(TimeSpan.FromMinutes(1));
        await f.Store.WarmAsync(default);
        f.Store.CachedCount.ShouldBe(2, "the pass that ends the pin must not also evict the session");
        clock.Advance(TimeSpan.FromMinutes(16));
        await f.Store.WarmAsync(default);
        f.Store.CachedCount.ShouldBe(1);
    }

    [Test]
    public async Task A_relaunch_writes_its_restart_boundary_right_after_a_failed_seed()
    {
        OneBadSessionLoader? loader = null;
        await using var f = await SessionStateTestFixture.CreateAsync(clock: new AdvancingClock(), decorate: inner => loader = new(inner));
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1)]);
        // A restarted server whose first seed of this session failed.
        await using var restarted = f.NewContainer();
        var store = restarted.GetRequiredService<SessionStateStore>();
        loader!.Bad = f.SessionId;
        loader.Release.TrySetResult();
        await store.WarmAsync(default);
        loader.Bad = null;
        await Should.ThrowAsync<TimeoutException>(() => store.ReadAsync(f.SessionId, default));
        (await restarted.GetRequiredService<AgentSessionRuntime>().WriteRestartBoundaryIfInterruptedAsync(f.SessionId, default))
            .ShouldBeTrue("nothing asks again later, so the readers' throttle must not cost the boundary");
        (await store.ReadAsync(f.SessionId, default)).Working.ShouldBeFalse();
    }

    [Test]
    public async Task Retention_and_session_delete_reseed_before_returning()
    {
        await using var f = await SessionStateTestFixture.CreateAsync();
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1)]);
        await using var db = f.Db();
        var old = DateTime.UtcNow.AddDays(-200);
        await db.AgentSessions.Where(s => s.Id == f.SessionId).ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.Status, SessionStatus.Stopped).SetProperty(x => x.LastSeenAt, old));
        await db.TranscriptEntries.Where(t => t.AgentSessionId == f.SessionId).ExecuteUpdateAsync(t => t.SetProperty(x => x.CreatedAt, old));
        // These setup-only raw edits precede the production mutation under test. Reseed metadata.
        using (var lease = await f.Store.BeginWriteAsync(f.SessionId, default)) await lease.ReconcileAsync(false, default);
        var before = await f.Store.ReadAsync(f.SessionId, default);
        // CARD-1259 retention deliberately holds transcripts with outstanding action custody.
        // Complete this fixture's effects before exercising the no-debt retention path.
        await f.Services.GetRequiredService<SessionRuntimeActionCoordinator>().DrainPageAsync(f.SessionId, default);
        (await db.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId == f.SessionId)).ShouldBeFalse();
        var audit = Options.Create(new AuditSettings());
        var retention = new DataRetentionService(new DataRetentionStore(db, new EfUnitOfWork(db)), new EfUnitOfWork(db), Options.Create(new RetentionSettings()), audit,
            TimeProvider.System, NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), audit), f.Store);
        (await retention.PruneTranscriptsAsync(default)).ShouldBe(1);
        var empty = await f.Store.ReadAsync(f.SessionId, default);
        empty.Count.ShouldBe(0); empty.LastSequence.ShouldBe(0); empty.Working.ShouldBeFalse();
        empty.ResetEpoch.ShouldBeGreaterThan(before.ResetEpoch); empty.Readiness.ShouldBe(SessionStateReadiness.Ready);
        (await retention.PruneSessionsAsync(default)).ShouldBe(1);
        var missing = await f.Store.ReadAsync(f.SessionId, default);
        missing.Readiness.ShouldBe(SessionStateReadiness.Missing); missing.ResetEpoch.ShouldBeGreaterThan(empty.ResetEpoch);
    }

    [Test]
    public async Task Terminal_eviction_preserves_active_and_waiting_gates()
    {
        var clock = new AdvancingClock();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock,
            settings: new SessionStateSettings { TerminalIdleMinutes = 1 });
        await using var db = f.Db();
        await db.AgentSessions.Where(s => s.Id == f.OtherId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SessionStatus.Stopped));
        await f.Store.ReadBatchAsync([f.SessionId, f.OtherId], default);
        using var held = await f.Store.BeginWriteAsync(f.OtherId, default);
        var waiting = f.Store.ReadAsync(f.OtherId, default);
        clock.Advance(TimeSpan.FromMinutes(2));
        await f.Store.ReadAsync(f.SessionId, default);
        f.Store.CachedCount.ShouldBe(2); waiting.IsCompleted.ShouldBeFalse(); f.SeedQueries.ShouldBe(1);
        held.Dispose(); await waiting;
        clock.Advance(TimeSpan.FromMinutes(2));
        await f.Store.ReadAsync(f.SessionId, default);
        f.Store.CachedCount.ShouldBe(1);
        f.Capture.Clear(); await f.Store.ReadAsync(f.SessionId, default); f.SeedQueries.ShouldBe(0);
        await f.Store.ReadAsync(f.OtherId, default); f.SeedQueries.ShouldBe(1);
    }

    [Test]
    public async Task Capacity_pressure_uses_correct_uncached_reads_without_evicting_active_state()
    {
        await using var f = await SessionStateTestFixture.CreateAsync(settings: new SessionStateSettings { MaxSessions = 1 });
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1)]);
        await f.Runtime.PersistTranscriptAsync(f.OtherId, [f.Event(1) with { SessionId = f.OtherId }]);
        f.Capture.Clear();
        (await f.Store.ReadAsync(f.SessionId, default)).Working.ShouldBeTrue(); f.SeedQueries.ShouldBe(0);
        for (var i = 0; i < 2; i++) (await f.Store.ReadAsync(f.OtherId, default)).Working.ShouldBeTrue();
        f.SeedQueries.ShouldBe(2); f.Store.CachedCount.ShouldBe(1);
    }

    [Test]
    public async Task Rollback_switch_restores_SQL_reads_but_keeps_committed_ingestion()
    {
        await using var f = await SessionStateTestFixture.CreateAsync(settings: new SessionStateSettings { Enabled = false });
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1)]);
        var queue = f.Services.GetRequiredService<SessionMessageQueueService>();
        f.Capture.Clear();
        for (var i = 0; i < 2; i++) (await queue.GetQueueAsync(f.SessionId, default)).Working.ShouldBeTrue();
        f.Capture.Reads.Count(c => c.Sql.Contains("session-state.fallback")).ShouldBe(2);
        f.Commands.Snapshot()["fallback"].ShouldBe(2);
        (await f.Store.ReadAsync(f.SessionId, default)).Count.ShouldBe(1);
        await f.Runtime.WriteRestartBoundaryIfInterruptedAsync(f.SessionId, default);
        (await f.Store.ReadAsync(f.SessionId, default)).Working.ShouldBeFalse();
        (await queue.GetQueueAsync(f.SessionId, default)).Working.ShouldBeFalse();
    }

    [Test]
    public async Task Warmup_pins_a_terminal_session_owing_a_channel_reply()
    {
        var clock = new AdvancingClock();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock);
        await using var db = f.Db();
        await db.AgentSessions.Where(s => s.Id == f.OtherId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SessionStatus.Stopped));
        db.SessionQueuedMessages.Add(new Antiphon.Server.Domain.Entities.SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = f.OtherId, Sequence = 1, Body = "synthetic channel work",
            Status = QueuedMessageStatus.Sent, Origin = QueuedMessageOrigin.Channel,
            DeliveryVerdict = DeliveryVerdict.Delivered, CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        await f.Store.WarmAsync(default);
        f.Capture.Clear(); clock.Advance(TimeSpan.FromMinutes(16));
        var state = await f.Store.ReadAsync(f.OtherId, default);
        state.Pinned.ShouldBeTrue(); f.SeedQueries.ShouldBe(0);
    }

    [Test]
    public async Task Committed_board_delete_evicts_the_cached_working_entry()
    {
        var clock = new AdvancingClock();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock);
        var graph = await WarmCardSessionAsync(f);
        await using var db = f.Db();
        await Boards(db, f).DeleteAsync(graph.BoardId, default);
        await AssertDeletedSessionStaysMissingAsync(f, clock);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Board_delete_fences_a_session_insert_after_the_membership_check(bool newCard)
    {
        await using var f = await SessionStateTestFixture.CreateAsync();
        var graph = await WarmCardSessionAsync(f);
        await using var owner = f.Db();
        await using var writer = f.Db();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await writer.Database.OpenConnectionAsync(ct);
        var writerPid = ((NpgsqlConnection)writer.Database.GetDbConnection()).ProcessID;
        var card = await writer.Cards.SingleAsync(c => c.BoardId == graph.BoardId, ct);
        if (newCard)
        {
            card = new Card
            {
                Id = Guid.NewGuid(), BoardId = graph.BoardId, BoardColumnId = card.BoardColumnId,
                Identifier = "CARD-0720", Title = "concurrent"
            };
            writer.Cards.Add(card);
        }
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        writer.AgentSessions.Add(new AgentSession
        {
            Id = id, CardId = card.Id, DefinitionName = "concurrent", Status = SessionStatus.Running,
            Cwd = "/synthetic", CreatedAt = now, StartedAt = now, LastSeenAt = now
        });

        Task? insert = null;
        try
        {
            await SessionStateDeletion.RunAsync(new SessionStateDeletionStore(owner), new EfUnitOfWork(owner),
                f.Store, [graph.BoardId], async token =>
                {
                    // This callback starts exactly between the final membership read and the cascade.
                    insert = writer.SaveChangesAsync(token);
                    while (!insert.IsCompleted && !await owner.Database.SqlQuery<bool>(
                               $"SELECT pg_backend_pid() = ANY(pg_blocking_pids({writerPid})) AS \"Value\"").SingleAsync(token))
                        await Task.Delay(10, token);

                    if (insert.IsCompleted)
                    {
                        // If the insert won, make the stale Working snapshot observable.
                        await insert;
                        await f.Runtime.PersistTranscriptAsync(id, [f.Event(1) with { SessionId = id }]);
                        (await f.Store.ReadAsync(id, token)).Working.ShouldBeTrue();
                    }
                    await ProjectCascade.DeleteBoardsAsync(new ProjectCascadeStore(owner), [graph.BoardId], now, token);
                }, () => { }, ct);
        }
        finally
        {
            if (insert is not null)
            {
                try { await insert; }
                catch (DbUpdateException ex) when (ex.InnerException is PostgresException
                       { SqlState: PostgresErrorCodes.ForeignKeyViolation }) { }
            }
        }

        (await owner.Boards.AnyAsync(b => b.Id == graph.BoardId, ct)).ShouldBeFalse();
        (await owner.AgentSessions.AnyAsync(s => s.Id == id, ct)).ShouldBeFalse();
        var state = await f.Store.ReadAsync(id, ct);
        state.Working.ShouldBeFalse();
        state.Readiness.ShouldBe(SessionStateReadiness.Missing);
    }

    [Test]
    public async Task Committed_project_delete_evicts_the_cached_working_entry()
    {
        var clock = new AdvancingClock();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock);
        var graph = await WarmCardSessionAsync(f);
        await using var db = f.Db();
        await Projects(db, f).DeleteAsync(graph.ProjectId, force: true, default);
        await AssertDeletedSessionStaysMissingAsync(f, clock);
    }

    [Test]
    public async Task Rolled_back_board_delete_leaves_the_cached_snapshot()
    {
        var fault = new CommitFault { Before = true };
        await using var f = await SessionStateTestFixture.CreateAsync(fault);
        var before = await WarmCardSessionAsync(f);
        fault.Armed = true;
        await using var db = f.Db();
        var ex = await Should.ThrowAsync<Exception>(() =>
            Boards(db, f).DeleteAsync(before.BoardId, default));
        ex.ToString().ShouldContain("planned rollback");
        (await f.Store.ReadAsync(f.SessionId, default)).ShouldBe(before.Snapshot);
        await using var verify = f.Db();
        (await verify.AgentSessions.AnyAsync(s => s.Id == f.SessionId)).ShouldBeTrue();
        (await verify.TranscriptEntries.AnyAsync(t => t.AgentSessionId == f.SessionId)).ShouldBeTrue();
    }

    [Test]
    public async Task Ambiguous_project_commit_reloads_instead_of_keeping_working()
    {
        var fault = new CommitFault { After = true };
        await using var f = await SessionStateTestFixture.CreateAsync(fault);
        var graph = await WarmCardSessionAsync(f);
        fault.Armed = true;
        await using var db = f.Db();
        var ex = await Should.ThrowAsync<Exception>(() => Projects(db, f).DeleteAsync(graph.ProjectId, force: true, default));
        ex.ToString().ShouldContain("planned ambiguous commit");
        await using var verify = f.Db();
        (await verify.AgentSessions.AnyAsync(s => s.Id == f.SessionId)).ShouldBeFalse();
        var state = await f.Store.ReadAsync(f.SessionId, default);
        state.Readiness.ShouldBe(SessionStateReadiness.Missing);
        state.Working.ShouldBeFalse();
        state.Count.ShouldBe(0);
    }

    [Test]
    public async Task Cascade_delete_does_not_resurrect_a_committed_ingest()
    {
        var pause = new PauseAfterTranscriptSave();
        await using var f = await SessionStateTestFixture.CreateAsync(pause);
        var graph = await WarmCardSessionAsync(f);
        pause.Armed = true;
        var ingest = f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(2, uuid: "race-row")]);
        await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task? deleting = null;
        await using var db = f.Db();
        try
        {
            var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Store.NextGateWait = wait;
            deleting = Boards(db, f).DeleteAsync(graph.BoardId, default);
            var winner = await Task.WhenAny(deleting, wait.Task).WaitAsync(TimeSpan.FromSeconds(10));
            f.Store.NextGateWait = null;
            winner.ShouldBe(wait.Task, "cascade delete must take the session gate held by the in-flight ingest");
        }
        finally
        {
            pause.Release.TrySetResult();
        }

        await ingest;
        deleting.ShouldNotBeNull();
        await deleting;
        await using var verify = f.Db();
        (await verify.AgentSessions.AnyAsync(s => s.Id == f.SessionId)).ShouldBeFalse();
        (await verify.TranscriptEntries.AnyAsync(t => t.AgentSessionId == f.SessionId)).ShouldBeFalse();
        var state = await f.Store.ReadAsync(f.SessionId, default);
        state.Readiness.ShouldBe(SessionStateReadiness.Missing);
        state.Working.ShouldBeFalse();
        state.Count.ShouldBe(0);
        (await f.Services.GetRequiredService<SessionMessageQueueService>().GetQueueAsync(f.SessionId, default)).Working.ShouldBeFalse();
    }

    [Test]
    public async Task Retention_prune_drops_cached_working_state()
    {
        var clock = new AdvancingClock();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock);
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1)]);
        (await f.Store.ReadAsync(f.SessionId, default)).Working.ShouldBeTrue();
        await using var db = f.Db();
        var old = DateTime.UtcNow.AddDays(-200);
        await db.AgentSessions.Where(s => s.Id == f.SessionId).ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.Status, SessionStatus.Stopped).SetProperty(x => x.LastSeenAt, old));
        await db.TranscriptEntries.Where(t => t.AgentSessionId == f.SessionId)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.CreatedAt, old));
        // Leave the cached Working snapshot intact; discharge only its deferred effects.
        await f.Services.GetRequiredService<SessionRuntimeActionCoordinator>().DrainPageAsync(f.SessionId, default);
        (await db.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId == f.SessionId)).ShouldBeFalse();
        var audit = Options.Create(new AuditSettings());
        var retention = new DataRetentionService(new DataRetentionStore(db, new EfUnitOfWork(db)), new EfUnitOfWork(db), Options.Create(new RetentionSettings()), audit,
            TimeProvider.System, NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), audit), f.Store);
        (await retention.PruneTranscriptsAsync(default)).ShouldBe(1);
        for (var i = 0; i < 20; i++)
        {
            var empty = await f.Store.ReadAsync(f.SessionId, default);
            empty.Count.ShouldBe(0);
            empty.Working.ShouldBeFalse();
            empty.Readiness.ShouldBe(SessionStateReadiness.Ready);
        }

        clock.Advance(TimeSpan.FromMinutes(2));
        f.Store.CachedCount.ShouldBe(1, "continued reads keep the entry inside the idle window");
        (await f.Store.ReadAsync(f.SessionId, default)).Working.ShouldBeFalse();
        (await retention.PruneSessionsAsync(default)).ShouldBe(1);
        for (var i = 0; i < 20; i++)
        {
            var missing = await f.Store.ReadAsync(f.SessionId, default);
            missing.Readiness.ShouldBe(SessionStateReadiness.Missing);
            missing.Working.ShouldBeFalse();
            missing.Count.ShouldBe(0);
        }
    }

    private static BoardService Boards(AppDbContext db, SessionStateTestFixture f) =>
        new(new BoardStore(db), new BoardRuntimeStore(db, states: f.Store), new EfUnitOfWork(db),
            new MockEventBus(), TimeProvider.System);

    private static ProjectService Projects(AppDbContext db, SessionStateTestFixture f) =>
        new(new ProjectStore(db), new ProjectRuntimeStore(db, f.Store), new EfUnitOfWork(db), null!, Options.Create(new GithubSettings()), NullLogger<ProjectService>.Instance);

    private static async Task AssertDeletedSessionStaysMissingAsync(SessionStateTestFixture f, AdvancingClock clock)
    {
        for (var i = 0; i < 20; i++)
        {
            var state = await f.Store.ReadAsync(f.SessionId, default);
            state.Readiness.ShouldBe(SessionStateReadiness.Missing);
            state.Working.ShouldBeFalse();
            state.Count.ShouldBe(0);
        }

        clock.Advance(TimeSpan.FromMinutes(2));
        var still = await f.Store.ReadAsync(f.SessionId, default);
        still.Readiness.ShouldBe(SessionStateReadiness.Missing);
        f.Store.CachedCount.ShouldBe(1, "the missing entry is still inside the idle window, so eviction did not clear it");
        (await f.Services.GetRequiredService<SessionMessageQueueService>().GetQueueAsync(f.SessionId, default)).Working.ShouldBeFalse();
        await using var verify = f.Db();
        (await verify.AgentSessions.AnyAsync(s => s.Id == f.SessionId)).ShouldBeFalse();
    }

    private static async Task<CardGraph> WarmCardSessionAsync(SessionStateTestFixture f)
    {
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1)]);
        var snapshot = await f.Store.ReadAsync(f.SessionId, default);
        snapshot.Working.ShouldBeTrue();
        await using var db = f.Db();
        var now = DateTime.UtcNow;
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var columnId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        db.Projects.Add(new Project
        {
            Id = projectId,
            Name = "c701-" + projectId.ToString("N"),
            GitRepositoryUrl = "https://example.test/c701.git",
            LocalRepositoryPath = Path.Combine(Path.GetTempPath(), "c701-" + projectId.ToString("N")),
            CreatedAt = now,
            UpdatedAt = now
        });
        db.Boards.Add(new Board
        {
            Id = boardId, ProjectId = projectId, Name = "c701", CreatedAt = now, UpdatedAt = now
        });
        db.BoardColumns.Add(new BoardColumn
        {
            Id = columnId, BoardId = boardId, StateKey = "backlog", Name = "Backlog",
            CardStatus = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now
        });
        db.Cards.Add(new Card
        {
            Id = cardId, BoardId = boardId, BoardColumnId = columnId, Identifier = "CARD-0701",
            Title = "cache", CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();
        await db.AgentSessions.Where(s => s.Id == f.SessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CardId, cardId));
        return new CardGraph(projectId, boardId, snapshot);
    }

    private readonly record struct CardGraph(Guid ProjectId, Guid BoardId, SessionStateSnapshot Snapshot);

    private sealed class CommitFault : DbTransactionInterceptor
    {
        public bool Before { get; init; }
        public bool After { get; init; }
        public bool Armed;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Armed && Before)
            {
                Armed = false;
                throw new InvalidOperationException("planned rollback");
            }

            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Armed && After)
            {
                Armed = false;
                throw new InvalidOperationException("planned ambiguous commit");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class PauseAfterTranscriptSave : SaveChangesInterceptor
    {
        public bool Armed;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<TranscriptEntry>().Any())
            {
                Armed = false;
                Reached.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }

            return result;
        }
    }

    private sealed class ControlledLoader(ISessionStateLoader inner) : ISessionStateLoader
    {
        public bool Pause { get; init; }
        public bool Fail { get; set; }
        public int Calls;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyDictionary<Guid, SessionStateSnapshot>> LoadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var result = await inner.LoadAsync(ids, ct);
            if (Pause) { Reached.TrySetResult(); await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct); }
            if (Fail) throw new InvalidOperationException("planned seed failure");
            return result;
        }
        public Task<IReadOnlyList<Guid>> LoadPinnedIdsAsync(CancellationToken ct) => inner.LoadPinnedIdsAsync(ct);
    }

    private static async Task<Guid[]> AddRunningSessionsAsync(SessionStateTestFixture f, int count)
    {
        await using var db = f.Db();
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        db.AgentSessions.AddRange(ids.Select(id => new AgentSession
        {
            Id = id, DefinitionName = "seed", Status = SessionStatus.Running, Cwd = "/synthetic",
            CreatedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow
        }));
        await db.SaveChangesAsync();
        return [.. ids, f.SessionId, f.OtherId];
    }

    /// <summary>Records every session asked for and how many statements overlap; can fail them all.</summary>
    private sealed class FleetLoader(ISessionStateLoader inner) : ISessionStateLoader
    {
        public bool Fail;
        public TimeSpan Hold;
        public System.Collections.Concurrent.ConcurrentQueue<Guid> Loaded { get; } = new();
        public int MaxActive;
        private int _active;
        public async Task<IReadOnlyDictionary<Guid, SessionStateSnapshot>> LoadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            foreach (var id in ids) Loaded.Enqueue(id);
            var active = Interlocked.Increment(ref _active);
            for (var max = MaxActive; active > max; max = MaxActive) Interlocked.CompareExchange(ref MaxActive, active, max);
            try
            {
                if (Hold > TimeSpan.Zero) await Task.Delay(Hold, ct);
                if (Fail) throw new TimeoutException("planned seed timeout");
                return await inner.LoadAsync(ids, ct);
            }
            finally { Interlocked.Decrement(ref _active); }
        }
        public Task<IReadOnlyList<Guid>> LoadPinnedIdsAsync(CancellationToken ct) => inner.LoadPinnedIdsAsync(ct);
    }

    /// <summary>Holds the pin read so a caller can observe that startup did not wait for it.</summary>
    private sealed class PausedPinLoader(ISessionStateLoader inner) : ISessionStateLoader
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyDictionary<Guid, SessionStateSnapshot>> LoadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            inner.LoadAsync(ids, ct);

        public async Task<IReadOnlyList<Guid>> LoadPinnedIdsAsync(CancellationToken ct)
        {
            Reached.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            return await inner.LoadPinnedIdsAsync(ct);
        }
    }

    /// <summary>Any statement that includes the bad session waits for the release and then times out.</summary>
    private sealed class OneBadSessionLoader(ISessionStateLoader inner) : ISessionStateLoader
    {
        public Guid? Bad;
        public int Calls, BadCalls;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyDictionary<Guid, SessionStateSnapshot>> LoadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Bad is not { } bad || !ids.Contains(bad)) return await inner.LoadAsync(ids, ct);
            Interlocked.Increment(ref BadCalls);
            Reached.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            throw new TimeoutException("planned seed timeout");
        }
        public Task<IReadOnlyList<Guid>> LoadPinnedIdsAsync(CancellationToken ct) => inner.LoadPinnedIdsAsync(ct);
    }

    private sealed class AdvancingClock : TimeProvider
    {
        // Stands still between advances: a slow host must not use up a five-second throttle on its own.
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private TimeSpan _offset;
        public override DateTimeOffset GetUtcNow() => _start + _offset;
        public void Advance(TimeSpan by) => _offset += by;
    }
}
