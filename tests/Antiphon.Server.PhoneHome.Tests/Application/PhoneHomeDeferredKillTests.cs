using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

// CARD-0679 D-7. A failed remote launch whose clean-up kill cannot reach the runner used to log a
// Warning and leave a live orphan holding a seat. The kill is now recorded as a
// generation-conditional intent on the CARD-0653 kind and sent when the runner is back.
[Category("Integration")]
public class PhoneHomeDeferredKillTests
{
    private const string PendingLaunch = "Waiting for the session runner to fence the canceled resume generation.";

    private static AgentSession Stopping(string runner, DateTime generation) => new()
    {
        Id = Guid.NewGuid(), RunnerId = runner, RunnerStoreId = Guid.NewGuid(), Cwd = "/work/held",
        RunnerCwd = "/work/held", Status = SessionStatus.Stopping, DefinitionName = "fake",
        StartedAt = generation, LastSeenAt = generation, CreatedAt = generation,
    };

    private static async Task SaveWithClaimAsync(AppDbContext db, AgentSession session)
    {
        var board = new Board { Project = new Project { Name = "hold" }, Name = "hold" };
        var card = new Card { Id = Guid.NewGuid(), Board = board, Identifier = "CARD-2144",
            BoardColumn = new BoardColumn { Board = board, StateKey = "live", Name = "Live" } };
        db.Add(card);
        session.CardId = card.Id;
        db.Add(session);
        await db.SaveChangesAsync();
        card.OwnerSessionId = session.Id;
        await db.SaveChangesAsync();
    }

    [Test]
    [Arguments(5, false)]
    [Arguments(11, false)]
    [Arguments(11, true)]
    public async Task C2144_Mismatch_fences_only_the_canceled_launch(int minutes, bool replaced)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync(capabilities: new RunnerCapabilitiesDto(
            "InboxConhost", "inbox", "test", false, Features: Antiphon.SessionRunner.PhoneHomeRuntimeAdapter.StaticFeatures));
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var clock = new FakeTimeProvider();
        var generation = clock.GetUtcNow().UtcDateTime.AddHours(-1);
        var session = Stopping(host.AllowedRunnerId, generation);
        session.RunnerStoreId = host.StoreId;
        session.FailureReason = PendingLaunch;
        session.LastSeenAt = clock.GetUtcNow().UtcDateTime.AddMinutes(-minutes);
        await SaveWithClaimAsync(db, session);
        db.ChangeTracker.Clear();

