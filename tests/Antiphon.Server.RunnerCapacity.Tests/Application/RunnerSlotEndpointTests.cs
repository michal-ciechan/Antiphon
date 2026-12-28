using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-0653: the operator release route kills the runner seat and audits the desktop row.</summary>
[Category("Integration")]
public class RunnerSlotEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Test]
    public async Task Release_stops_the_desktop_row_and_records_the_reason()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync();
        var live = await host.WaitLiveAsync();
        host.Directory.MarkRecovered(live);
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        peer.Sessions.Add(new RunnerSessionDto(sessionId, 4, now, "Running", null, "", 0));
        peer.Reply = frame =>
        {
            if (frame.Operation != PhoneHomeOperation.ReleaseSlot)
                return null;
            return new PhoneHomeFrame(
                PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(
                    new RunnerSessionDto(sessionId, 4, now, "Exited", 0, "KilledByRequest", 0),
                    PhoneHomeFraming.Json));
        };

        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using (var db = new AppDbContext(options))
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId,
                DefinitionName = "grok",
                AgentKind = AgentKind.Grok,
                Status = SessionStatus.Running,
                Cwd = "/work",
                Cols = 80,
                Rows = 24,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
                RunnerId = host.AllowedRunnerId,
                RunnerStoreId = host.StoreId,
                RunnerCwd = "/work",
            });
            await db.SaveChangesAsync();
        }

        var listed = await host.Http.GetFromJsonAsync<RunnerSlotsDto>(
            $"/api/session-runners/{host.AllowedRunnerId}/slots", Json);
        listed.ShouldNotBeNull();
        listed.DeclaredCapacity.ShouldBe(1);
        listed.Occupied.ShouldBe(1);
        listed.Slots.Single().Orphan.ShouldBeTrue();
        listed.Slots.Single().OccupiesCapacity.ShouldBeTrue();

        using var response = await host.PostOperatorAsync(
            $"/api/session-runners/{host.AllowedRunnerId}/slots/{sessionId:D}/release",
            new RunnerSlotReleaseRequest("stuck after settlement"),
            OperatorTokenFile.ReadOrCreate(host.OperatorTokenPath));
        response.EnsureSuccessStatusCode();
        var released = await response.Content.ReadFromJsonAsync<RunnerSlotReleaseDto>(Json);
        released.ShouldNotBeNull();
        released.Released.ShouldBe(1);

        await using var verify = new AppDbContext(options);
        (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Stopped);
        var incident = await verify.AgentIncidents.SingleAsync(i => i.Kind == AgentIncidentKind.RunnerSlotForceReleased);
        (await verify.AgentIncidents.SingleAsync(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent))
            .FailureReason.ShouldBe("reconciled");
        incident.SessionId.ShouldBe(sessionId);
        incident.Message.ShouldContain("stuck after settlement");
        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(1);
    }

    [Test]
    public async Task Force_release_without_the_operator_token_is_forbidden_even_from_loopback()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var sessionId = Guid.NewGuid();
        peer.Sessions.Add(new RunnerSessionDto(sessionId, 4, DateTime.UtcNow, "Running", null, "", 0));
        // The public vhost reaches Kestrel through Caddy and Vite, so every request looks local;
        // CARD-0658: X-Forwarded-* and the rewritten Host change nothing in either direction.
        host.ClientAddress = IPAddress.Loopback;
        var release = $"/api/session-runners/{host.AllowedRunnerId}/slots/{sessionId:D}/release";
        var orphans = $"/api/session-runners/{host.AllowedRunnerId}/slots/release-orphans";

        using (var none = await host.PostOperatorAsync(release, new RunnerSlotReleaseRequest("proxied"), null, proxied: true))
            ((int)none.StatusCode).ShouldBe(403);
        using (var wrong = await host.PostOperatorAsync(release, new RunnerSlotReleaseRequest("proxied"), "not-the-token", proxied: true))
            ((int)wrong.StatusCode).ShouldBe(403);
        using (var sweep = await host.PostOperatorAsync(orphans, new RunnerSlotReleaseRequest("proxied"), null, proxied: true))
            ((int)sweep.StatusCode).ShouldBe(403);
        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(0);

        // The first refusal created the file the script reads; its value is the credential.
        File.Exists(host.OperatorTokenPath).ShouldBeTrue();
        var token = OperatorTokenFile.ReadOrCreate(host.OperatorTokenPath);
        token.Length.ShouldBe(64);
        peer.Sessions.Clear();
        using var empty = await host.PostOperatorAsync(orphans, new RunnerSlotReleaseRequest("empty sweep"), token, proxied: true);
        empty.EnsureSuccessStatusCode();
    }

    [Test]
    public async Task Scheduled_reconcile_finishes_an_intent_the_in_request_reconcile_could_not()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        peer.Sessions.Add(new RunnerSessionDto(sessionId, 4, now, "Running", null, "", 0));
        peer.Reply = ReleaseDrops(peer, sessionId, now);
        await SeedRunningSessionAsync(schema.ConnectionString, sessionId, now, host.StoreId);

        await using (var db = new AppDbContext(OptionsWith(schema.ConnectionString, new FailAuditSave())))
        {
            await Should.ThrowAsync<IOException>(() => RunnerSlotService.ReleaseAsync(
                host.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), host.AllowedRunnerId, sessionId, "stuck after settlement", CancellationToken.None));
            db.ChangeTracker.Clear();
            // The in-request reconcile fails the same way; the intent must survive it.
            (await RunnerSlotService.ReconcilePendingReleasesAsync(host.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), CancellationToken.None))
                .ShouldBeEmpty();
        }

        await using (var gap = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            (await gap.AgentIncidents.SingleAsync()).FailureReason.ShouldBe("pending:grok-linux");

        await using (var scheduled = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            var job = new RunnerSlotReconcileJob(host.Directory, new RunnerSlotStore(scheduled), new EfUnitOfWork(scheduled), NullLogger<RunnerSlotReconcileJob>.Instance);
            (await job.ExecuteAsync(CancellationToken.None)).ShouldBe(1);
        }

        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(1);
        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await verify.AgentSessions.SingleAsync(session => session.Id == sessionId)).Status.ShouldBe(SessionStatus.Stopped);
        (await verify.AgentIncidents.CountAsync(incident => incident.Kind == AgentIncidentKind.RunnerSlotForceReleased))
            .ShouldBe(1);
        (await verify.AgentIncidents.SingleAsync(incident => incident.Kind == AgentIncidentKind.RunnerSlotReleaseIntent))
            .FailureReason.ShouldBe("reconciled");
    }

    [Test]
    public async Task Refused_and_still_held_releases_are_never_killed_again_by_the_reconcile()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var refusedId = Guid.NewGuid();
        var staleId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        peer.Sessions.Add(new RunnerSessionDto(refusedId, 4, now, "Running", null, "", 0));
        peer.Sessions.Add(new RunnerSessionDto(staleId, 5, now, "Running", null, "", 0));
        peer.Reply = frame => frame.Operation == PhoneHomeOperation.ReleaseSlot
            ? new PhoneHomeFrame(
                PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                ErrorCode: "unsupported_target", ErrorDetail: "custody was retained", StatusCode: 409)
            : null;
        await SeedRunningSessionAsync(schema.ConnectionString, refusedId, now, host.StoreId);
        await SeedRunningSessionAsync(schema.ConnectionString, staleId, now, host.StoreId);
        await SeedIntentAsync(schema.ConnectionString, staleId, "pending:grok-linux", now.AddMinutes(-30));

        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            await Should.ThrowAsync<ConflictException>(() => RunnerSlotService.ReleaseAsync(
                host.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), host.AllowedRunnerId, refusedId, "refused", CancellationToken.None));
        }

        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(1);
        await using (var scheduled = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            var job = new RunnerSlotReconcileJob(host.Directory, new RunnerSlotStore(scheduled), new EfUnitOfWork(scheduled), NullLogger<RunnerSlotReconcileJob>.Instance);
            (await job.ExecuteAsync(CancellationToken.None)).ShouldBe(0);
        }

        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(1);
        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await verify.AgentIncidents.SingleAsync(incident => incident.SessionId == refusedId))
            .FailureReason.ShouldBe("failed:custody was retained");
        (await verify.AgentIncidents.SingleAsync(incident => incident.SessionId == staleId))
            .FailureReason.ShouldBe("pending:grok-linux");
        (await verify.AgentIncidents.CountAsync(incident => incident.Kind == AgentIncidentKind.RunnerSlotForceReleased))
            .ShouldBe(0);
        (await verify.AgentSessions.CountAsync(session => session.Status == SessionStatus.Running)).ShouldBe(2);
    }

    [Test]
    public async Task A_refused_sweep_is_a_failure_even_when_reconcile_finishes_an_unrelated_intent()
    {
        await using var f = await RunnerSeatReleaseFixture.CreateAsync(provider: "Codex", rowless: true);
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: f.Schema.ConnectionString,
            configureServices: f.ConfigureReleaseEndpointServices);
        await using var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var earlierId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await f.Live!.SubmitAsync("safe sweep native proof");
        await f.DiscoverAsync();
        f.Live.Clock.Advance(TimeSpan.FromSeconds(120));
        // A fresh later turn invalidates the previously qualified idle generation.
        f.Live.SwallowNextEnter = true;
        await f.Live.SubmitAsync("unconfirmed input keeps custody");
        // An earlier request's release reached the runner and its audit did not save.
        await SeedRunningSessionAsync(f.Schema.ConnectionString, earlierId, now, host.StoreId);
        await SeedIntentAsync(f.Schema.ConnectionString, earlierId, "pending:grok-linux", now.AddMinutes(-5));
        await f.JobAsync(host.Directory);

        using var response = await host.PostOperatorAsync(
            "/api/session-runners/fixture/slots/release-orphans",
            new RunnerSlotReleaseRequest("sweep"),
            OperatorTokenFile.ReadOrCreate(host.OperatorTokenPath));

        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<RunnerSlotReleaseDto>(Json))!;
        result.Released.ShouldBe(0); result.Candidates.ShouldBe(1); result.Deferred.ShouldBe(1);
        result.Dispositions!.ShouldHaveSingleItem().Disposition.ShouldNotBe("Confirmed");
        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(0);
        f.Live.Child.Kills.ShouldBe(0); f.Live.ForceCommands.ShouldBe(0);
        await using var verify = f.Db();
        (await verify.AgentIncidents.SingleAsync(incident =>
                incident.SessionId == earlierId && incident.Kind == AgentIncidentKind.RunnerSlotReleaseIntent))
            .FailureReason.ShouldBe("reconciled");
        f.Live.Runtime.LiveSessionCount.ShouldBe(1);
    }

    [Test]
    public async Task One_failing_intent_does_not_block_the_others_and_a_claimed_orphan_is_left_alone()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var unreachableId = Guid.NewGuid();
        var claimedId = Guid.NewGuid();
        var goneId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var beforeRelease = now.AddMinutes(-4);
        await SeedRunningSessionAsync(schema.ConnectionString, claimedId, beforeRelease, host.StoreId);
        await SeedRunningSessionAsync(schema.ConnectionString, goneId, beforeRelease, host.StoreId);
        await SeedOpenTaskAsync(schema.ConnectionString, claimedId, now);
        await SeedIntentAsync(schema.ConnectionString, unreachableId, "pending:ghost-runner", now.AddMinutes(-3));
        await SeedIntentAsync(schema.ConnectionString, claimedId, "pending:orphan:grok-linux", now.AddMinutes(-2));
        await SeedIntentAsync(schema.ConnectionString, goneId, "pending:grok-linux", now.AddMinutes(-1));

        await using (var scheduled = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            var finished = await RunnerSlotService.ReconcilePendingReleasesAsync(
                host.Directory, new RunnerSlotStore(scheduled), new EfUnitOfWork(scheduled), CancellationToken.None);
            finished.ShouldBe([goneId]);
        }

        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(0);
        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await verify.AgentIncidents.SingleAsync(incident => incident.SessionId == unreachableId))
            .FailureReason.ShouldBe("pending:ghost-runner");
        (await verify.AgentIncidents.SingleAsync(incident => incident.SessionId == claimedId))
            .FailureReason!.ShouldStartWith("failed:");
        (await verify.AgentSessions.SingleAsync(session => session.Id == claimedId)).Status.ShouldBe(SessionStatus.Running);
        (await verify.AgentSessions.SingleAsync(session => session.Id == goneId)).Status.ShouldBe(SessionStatus.Stopped);
        (await verify.AgentIncidents.SingleAsync(incident =>
                incident.SessionId == goneId && incident.Kind == AgentIncidentKind.RunnerSlotReleaseIntent))
            .FailureReason.ShouldBe("reconciled");
    }

    [Test]
    public async Task Release_orphans_skips_a_seat_claimed_after_the_list()
    {
        await using var f = await RunnerSeatReleaseFixture.CreateAsync(provider: "Codex", rowless: true);
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: f.Schema.ConnectionString,
            configureServices: f.ConfigureReleaseEndpointServices);
        var sessionId = f.Live!.SessionId;
        await f.Live.SubmitAsync("rowless before claim");
        await f.DiscoverAsync(); f.Live.Clock.Advance(TimeSpan.FromSeconds(120));
        f.Directory.Inventory = async () =>
        {
            var listed = await f.Live.Client.ListAsync(default);
            await SeedRunningSessionAsync(f.Schema.ConnectionString, sessionId, f.Now.AddHours(-1), f.Directory.StoreId,
                runnerId: "fixture");
            await SeedOpenTaskAsync(f.Schema.ConnectionString, sessionId, f.Now,
                runnerId: "fixture", status: AgentTaskStatus.Dispatched);
            return new RunnerInventory.Available(listed);
        };
        using var response = await host.PostOperatorAsync("/api/session-runners/fixture/slots/release-orphans",
            new RunnerSlotReleaseRequest("sweep"), OperatorTokenFile.ReadOrCreate(host.OperatorTokenPath));
        response.EnsureSuccessStatusCode();
        var released = (await response.Content.ReadFromJsonAsync<RunnerSlotReleaseDto>(Json))!;
        released.Released.ShouldBe(0); released.Deferred.ShouldBe(1);
        released.Dispositions!.ShouldHaveSingleItem().Disposition.ShouldBe("Owned");
        f.Live.Child.Kills.ShouldBe(0); f.Live.ForceCommands.ShouldBe(0);
        await using var verify = f.Db();
        (await verify.AgentTasks.CountAsync(task =>
            task.AgentSessionId == sessionId && task.Status == AgentTaskStatus.Dispatched)).ShouldBe(1);
        (await verify.AgentSessions.SingleAsync(session => session.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task Failed_audit_save_is_reconciled_without_a_second_release()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        peer.Sessions.Add(new RunnerSessionDto(sessionId, 4, now, "Running", null, "", 0));
        peer.Reply = frame =>
        {
            if (frame.Operation != PhoneHomeOperation.ReleaseSlot)
                return null;
            peer.Sessions.RemoveAll(session => session.SessionId == sessionId);
            return new PhoneHomeFrame(
                PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(
                    new RunnerSessionDto(sessionId, 4, now, "Exited", 0, "KilledByRequest", 0),
                    PhoneHomeFraming.Json));
        };
        await SeedRunningSessionAsync(schema.ConnectionString, sessionId, now, host.StoreId);

        await using (var db = new AppDbContext(OptionsWith(schema.ConnectionString, new FailAuditSave())))
        {
            await Should.ThrowAsync<IOException>(() => RunnerSlotService.ReleaseAsync(
                host.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), host.AllowedRunnerId, sessionId, "stuck after settlement", CancellationToken.None));
        }

        await using (var gap = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            (await gap.AgentSessions.SingleAsync(session => session.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
            (await gap.AgentIncidents.SingleAsync()).Kind.ShouldBe(AgentIncidentKind.RunnerSlotReleaseIntent);
        }

        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(1);
        await using var reconcile = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var finished = await RunnerSlotService.ReconcilePendingReleasesAsync(
            host.Directory, new RunnerSlotStore(reconcile), new EfUnitOfWork(reconcile), CancellationToken.None);
        finished.ShouldBe([sessionId]);
        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(1);

        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await verify.AgentSessions.SingleAsync(session => session.Id == sessionId)).Status.ShouldBe(SessionStatus.Stopped);
        (await verify.AgentIncidents.SingleAsync(incident => incident.Kind == AgentIncidentKind.RunnerSlotForceReleased))
            .Message.ShouldContain("stuck after settlement");
        (await verify.AgentIncidents.SingleAsync(incident => incident.Kind == AgentIncidentKind.RunnerSlotReleaseIntent))
            .FailureReason.ShouldBe("reconciled");
    }

    [Test]
    public async Task C1124_Slots_mark_a_live_blocked_owner_owned_and_carry_its_park()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var seatA = Guid.NewGuid();
        var seatB = Guid.NewGuid();
        var taskA = Guid.NewGuid();
        var taskB = Guid.NewGuid();
        var parkId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        const string canary = "c1124-worktree-canary-/srv/do-not-leak";
        peer.Sessions.Add(new RunnerSessionDto(seatA, 4, now, "Running", null, "", 0));
        peer.Sessions.Add(new RunnerSessionDto(seatB, 5, now, "Running", null, "", 0));

        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using (var db = new AppDbContext(options))
        {
            db.AgentSessions.AddRange(
                RunningSession(seatA, now, host.StoreId, host.AllowedRunnerId),
                RunningSession(seatB, now, host.StoreId, host.AllowedRunnerId));
            db.AgentTasks.AddRange(
                OpenTask(taskA, seatA, now, AgentTaskStatus.Blocked, attempt: 1),
                OpenTask(taskB, seatB, now, AgentTaskStatus.Succeeded, attempt: 1));
            db.AgentTaskParks.Add(new AgentTaskPark
            {
                Id = parkId,
                TaskId = taskA,
                Attempt = 1,
                BlockEventId = Guid.NewGuid(),
                TaskConcurrencyToken = Guid.NewGuid(),
                State = AgentTaskParkState.Requested,
                ReasonCode = "park_requested",
                SyncState = AgentTaskParkSyncState.NotRequired,
                WorktreePath = canary,
                PublicationReceiptId = null,
                BlockedAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var before = await SlotSnapshotAsync(options);
        using var response = await host.Http.GetAsync($"/api/session-runners/{host.AllowedRunnerId}/slots");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        body.ShouldNotContain(canary);
        var listed = JsonSerializer.Deserialize<RunnerSlotsDto>(body, Json);
        listed.ShouldNotBeNull();
        listed.Occupied.ShouldBe(2);
        var owned = listed.Slots.Single(slot => slot.SessionId == seatA);
        owned.Orphan.ShouldBeFalse();
        owned.OccupiesCapacity.ShouldBeTrue();
        owned.OpenTaskId.ShouldBe(taskA);
        owned.Park.ShouldBe(new RunnerSlotParkDto(parkId, "Requested", "park_requested", null, "NotRequired"));
        var settled = listed.Slots.Single(slot => slot.SessionId == seatB);
        settled.Orphan.ShouldBeTrue();
        settled.OpenTaskId.ShouldBeNull();
        settled.Park.ShouldBeNull();

        var after = await SlotSnapshotAsync(options);
        after.ShouldBe(before);
        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
    }

    [Test]
    public async Task C1124_Reconcile_fails_an_orphan_sweep_intent_claimed_by_a_blocked_owner()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var blockedId = Guid.NewGuid();
        var succeededId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var beforeRelease = now.AddMinutes(-3);
        await SeedRunningSessionAsync(schema.ConnectionString, blockedId, beforeRelease, host.StoreId);
        await SeedRunningSessionAsync(schema.ConnectionString, succeededId, beforeRelease, host.StoreId);
        await SeedOpenTaskAsync(schema.ConnectionString, blockedId, now, status: AgentTaskStatus.Blocked, attempt: 2);
        await SeedOpenTaskAsync(schema.ConnectionString, succeededId, now, status: AgentTaskStatus.Succeeded);
        await SeedIntentAsync(schema.ConnectionString, blockedId, "pending:orphan:grok-linux", now.AddMinutes(-2));
        await SeedIntentAsync(schema.ConnectionString, succeededId, "pending:orphan:grok-linux", now.AddMinutes(-1));

        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            var finished = await RunnerSlotService.ReconcilePendingReleasesAsync(
                host.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), CancellationToken.None);
            finished.ShouldBe([succeededId]);
        }

        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await verify.AgentIncidents.SingleAsync(incident => incident.SessionId == blockedId))
            .FailureReason!.ShouldStartWith("failed:");
        (await verify.AgentSessions.SingleAsync(session => session.Id == blockedId)).Status.ShouldBe(SessionStatus.Running);
        (await verify.AgentIncidents.SingleAsync(incident =>
                incident.SessionId == succeededId && incident.Kind == AgentIncidentKind.RunnerSlotReleaseIntent))
            .FailureReason.ShouldBe("reconciled");
        (await verify.AgentSessions.SingleAsync(session => session.Id == succeededId)).Status.ShouldBe(SessionStatus.Stopped);
    }

    private static Func<PhoneHomeFrame, PhoneHomeFrame?> ReleaseDrops(
        PhoneHomeScriptedPeer peer, Guid sessionId, DateTime now) => frame =>
    {
        if (frame.Operation != PhoneHomeOperation.ReleaseSlot)
            return null;
        peer.Sessions.RemoveAll(session => session.SessionId == sessionId);
        return new PhoneHomeFrame(
            PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
            JsonSerializer.SerializeToElement(
                new RunnerSessionDto(sessionId, 4, now, "Exited", 0, "KilledByRequest", 0),
                PhoneHomeFraming.Json));
    };

    private static async Task SeedIntentAsync(string connectionString, Guid sessionId, string state, DateTime createdAt)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString));
        db.AgentIncidents.Add(new AgentIncident
        {
            Id = Guid.NewGuid(),
            SessionId = sessionId,
            Kind = AgentIncidentKind.RunnerSlotReleaseIntent,
            Severity = AlertSeverity.Warning,
            Message = "seeded " + state,
            FailureReason = state,
            CreatedAt = createdAt,
        });
        await db.SaveChangesAsync();
    }

    private static async Task SeedOpenTaskAsync(string connectionString, Guid sessionId, DateTime now,
        string? runnerId = null, AgentTaskStatus status = AgentTaskStatus.Working, int attempt = 1)
    {
        var id = Guid.NewGuid();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString));
        db.AgentTasks.Add(OpenTask(id, sessionId, now, status, attempt, runnerId));
        await db.SaveChangesAsync();
    }

    private static AgentTask OpenTask(
        Guid id, Guid sessionId, DateTime now, AgentTaskStatus status, int attempt, string? runnerId = null) => new()
    {
        Id = id,
        RootTaskId = id,
        Title = "claimed",
        Goal = "claim the seat",
        Kind = AgentTaskKind.Worker,
        Role = AgentTaskRole.Code,
        AgentKind = AgentKind.Grok,
        ModelLevel = AgentModelLevel.Frontier,
        Workspace = WorkspaceMode.Shared,
        WorkingDirectory = "/work",
        Status = status,
        Attempt = attempt,
        ReplyTo = AgentTaskReplyTo.None,
        CreatedAt = now,
        ConcurrencyToken = Guid.NewGuid(),
        AgentSessionId = sessionId,
        RunnerId = runnerId,
    };

    private static AgentSession RunningSession(Guid sessionId, DateTime now, Guid storeId, string runnerId) => new()
    {
        Id = sessionId,
        DefinitionName = "grok",
        AgentKind = AgentKind.Grok,
        Status = SessionStatus.Running,
        Cwd = "/work",
        Cols = 80,
        Rows = 24,
        CreatedAt = now,
        StartedAt = now,
        LastSeenAt = now,
        RunnerId = runnerId,
        RunnerStoreId = storeId,
        RunnerCwd = "/work",
    };

    private static async Task<string> SlotSnapshotAsync(DbContextOptions<AppDbContext> options)
    {
        await using var db = new AppDbContext(options);
        var parks = await db.AgentTaskParks.AsNoTracking()
            .OrderBy(park => park.Id)
            .Select(park => park.Id + ":" + park.Revision + ":" + park.State)
            .ToListAsync();
        var sessions = await db.AgentSessions.AsNoTracking()
            .OrderBy(session => session.Id)
            .Select(session => session.Id + ":" + session.Status)
            .ToListAsync();
        var tasks = await db.AgentTasks.AsNoTracking()
            .OrderBy(task => task.Id)
            .Select(task => task.Id + ":" + task.Status + ":" + task.ConcurrencyToken)
            .ToListAsync();
        var incidents = await db.AgentIncidents.CountAsync();
        return string.Join("|", parks) + "/" + string.Join("|", sessions) + "/" + string.Join("|", tasks) + "/" + incidents;
    }

    private static DbContextOptions<AppDbContext> OptionsWith(string connectionString, IInterceptor interceptor) =>
        new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(connectionString))
            .AddInterceptors(interceptor)
            .Options;

    private static async Task SeedRunningSessionAsync(string connectionString, Guid sessionId, DateTime now, Guid storeId,
        string runnerId = "grok-linux")
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString));
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "grok",
            AgentKind = AgentKind.Grok,
            Status = SessionStatus.Running,
            Cwd = "/work",
            Cols = 80,
            Rows = 24,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
            RunnerId = runnerId,
            RunnerStoreId = storeId,
            RunnerCwd = "/work",
        });
        await db.SaveChangesAsync();
    }

    private sealed class FailAuditSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken)
        {
            var finishing = eventData.Context!.ChangeTracker.Entries<AgentIncident>().Any(entry =>
                entry.State == EntityState.Added && entry.Entity.Kind == AgentIncidentKind.RunnerSlotForceReleased);
            if (finishing)
                throw new IOException("audit save failed");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class ClaimOnFirstTaskRead(string connectionString, Guid sessionId) : DbCommandInterceptor
    {
        private int _reads;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("AgentTasks", StringComparison.Ordinal)
                && Interlocked.Increment(ref _reads) == 1)
                await InsertClaimAsync(cancellationToken);
            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        private async Task InsertClaimAsync(CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            var id = Guid.NewGuid();
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString));
            db.AgentTasks.Add(new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Title = "claimed",
                Goal = "claim the seat",
                Kind = AgentTaskKind.Worker,
                Role = AgentTaskRole.Code,
                AgentKind = AgentKind.Grok,
                ModelLevel = AgentModelLevel.Frontier,
                Workspace = WorkspaceMode.Shared,
                WorkingDirectory = "/work",
                Status = AgentTaskStatus.Dispatched,
                ReplyTo = AgentTaskReplyTo.None,
                CreatedAt = now,
                ConcurrencyToken = Guid.NewGuid(),
                AgentSessionId = sessionId,
            });
            await db.SaveChangesAsync(ct);
        }
    }
}