        var other = generation.AddTicks(replaced ? 10 : -10);
        peer.Sessions.Add(new RunnerSessionDto(session.Id, null, other, replaced ? "Running" : "Exited",
            replaced ? null : 0, "", 0, AcceptedStartedAt: other));
        peer.ReplyAsync = async frame =>
        {
            if (frame.Operation != PhoneHomeOperation.KillGeneration) return null;
            if (replaced)
            {
                // The replacement owns this same row by the time the old generation's reply arrives.
                await using var next = new AppDbContext(options);
                await next.AgentSessions.Where(s => s.Id == session.Id).ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.StartedAt, other).SetProperty(s => s.Status, SessionStatus.Running)
                    .SetProperty(s => s.FailureReason, (string?)null));
            }
            var fenced = frame.Payload!.Value.TryGetProperty("preventLaunch", out var flag) && flag.GetBoolean();
            return Reply(frame, new RunnerKillGenerationResult(session.Id, false, KillGenerationOutcomes.Mismatch,
                other, LaunchFenced: fenced));
        };
        await PhoneHomeReconciliationTests.Build(db, host.Directory, clock).ScanAsync(default);
        await RunnerSlotService.ReconcilePendingReleasesAsync(host.Directory, new RunnerSlotStore(db),
            new EfUnitOfWork(db), default, clock);

        var kill = peer.Incoming.Single(f => f.Operation == PhoneHomeOperation.KillGeneration);
        kill.Payload!.Value.GetProperty("expectedAcceptedStartedAt").GetDateTime().ShouldBe(generation);
        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(0);
        var row = await db.AgentSessions.AsNoTracking().SingleAsync();
        row.Status.ShouldBe(replaced ? SessionStatus.Running : SessionStatus.Stopped);
        row.StartedAt.ShouldBe(replaced ? other : generation);
        row.EndedAt.ShouldBe(replaced ? null : clock.GetUtcNow().UtcDateTime);
        row.FailureReason.ShouldBe(replaced ? null : "The session runner confirmed that this process is gone.");
        (await db.Cards.AsNoTracking().SingleAsync()).OwnerSessionId.ShouldBe(replaced ? session.Id : null);
        var seats = await new SeatOccupancyStore(db).ListLiveSessionsAsync(host.AllowedRunnerId, default);
        var paths = await new WorkspaceUseAdmissionStore(db).ListLiveOwnerPathsAsync(default);
        if (replaced)
        {
            seats.ShouldContain(new SeatDesktopSession(session.Id, other));
            paths.ShouldContain(session.Cwd);
        }
        else
        {
            seats.ShouldBeEmpty();
            paths.ShouldBeEmpty();
        }
        var intents = await db.AgentIncidents.AsNoTracking().Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent).ToListAsync();
        if (minutes == 5) intents.ShouldBeEmpty();
        else intents.ShouldHaveSingleItem().FailureReason.ShouldBe("reconciled");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2144_Operator_closes_only_the_stopping_generation(bool replaced)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var clock = new FakeTimeProvider();
        var generation = clock.GetUtcNow().UtcDateTime.AddHours(-1);
        var session = Stopping("remote", replaced ? generation.AddSeconds(1) : generation);
        db.Add(session);
        var store = new RunnerSlotStore(db);
        var intent = await RunnerSlotService.RecordDeferredKillAsync(store, new EfUnitOfWork(db),
            "remote", session.Id, generation, "lost reply", default);
        await RunnerSlotService.CloseIntentAsync(store, intent, "operator", "host wiped", clock, default);

        var row = await db.AgentSessions.AsNoTracking().SingleAsync();
        row.Status.ShouldBe(replaced ? SessionStatus.Stopping : SessionStatus.Stopped);
        row.EndedAt.ShouldBe(replaced ? null : clock.GetUtcNow().UtcDateTime);
        row.FailureReason.ShouldBe(replaced ? null : "An operator recorded that this process is gone.");
    }

    [Test]
    [Arguments("offline")]
    [Arguments("legacy")]
    [Arguments("unfenced")]
    [Arguments("fenced")]
    [Arguments("upgraded")]
    [Arguments("changed-store-mismatch")]
    public async Task C2144_An_unowned_launch_stop_gets_one_intent_and_keeps_all_holds_until_proved(string outcome)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        var clock = new FakeTimeProvider();
        var queue = new AgentSessionLaunchQueue(host.App.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AgentSessionLaunchQueue>.Instance);
        var scan = PhoneHomeReconciliationTests.Build(db, host.Directory, clock, queue);
        var session = Stopping(host.AllowedRunnerId, clock.GetUtcNow().UtcDateTime.AddHours(-1));
        if (outcome is "fenced" or "unfenced") session.RunnerStoreId = host.StoreId;
        session.FailureReason = PendingLaunch;
        session.LastSeenAt = clock.GetUtcNow().UtcDateTime.AddMinutes(-10).AddTicks(10);
        if (outcome == "upgraded")
        {
            db.Add(session);
            await db.SaveChangesAsync();
        }
        else
            await SaveWithClaimAsync(db, session);
        db.ChangeTracker.Clear();
        await scan.ScanAsync(default);
        clock.Advance(TimeSpan.FromSeconds(1));
        queue.TryRegister(session.Id, session.StartedAt).ShouldBeTrue();
        await scan.ScanAsync(default);
        var intents = db.AgentIncidents.AsNoTracking().Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent);
        (await intents.CountAsync()).ShouldBe(0, "neither a recent stop nor an owned launch may escalate");
        queue.Unregister(session.Id);
        await scan.ScanAsync(default);
        var store = new RunnerSlotStore(db);
        var work = new EfUnitOfWork(db);
        await using var peer = outcome == "offline" ? null : await host.ConnectPeerAsync(capabilities:
            new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false, Features: outcome is "upgraded" or "changed-store-mismatch"
                ? Antiphon.SessionRunner.PhoneHomeRuntimeAdapter.StaticFeatures : [RunnerCapabilityFeatures.SessionGenerationV1]));
        if (peer is not null)
        {
            host.Directory.MarkRecovered(await host.WaitLiveAsync());
            peer.Reply = frame => frame.Operation == PhoneHomeOperation.KillGeneration
                ? Reply(frame, new RunnerKillGenerationResult(session.Id, false,
                    outcome == "changed-store-mismatch" ? KillGenerationOutcomes.Mismatch : KillGenerationOutcomes.Missing,
                    LaunchFenced: outcome == "fenced")) : null;
        }
        await scan.ScanAsync(default);
        var intent = (await intents.ToListAsync()).ShouldHaveSingleItem();
        var marker = $"pending:kill-generation:{host.AllowedRunnerId}:{session.StartedAt.Ticks}";
        intent.FailureReason.ShouldBe(marker);
        await HeldAsync();
        await RunnerSlotService.ReconcilePendingReleasesAsync(host.Directory, store, work, default, clock);
        if (outcome is "unfenced" or "fenced")
            peer!.Incoming.Single(f => f.Operation == PhoneHomeOperation.KillGeneration)
                .Payload!.Value.GetProperty("preventLaunch").GetBoolean().ShouldBeTrue();
        if (outcome is "legacy" or "unfenced" or "changed-store-mismatch")
        {
            if (outcome == "legacy") peer!.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
            if (outcome == "changed-store-mismatch") peer!.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(1);
            await HeldAsync();
            (await intents.SingleAsync()).FailureReason.ShouldBe(marker);
            return;
        }
        if (outcome == "offline")
            await RunnerSlotService.CloseIntentAsync(store, intent.Id, "operator", "verified teardown", clock, default);
        else
        {
            var kill = peer!.Incoming.Single(f => f.Operation == PhoneHomeOperation.KillGeneration);
            kill.Payload!.Value.GetProperty("expectedAcceptedStartedAt").GetDateTime().ShouldBe(session.StartedAt);
            (await intents.SingleAsync()).FailureReason.ShouldBe("reconciled");
        }
        (await db.AgentSessions.AsNoTracking().SingleAsync()).Status.ShouldBe(SessionStatus.Stopped);
        (await new SeatOccupancyStore(db).ListLiveSessionsAsync(host.AllowedRunnerId, default)).ShouldBeEmpty();
        (await new WorkspaceUseAdmissionStore(db).ListLiveOwnerPathsAsync(default)).ShouldBeEmpty();
        if (session.CardId.HasValue) (await db.Cards.AsNoTracking().SingleAsync()).OwnerSessionId.ShouldBeNull();

        async Task HeldAsync()
        {
            var row = await db.AgentSessions.AsNoTracking().SingleAsync();
            row.Status.ShouldBe(SessionStatus.Stopping);
            row.EndedAt.ShouldBeNull();
            row.RunnerStoreId.ShouldBe(session.RunnerStoreId);
            (await new SeatOccupancyStore(db).ListLiveSessionsAsync(host.AllowedRunnerId, default))
                .ShouldContain(new SeatDesktopSession(session.Id, session.StartedAt));
            (await new WorkspaceUseAdmissionStore(db).ListLiveOwnerPathsAsync(default)).ShouldContain(session.Cwd);
            if (session.CardId.HasValue) (await db.Cards.AsNoTracking().SingleAsync()).OwnerSessionId.ShouldBe(session.Id);
        }
    }

    [Test]
    [Arguments(true, SessionStatus.Created)]
    [Arguments(true, SessionStatus.Starting)]
    [Arguments(true, SessionStatus.Running)]
    [Arguments(true, SessionStatus.Stopping)]
    [Arguments(false, SessionStatus.Created)]
    [Arguments(false, SessionStatus.Starting)]
    [Arguments(false, SessionStatus.Running)]
    [Arguments(false, SessionStatus.Stopping)]
    public async Task C2144_Release_audit_leaves_a_later_generation_alone(bool direct, SessionStatus status)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var old = DateTime.UtcNow.AddHours(-1);
        var session = Stopping(host.AllowedRunnerId, old);
        db.Add(session);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new RunnerSlotStore(db);
        var work = new EfUnitOfWork(db);
        if (direct)
        {
            peer.ReplyAsync = async frame =>
            {
                if (frame.Operation != PhoneHomeOperation.ReleaseSlot) return null;
                await ReplaceAsync();
                return Reply(frame, new RunnerSessionDto(session.Id, null, old, "Exited", 0, "", 0, AcceptedStartedAt: old));
            };
            await RunnerSlotService.ReleaseAsync(host.Directory, store, work, host.AllowedRunnerId, session.Id, "lost", default);
        }
        else
        {
            await SeedIntentAsync(schema.ConnectionString, session.Id, "pending:" + host.AllowedRunnerId, old);
            await ReplaceAsync();
            await RunnerSlotService.ReconcilePendingReleasesAsync(host.Directory, store, work, default);
        }
        (await db.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(1);
        var row = await db.AgentSessions.AsNoTracking().SingleAsync();
        row.Status.ShouldBe(status);
        row.EndedAt.ShouldBeNull();
        row.FailureReason.ShouldBe(status == SessionStatus.Stopping ? PendingLaunch : null);

        async Task ReplaceAsync()
        {
            await using var other = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var requested = (await other.AgentIncidents.SingleAsync()).CreatedAt;
            var replacement = await other.AgentSessions.SingleAsync();
            replacement.StartedAt = requested.AddTicks(10);
            replacement.Status = status;
            replacement.FailureReason = status == SessionStatus.Stopping ? PendingLaunch : null;
            await other.SaveChangesAsync();
        }
    }

    private static PhoneHomeFrame Reply(PhoneHomeFrame frame, object payload) =>
        new(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
            JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));

    [Test]
    public async Task C2078_Deferred_kill_retries_share_one_intent_per_runner_and_generation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var sessionId = Guid.NewGuid();
        var generation = new DateTime(2026, 11, 26, 9, 0, 0, DateTimeKind.Utc);

        var retries = await Task.WhenAll(
            RecordAsync("server2", generation),
            RecordAsync("server2", generation),
            RecordAsync("server2", generation));
        var shared = retries.Distinct().ShouldHaveSingleItem();
        var replacement = await RecordAsync("server2", generation.AddMinutes(1));
        var moved = await RecordAsync("server2-temp", generation);

        await using var verify = new AppDbContext(options);
        var rows = await verify.AgentIncidents.Where(i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent)
            .Select(i => i.Id).ToListAsync();
        rows.ShouldBe([shared, replacement, moved], ignoreOrder: true);
        rows.Distinct().Count().ShouldBe(3);

        async Task<Guid> RecordAsync(string runnerId, DateTime startedAt)
        {
            await using var db = new AppDbContext(options);
            return await RunnerSlotService.RecordDeferredKillAsync(
                new RunnerSlotStore(db), new EfUnitOfWork(db), runnerId, sessionId, startedAt, "runner did not confirm the stop", CancellationToken.None);
        }
    }

    [Test]
    public async Task Kill_with_no_eligible_connection_records_a_generation_kill_intent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync();
        var live = await host.WaitLiveAsync();
        host.Directory.MarkRecovered(live);
        // The launch is acknowledged; its first ready read is never answered, and the socket drops
        // under it, so the clean-up kill finds no connection to send on.
        peer.SilentFor(PhoneHomeOperation.Snapshot);
        await using var h = await BridgeQueueHarness.CreateAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
            ConnectionString = schema.ConnectionString,
            ConfigureServices = s =>
            {
                s.AddSingleton<IAgentProtocolAdapterFactory>(sp => new AgentProtocolAdapterFactory(
                    Options.Create(new AgentRegistrySettings()),
                    sp.GetRequiredService<ISessionRunnerClient>(),
                    directory: host.Directory));
                s.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings
                {
                    KillGraceMs = 100,
                    SessionLogPath = Path.Combine(Path.GetTempPath(), $"antiphon-deferred-kill-{Guid.NewGuid():N}"),
                }));
            },
        });

        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId,
                DefinitionName = "fake",
                AgentKind = AgentKind.Raw,
                SessionBackend = SessionBackend.PtyHost,
                Status = SessionStatus.Starting,
                Cwd = h.TempRoot,
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
                RunnerId = host.AllowedRunnerId,
                RunnerStoreId = host.StoreId,
                RunnerCwd = "/work",
            });
            await db.SaveChangesAsync();
            await db.Agents.Where(a => a.Id == h.AgentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.Status, AgentStatus.Running)
                .SetProperty(a => a.PersistentSessionId, sessionId.ToString("D")));
        }

        DateTime generation;
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            var startedAt = (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId)).StartedAt;
            generation = new DateTime(startedAt.Ticks - startedAt.Ticks % 10, startedAt.Kind);
        }

        using var scope = h.Provider.CreateScope();
        var launch = scope.ServiceProvider.GetRequiredService<AgentSessionService>().LaunchInteractiveAsync(
            sessionId, h.AgentId,
            new AgentLaunchSpec("fake", AgentKind.Raw, "fake", [], new Dictionary<string, string>(), h.TempRoot, 120, 30),
            remoteControlName: null, resume: false, notes: null, CancellationToken.None);
        var ready = peer.WaitForAsync(PhoneHomeOperation.Snapshot, TimeSpan.FromSeconds(10));
        if (await Task.WhenAny(ready, launch) == launch)
            throw new InvalidOperationException(
                $"The launch ended before its first ready read: {launch.Exception?.GetBaseException()}");
        await ready;
        peer.RequestCount(PhoneHomeOperation.Launch).ShouldBe(1);
        peer.Socket.Abort();
        try
        {
            await launch.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            // The launch fails; what matters here is what its clean-up left behind.
        }

        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var intents = await verify.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent && i.SessionId == sessionId)
            .ToListAsync();
        intents.Count.ShouldBe(1, "the kill that could not be sent is recorded, not only logged");
        intents[0].FailureReason.ShouldBe($"pending:kill-generation:{host.AllowedRunnerId}:{generation.Ticks}");
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
    }

    [Test]
    public async Task Reconcile_finishes_the_intent_with_a_generation_conditional_kill_on_reconnect()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        var generation = new DateTime(2026, 9, 24, 10, 0, 0, DateTimeKind.Utc);
        var killId = Guid.NewGuid();
        var replacedId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedIntentAsync(schema.ConnectionString, killId,
            $"pending:kill-generation:{host.AllowedRunnerId}:{generation.Ticks}", now.AddMinutes(-2));
        await SeedIntentAsync(schema.ConnectionString, replacedId,
            $"pending:kill-generation:{host.AllowedRunnerId}:{generation.Ticks}", now.AddMinutes(-1));

        await using var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        // A session with the same id under another generation is a replacement, not ours to kill.
        peer.Reply = frame => frame.Operation == PhoneHomeOperation.KillGeneration && SessionIdOf(frame) == replacedId
            ? new PhoneHomeFrame(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(
                    new RunnerKillGenerationResult(replacedId, false, KillGenerationOutcomes.Mismatch, null),
                    PhoneHomeFraming.Json))
            : null;

        await using (var scheduled = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            await RunnerSlotService.ReconcilePendingReleasesAsync(host.Directory, new RunnerSlotStore(scheduled), new EfUnitOfWork(scheduled), CancellationToken.None);

        var kills = peer.Incoming
            .Where(f => f.Kind == PhoneHomeFrameKind.Request && f.Operation == PhoneHomeOperation.KillGeneration)
            .ToList();
        kills.Count(f => SessionIdOf(f) == killId).ShouldBe(1, "the pending intent is a kill, sent once on reconnect");
        kills.Count(f => SessionIdOf(f) == replacedId).ShouldBe(1);
        foreach (var kill in kills)
            kill.Payload!.Value.GetProperty("expectedAcceptedStartedAt").GetDateTime().ToUniversalTime()
                .ShouldBe(generation, "the kill is conditional on the seeded generation");
        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(0);

        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await verify.AgentIncidents.SingleAsync(i => i.SessionId == killId && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent))
            .FailureReason.ShouldBe("reconciled");
        (await verify.AgentIncidents.SingleAsync(i => i.SessionId == replacedId && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent))
            .FailureReason!.ShouldStartWith("failed:");
        (await verify.AgentIncidents.SingleAsync(i => i.SessionId == killId && i.Kind == AgentIncidentKind.RunnerSlotForceReleased))
            .Message.ShouldContain(KillGenerationOutcomes.Killed);
        (await verify.AgentIncidents.CountAsync(i => i.SessionId == replacedId && i.Kind == AgentIncidentKind.RunnerSlotForceReleased))
            .ShouldBe(0);

        // A second pass finds nothing pending and sends nothing more.
        await using (var again = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            await RunnerSlotService.ReconcilePendingReleasesAsync(host.Directory, new RunnerSlotStore(again), new EfUnitOfWork(again), CancellationToken.None);
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(2);
    }

    // Review 914a96fd D2: the recovery cycle is what makes a deferred kill land seconds after the
    // runner is back rather than at the next cron tick. Across a real reconnect, the reconcile job
    // is enqueued only once the NEW connection is dispatch-eligible, and running it sends the
    // generation kill to the new peer.
    [Test]
    public async Task Recovery_cycle_enqueues_the_slot_reconcile_after_MarkRecovered_and_the_kill_reaches_the_new_peer()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await BridgeQueueHarness.CreateAsync(new() { ConnectionString = schema.ConnectionString });
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        var jobs = new RecordingJobClient(host);
        var pump = new PhoneHomeRecoveryPump(
            host.Directory,
            Options.Create(new PhoneHomeRunnerSettings { Enabled = true, AllowedRunnerId = host.AllowedRunnerId, StandingAgentId = Guid.NewGuid(), HostWorkspaceRoot = @"C:\work", SharedSecret = host.Secret }),
            h.Provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PhoneHomeRecoveryPump>.Instance,
            jobs);
        using var cts = new CancellationTokenSource();

        await using var peerA = await host.ConnectPeerAsync();
        var liveA = await host.WaitLiveAsync();
        (await pump.RunCycleAsync(cts.Token)).ShouldBeTrue();
        // A launch clean-up kill could not be sent: the socket dropped and the intent was recorded.
        peerA.Socket.Abort();
        await WaitUntilAsync(() => !liveA.SocketOpen);
        // The socket can close before its observer exits. Join it before the disconnect cycle.
        await pump.EndPumpForTest().WaitAsync(LoadTimeoutBounds.PhoneHomeSignalWait);
        (await pump.RunCycleAsync(cts.Token)).ShouldBeFalse();
        var generation = new DateTime(2026, 9, 24, 11, 0, 0, DateTimeKind.Utc);
        var sessionId = Guid.NewGuid();
        await SeedIntentAsync(schema.ConnectionString, sessionId,
            $"pending:kill-generation:{host.AllowedRunnerId}:{generation.Ticks}", DateTime.UtcNow.AddMinutes(-2));
        var enqueuedBeforeB = jobs.Enqueued.Count;

        await using var peerB = await host.ConnectPeerAsync();
        await WaitUntilAsync(() => host.Directory.SnapshotLive() is { } l && !ReferenceEquals(l, liveA));
        var liveB = host.Directory.SnapshotLive()!;
        (await pump.RunCycleAsync(cts.Token)).ShouldBeTrue();

        jobs.Enqueued.Count.ShouldBe(enqueuedBeforeB + 1, "recovering the new connection enqueues one reconcile");
        var enqueued = jobs.Enqueued[^1];
        enqueued.Job.Type.ShouldBe(typeof(RunnerSlotReconcileJob));
        enqueued.Job.Method.Name.ShouldBe(nameof(RunnerSlotReconcileJob.ExecuteAsync));
        enqueued.State.ShouldBeOfType<EnqueuedState>();
        enqueued.LiveAtEnqueue.ShouldBeSameAs(liveB);
        enqueued.EligibleAtEnqueue.ShouldBeTrue("the job is enqueued after MarkRecovered, so it can reach the runner");
        peerB.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0, "the cycle enqueues; the job kills");

        // Hangfire runs the enqueued job.
        await using (var jobDb = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            await new RunnerSlotReconcileJob(host.Directory, new RunnerSlotStore(jobDb), new EfUnitOfWork(jobDb), NullLogger<RunnerSlotReconcileJob>.Instance)
                .ExecuteAsync(CancellationToken.None);

        var kill = peerB.Incoming.Single(f => f.Kind == PhoneHomeFrameKind.Request
            && f.Operation == PhoneHomeOperation.KillGeneration);
        SessionIdOf(kill).ShouldBe(sessionId);
        kill.Payload!.Value.GetProperty("expectedAcceptedStartedAt").GetDateTime().ToUniversalTime()
            .ShouldBe(generation);
        peerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await verify.AgentIncidents.SingleAsync(i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent))
            .FailureReason.ShouldBe("reconciled");
        cts.Cancel();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        condition().ShouldBeTrue();
    }

    private sealed record EnqueuedJob(Job Job, IState State, PhoneHomeLiveConnection? LiveAtEnqueue, bool EligibleAtEnqueue);

    /// <summary>Records each enqueue with the directory's state at that instant; runs nothing.</summary>
    private sealed class RecordingJobClient(PhoneHomeTestHost host) : IBackgroundJobClient
    {
        public List<EnqueuedJob> Enqueued { get; } = [];

        public string Create(Job job, IState state)
        {
            var live = host.Directory.SnapshotLive();
            bool eligible;
            try
            {
                host.Directory.Resolve(host.AllowedRunnerId);
                eligible = true;
            }
            catch (ServiceUnavailableException)
            {
                eligible = false;
            }

            Enqueued.Add(new EnqueuedJob(job, state, live, eligible));
            return Enqueued.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public bool ChangeState(string jobId, IState state, string expectedState) => false;
    }

    private static Guid SessionIdOf(PhoneHomeFrame frame) =>
        frame.Payload is { ValueKind: JsonValueKind.Object } payload
        && payload.TryGetProperty("sessionId", out var id)
            ? id.GetGuid()
            : Guid.Empty;

    private static async Task SeedIntentAsync(string connectionString, Guid sessionId, string state, DateTime createdAt)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString));
        db.AgentIncidents.Add(new AgentIncident
        {
            Id = Guid.NewGuid(),
            SessionId = sessionId,
            Kind = AgentIncidentKind.RunnerSlotReleaseIntent,
            Severity = AlertSeverity.Warning,
            Message = "failed remote launch clean-up",
            FailureReason = state,
            CreatedAt = createdAt,
        });
        await db.SaveChangesAsync();
    }
}
