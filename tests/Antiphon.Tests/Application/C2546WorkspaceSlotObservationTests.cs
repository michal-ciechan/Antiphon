using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner;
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
using Scratch = Antiphon.SessionRunner.Tests.C0824SlotScratch;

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
    public async Task MirrorFirstSettlementSurvivesReuseForReconciliationAndDrain(CancellationToken ct)
    {
        await using var peer = await _host.ConnectPeerAsync(capabilities: new RunnerCapabilitiesDto(
            "InboxConhost", "inbox", "test", false, Features: [RunnerCapabilityFeatures.WorkspaceSlotV1]));
        await using var rig = await ReleaseRig(peer);
        using var scratch = Scratch.Create();
        var settings = new PhoneHomeSettings
        {
            Enabled = true, RunnerId = rig.RunnerId, AllowedCwd = scratch.Work, RunnerRepository = scratch.Clone,
            StoreIdPath = scratch.Root + "/store-id", CapacityStatePath = scratch.Root + "/capacity",
            WorkspaceSlots = Scratch.Settings(),
        };
        File.WriteAllText(settings.StoreIdPath, rig.Live.RunnerStoreId.ToString("D"));
        var service = scratch.Service();
        using var pool = scratch.Pool(service: service);
        var runner = new PhoneHomeCommandDispatcher(new C1514Runtime(), settings, time: Clock);
        runner.UseWorkspace(service);
        var a = await Mirror(scratch.RequestA());
        Scratch.Plant(a.Path, "only.txt", "kept");
        await Interrupt(a, Scratch.TaskA, settled: true);
        var b = await Mirror(scratch.RequestB());
        b.SlotId.ShouldBe(a.SlotId);
        b.Generation.ShouldBe(a.Generation + 1);
        await Interrupt(b, Scratch.TaskB, settled: false);
        var c = await Mirror(scratch.RequestC());
        c.SlotId.ShouldBe(b.SlotId);
        c.Generation.ShouldBe(b.Generation + 1);
        c.Path.ShouldBe(b.Path);

        // Neither an in-memory answer nor just the last owner can cover both generations.
        var reopened = scratch.Service();
        using var current = scratch.Pool(service: reopened);
        var restarted = new PhoneHomeCommandDispatcher(new C1514Runtime(), settings, time: Clock);
        restarted.UseWorkspace(reopened);
        var replies = new List<PhoneHomeFrame>();
        peer.ReplyAsync = async frame =>
        {
            if (frame.Operation != PhoneHomeOperation.WorkspaceSlotRelease) return null;
            var reply = await restarted.DispatchAsync(frame, ct);
            replies.Add(reply);
            return reply;
        };
        var terminal = await Bind(Scratch.TaskA, a, AgentTaskStatus.Succeeded);
        var queued = await Bind(Scratch.TaskB, b, AgentTaskStatus.Queued);
        (await Reconcile(rig, ct)).ShouldBe(1, "the older quarantined release must reach the terminal task");
        var released = await rig.ReadTaskAsync(terminal);
        released.RemoteWorktreePath.ShouldBeNull();
        released.RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);
        (await rig.EventsAsync(terminal, AgentTaskEventType.Warning)).ShouldHaveSingleItem()
            .Detail.ShouldStartWith(WorkspaceSlotCodes.Quarantined);
        (await Reconcile(rig, ct)).ShouldBe(0);
        await using var target = await ConnectRedirectAsync();
        await OccupyRedirect(rig, ct);
        _host.Directory.ApplyState(rig.RunnerId, new(true, Clock.GetUtcNow(), "drain", Redirect, false, null, null, null));
        try { await rig.TickAsync(); }
        finally { _host.Directory.ApplyState(rig.RunnerId, new(false, null, null, null, false, null, null, null)); }
        var moved = await rig.ReadTaskAsync(queued);
        moved.RunnerId.ShouldBe(Redirect);
        moved.RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);
        moved.RemoteWorktreePath.ShouldBeNull();
        (await rig.EventsAsync(queued, AgentTaskEventType.Warning)).ShouldContain(e =>
            e.Detail != null && e.Detail.Contains(" released on draining runner"));
        replies.Count.ShouldBe(2);
        replies.ShouldAllBe(r => r.Kind == PhoneHomeFrameKind.Error && r.ErrorDetail == WorkspaceSlotCodes.GenerationMismatch);
        peer.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(0);
        target.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(0);
        var ledger = current.Ledger();
        var live = ledger.Slots.ShouldHaveSingleItem();
        live.TaskId.ShouldBe(Scratch.TaskC);
        live.State.ShouldBe(WorkspaceSlotStates.Leased);
        live.LeaseGeneration.ShouldBe(c.Generation!.Value);
        ledger.QuarantinedDirectories.ShouldHaveSingleItem().IsOpen.ShouldBeTrue();
        File.ReadAllText(Path.Combine(a.Path, "only.txt")).ShouldBe("kept");
        File.Exists(Path.Combine(c.Path, "src/Q/Q.csproj")).ShouldBeFalse();

        PhoneHomeFrame Request(PhoneHomeOperation operation, object body) =>
            new(PhoneHomeFrameKind.Request, peer.Epoch, Guid.NewGuid(), operation,
                JsonSerializer.SerializeToElement(body, PhoneHomeFraming.Json));

        async Task<PhoneHomeWorkspaceMirrorResponse> Mirror(WorkspaceSlotLeaseRequest request)
        {
            var reply = await runner.DispatchAsync(Request(PhoneHomeOperation.WorkspaceMirror,
                new PhoneHomeWorkspaceMirrorRequest(request.Branch, request.Sha, "task-" + request.TaskId.ToString("N")[..8],
                    Binding: new(request.TaskId, 1, request.PreparationId, rig.RunnerId, rig.Live.RunnerStoreId.ToString("D")),
                    Slot: true)), ct);
            reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
            return reply.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorResponse>(PhoneHomeFraming.Json)!;
        }

        async Task Interrupt(PhoneHomeWorkspaceMirrorResponse lease, Guid task, bool settled)
        {
            using var cut = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pool.PhaseCut = phase =>
            {
                if (phase != "releasing") return;
                cut.Cancel();
                cut.Token.ThrowIfCancellationRequested();
            };
            try
            {
                var frame = Request(PhoneHomeOperation.WorkspaceSlotRelease,
                    new PhoneHomeWorkspaceSlotReleaseRequest(lease.SlotId!, lease.Generation!.Value, task, settled));
                await Should.ThrowAsync<OperationCanceledException>(() => runner.DispatchAsync(frame, cut.Token));
                pool.Ledger().Slots.ShouldHaveSingleItem().State.ShouldBe(WorkspaceSlotStates.Releasing);
            }
            finally { pool.PhaseCut = null; }
        }

        async Task<Guid> Bind(Guid id, PhoneHomeWorkspaceMirrorResponse lease, AgentTaskStatus status)
        {
            await rig.SeedAsync(task =>
            {
                task.Id = task.RootTaskId = id;
                task.WorktreeBranch = RemoteWorkspaceService.OwnedBranch(id);
                task.RemoteWorktreePath = lease.Path;
                task.RemoteWorkspaceSlotId = lease.SlotId;
                task.RemoteWorkspaceSlotGeneration = lease.Generation;
                task.Status = status;
                if (status == AgentTaskStatus.Succeeded) task.CompletedAt = rig.Now;
            });
            return id;
        }
    }

    [Test]
    public async Task DrainRefusalsStayWithTheOriginalRecipient(CancellationToken ct)
    {
        await using var source = await _host.ConnectPeerAsync();
        await using var rig = await ReleaseRig(source);
        await using var target = await ConnectRedirectAsync();
        await OccupyRedirect(rig, ct);
        var id = await rig.SeedAsync();
        const string slot = "ws-01";
        const string path = "/work/worktrees/ws-01";
        var lease = new PhoneHomeWorkspaceMirrorResponse(path, SlotId: slot, Generation: 1);
        source.Reply = frame => frame.Operation switch
        {
            PhoneHomeOperation.WorkspaceMirror => Reply(frame, lease),
            PhoneHomeOperation.WorkspaceSlotRelease => new(PhoneHomeFrameKind.Error, frame.Epoch,
                frame.RequestId, frame.Operation, ErrorCode: PhoneHomeProblemTypes.UnsupportedTarget,
                ErrorDetail: WorkspaceSlotCodes.GenerationMismatch, StatusCode: 409),
            _ => null,
        };
        var calls = 0;
        target.Reply = frame => frame.Operation switch
        {
            PhoneHomeOperation.WorkspaceMirror => Reply(frame, lease),
            PhoneHomeOperation.WorkspaceSlotRelease => Reply(frame,
                new PhoneHomeWorkspaceSlotReleaseResponse(++calls == 1 ? "deferred" : "released", slot, 1)),
            _ => null,
        };

        await Prepare(rig.RunnerId, rig.Live.RunnerStoreId);
        _host.Directory.ApplyState(rig.RunnerId, new(true, Clock.GetUtcNow(), "drain", Redirect, false, null, null, null));
        try
        {
            for (var i = 0; i < 3; i++) await rig.TickAsync();
            source.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(3);
            await Record(rig.RunnerId);
            await rig.TickAsync();
        }
        finally { _host.Directory.ApplyState(rig.RunnerId, new(false, null, null, null, false, null, null, null)); }
        var moved = await rig.ReadTaskAsync(id);
        moved.RunnerId.ShouldBe(Redirect);
        moved.RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);
        await Prepare(Redirect, RedirectStore);
        await using (var db = rig.NewDb())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == id, ct);
            task.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = rig.Now;
            await db.SaveChangesAsync(ct);
        }

        (await Reconcile(rig, ct)).ShouldBe(0);
        target.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(1, "A's refusals cannot suppress B's release");
        await Should.ThrowAsync<ConflictException>(() => Record(Redirect));
        (await rig.ReadTaskAsync(id)).RemoteWorktreePath.ShouldBe(path);
        (await Reconcile(rig, ct)).ShouldBe(1);
        target.Incoming.Where(f => f.Operation == PhoneHomeOperation.WorkspaceSlotRelease)
            .Select(f => f.Payload!.Value.Deserialize<PhoneHomeWorkspaceSlotReleaseRequest>(PhoneHomeFraming.Json))
            .ShouldAllBe(r => r == new PhoneHomeWorkspaceSlotReleaseRequest(slot, 1, id, true));
        target.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(2);
        (await rig.ReadTaskAsync(id)).RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);

        async Task Prepare(string runner, Guid store)
        {
            await using var scope = rig.Provider.CreateAsyncScope();
            var persistence = scope.ServiceProvider.GetRequiredService<IRemoteWorkspacePreparationStore>();
            var task = await rig.ReadTaskAsync(id);
            task.Attempt.ShouldBe(1);
            task.RunnerId.ShouldBe(runner);
            var sha = new string('a', 40);
            var binding = (await persistence.BeginMirrorPreparationAsync(task, sha, "repo", ct)).ShouldNotBeNull();
            binding.RunnerStoreId.ShouldBe(store.ToString("D"));
            var mirrored = await scope.ServiceProvider.GetRequiredService<RemoteWorkspaceService>()
                .MirrorAsync(task, sha, "repo", binding, new(true, "test"), ct);
            (await persistence.RecordPathAsync(id, task.Attempt, runner, mirrored.Path, ct,
                mirrored.SlotId, mirrored.SlotGeneration, mirrored.Expectation!.PreparationId)).ShouldBeTrue();
        }

        async Task Record(string runner)
        {
            await using var db = rig.NewDb();
            await WorkspaceSlotReleaseService.RecordOperatorReleaseAsync(new WorkspaceSlotReleaseStore(db),
                new EfUnitOfWork(db), new EfSetBasedWriter(db), Clock, runner, slot, id, 1, "released", "operator", ct);
        }

        static PhoneHomeFrame Reply(PhoneHomeFrame frame, object body) =>
            new(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(body, PhoneHomeFraming.Json));
    }

    [Test]
    public async Task UnprovedGenerationMismatchEscalatesWithoutStarvingLaterReleases(CancellationToken ct)
    {
        await using var peer = await _host.ConnectPeerAsync();
        await using var rig = await ReleaseRig(peer);
        var old = await rig.SeedAsync(task => Owed(task, "ws-01", rig.Now.AddMinutes(-1)));
        var calls = 0;
        peer.Reply = frame =>
        {
            if (frame.Operation != PhoneHomeOperation.WorkspaceSlotRelease) return null;
            if (frame.Payload!.Value.GetProperty("slotId").GetString() == "ws-02")
                return new(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                    JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceSlotReleaseResponse("released", "ws-02", 1), PhoneHomeFraming.Json));

            // An old peer without evidence, a different store, and a different task all fail closed.
            calls++;
            var proof = new WorkspaceSlotSettlement(rig.RunnerId, calls == 2 ? RedirectStore : rig.Live.RunnerStoreId,
                "ws-01", 1, calls == 3 ? Guid.NewGuid() : old, "released");
            return new(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                Payload: calls == 1 ? null : JsonSerializer.SerializeToElement(proof, PhoneHomeFraming.Json),
                ErrorCode: PhoneHomeProblemTypes.UnsupportedTarget, ErrorDetail: WorkspaceSlotCodes.GenerationMismatch, StatusCode: 409);
        };
        for (var pass = 0; pass < 4; pass++)
            (await Reconcile(rig, ct)).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(3);
        var held = await rig.ReadTaskAsync(old);
        held.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();
        held.RemoteWorktreePath.ShouldBe("/work/worktrees/ws-01");
        var events = await rig.EventsAsync(old, AgentTaskEventType.Warning);
        events.Count(e => e.Detail!.StartsWith(WorkspaceSlotCodes.ReleaseStuck)).ShouldBe(1);
        events.Count(e => e.Detail!.Contains(WorkspaceSlotCodes.GenerationMismatch)).ShouldBeGreaterThanOrEqualTo(3);

        // Copy the exact bounded refusal history into the rest of the oldest page in one save.
        await using (var db = rig.NewDb())
        {
            for (var i = 1; i < 50; i++)
            {
                var id = Guid.NewGuid();
                var row = new AgentTask { Id = id, RootTaskId = id, RunnerId = rig.RunnerId, Attempt = held.Attempt, CreatedAt = held.CreatedAt };
                Owed(row, "ws-01", held.CompletedAt!.Value);
                db.AgentTasks.Add(row);
                db.AgentTaskEvents.AddRange(events.Select(e => new AgentTaskEvent
                    { Id = Guid.NewGuid(), AgentTaskId = id, Type = e.Type, Detail = e.Detail, At = e.At }));
            }
            await db.SaveChangesAsync(ct);
        }
        var later = await rig.SeedAsync(task => Owed(task, "ws-02", rig.Now));
        (await Reconcile(rig, ct)).ShouldBe(1);
        (await rig.ReadTaskAsync(later)).RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);
        peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(4);

        static void Owed(AgentTask task, string slot, DateTime at)
        {
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = at;
            task.RemoteWorkspaceSlotId = slot;
            task.RemoteWorkspaceSlotGeneration = 1;
            task.RemoteWorktreePath = "/work/worktrees/" + slot;
        }
    }

    [Test]
    public async Task UpgradeKeepsRefusalsAndStuckReleasesOffTheFirstPage(CancellationToken ct)
    {
        // Attention reads both configured inventories, even when this is the first test on the shared host.
        await using var target = await ConnectRedirectAsync();
        await using var peer = await _host.ConnectPeerAsync();
        _host.Directory.MarkRecovered(_host.Directory.SnapshotLive(_host.AllowedRunnerId));
        await using var rig = await ReleaseRig(peer);
        const string offline = "offline";
        await using var db = rig.NewDb();
        // Persist the old warning formats, before a preparation id was included in the text.
        var older = Enumerable.Range(0, 50).Select(i => Seed(offline, "ws-01", i % 2 == 0, 3)).ToArray();
        var ambiguous = Seed(rig.RunnerId, "ws-02", true, 3);
        db.Add(Preparation(ambiguous.Id, rig.RunnerId, Guid.NewGuid(), rig.Now));
        var partial = Seed(rig.RunnerId, "ws-03", false, 2);
        await db.SaveChangesAsync(ct);
        var later = await rig.SeedAsync(task =>
        {
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = rig.Now;
            task.RemoteWorktreePath = "/work/worktrees/ws-04";
            task.RemoteWorkspaceSlotId = "ws-04";
            task.RemoteWorkspaceSlotGeneration = 1;
        });
        peer.Reply = frame => frame.Operation != PhoneHomeOperation.WorkspaceSlotRelease ? null
            : frame.Payload!.Value.GetProperty("slotId").GetString() == "ws-03" ? Refusal(frame)
            : Result(frame, new PhoneHomeWorkspaceSlotReleaseResponse("released", "ws-04", 1));

        (await Reconcile(rig, ct)).ShouldBe(1, "old warnings cannot hide a later eligible lease");
        (await rig.ReadTaskAsync(later)).RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);
        (await Reconcile(rig, ct)).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(2);
        var store = new WorkspaceSlotReleaseStore(db);
        foreach (var task in new[] { older[0], older[1], partial })
        {
            var history = (await store.ReadHistoryAsync(task, ct)).ShouldNotBeNull();
            history.Refusals.ShouldBe(3);
            history.Stuck.ShouldBeTrue();
            await RecordRelease(rig, task, ct);
            (await rig.ReadTaskAsync(task.Id)).RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);
        }
        await Should.ThrowAsync<ConflictException>(() => RecordRelease(rig, ambiguous, ct));
        (await rig.ReadTaskAsync(ambiguous.Id)).RemoteWorktreePath.ShouldBe("/work/worktrees/ws-02");
        var attention = new AttentionService(new AttentionStore(db), _host.Local, Options.Create(new SupervisionSettings()),
            Options.Create(new DelegationSettings { WorkspaceSlotsEnabled = true }), Clock, NullLogger<AttentionService>.Instance,
            runnerDirectory: _host.Directory);
        var warning = (await attention.GetAsync(ct, includeProgressProbe: false)).Items
            .Single(i => i.TaskId == ambiguous.Id && i.Kind.ToString() == Kind);
        warning.Severity.ShouldBe(AlertSeverity.Warning);
        warning.Actions.ShouldBeEmpty();
        (warning.Headline + warning.Evidence).ShouldContain("ws-02");

        AgentTask Seed(string runner, string slot, bool master, int count)
        {
            var id = Guid.NewGuid();
            var at = rig.Now.AddMinutes(-1);
            var task = new AgentTask
            {
                Id = id, RootTaskId = id, Attempt = 1, RunnerId = runner, Status = AgentTaskStatus.Succeeded,
                CreatedAt = at, CompletedAt = at, RemoteWorktreePath = "/work/worktrees/" + slot,
                RemoteWorkspaceSlotId = slot, RemoteWorkspaceSlotGeneration = 1,
            };
            db.Add(task);
            db.Add(Preparation(id, runner, runner == offline ? Guid.NewGuid() : rig.Live.RunnerStoreId, at));
            var reason = master ? WorkspaceSlotCodes.UnknownSlot : WorkspaceSlotCodes.GenerationMismatch;
            var tuple = $"slot {slot} generation 1 task attempt 1";
            for (var n = 1; n <= count; n++)
                Warn($"{WorkspaceSlotCodes.ReleaseUnknown}: {tuple} was refused as {reason} by runner '{runner}' (attempt {n} of 3).");
            if (count == 3)
                Warn($"{WorkspaceSlotCodes.ReleaseStuck}: {tuple} " + (master
                    ? $"is unknown to runner '{runner}' after 3 attempts; nothing asks it again. "
                    : $"was refused by runner '{runner}' after 3 attempts ({reason}). Automatic retries stopped. ")
                    + "Find the runner that holds the lease and release it there, or record the release with "
                    + $"POST /api/session-runners/{runner}/workspace-slots/{slot}/record-release.");
            return task;

            void Warn(string detail) => db.Add(new AgentTaskEvent
                { Id = Guid.NewGuid(), AgentTaskId = id, Type = AgentTaskEventType.Warning, Detail = detail, At = at });
        }
    }

    [Test]
    public async Task ReturningStoreReusesItsOwnSuccessfulPreparation(CancellationToken ct)
    {
        var capabilities = new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false,
            Features: [RunnerCapabilityFeatures.WorkspaceSlotV1]);
        await using var replacement = await _host.ConnectPeerAsync(capabilities: capabilities);
        await using var rig = await ReleaseRig(replacement);
        var id = await rig.SeedAsync();
        var original = Preparation(id, rig.RunnerId, Guid.NewGuid(), rig.Now.AddYears(-1));
        await using (var db = rig.NewDb())
        {
            db.Add(original);
            await db.SaveChangesAsync(ct);
        }
        const string slot = "ws-01";
        const string path = "/work/worktrees/ws-01";
        var lease = new PhoneHomeWorkspaceMirrorResponse(path, SlotId: slot, Generation: 1);
        replacement.Reply = frame => frame.Operation switch
        {
            PhoneHomeOperation.WorkspaceMirror => Result(frame, lease),
            PhoneHomeOperation.WorkspaceSlotRelease => Refusal(frame),
            _ => null,
        };
        var second = await Prepare(replacement);
        second.PreparationId.ShouldNotBe(original.PreparationId);
        second.RunnerStoreId.ShouldBe(rig.Live.RunnerStoreId.ToString("D"));
        await using var target = await ConnectRedirectAsync();
        await OccupyRedirect(rig, ct);
        _host.Directory.ApplyState(rig.RunnerId, new(true, Clock.GetUtcNow(), "drain", Redirect, false, null, null, null));
        try
        {
            for (var i = 0; i < 3; i++) await rig.TickAsync();
            replacement.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(3);
            await RecordRelease(rig, await rig.ReadTaskAsync(id), ct);
            await rig.TickAsync();
        }
        finally { _host.Directory.ApplyState(rig.RunnerId, new(false, null, null, null, false, null, null, null)); }

        // The queued task comes back to its first runner after the original store returns.
        await using (var db = rig.NewDb())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == id, ct);
            task.RunnerId.ShouldBe(Redirect);
            task.RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);
            task.RunnerId = rig.RunnerId;
            await db.SaveChangesAsync(ct);
        }
        RetireAndClear();
        await using var returning = await _host.ConnectPeerAsync(storeId: Guid.Parse(original.RunnerStoreId), capabilities: capabilities);
        _host.Directory.MarkRecovered(_host.Directory.SnapshotLive(rig.RunnerId));
        try
        {
            var calls = 0;
            returning.Reply = frame => frame.Operation switch
            {
                PhoneHomeOperation.WorkspaceMirror => Result(frame, lease),
                PhoneHomeOperation.WorkspaceSlotRelease => ++calls == 1 ? Refusal(frame)
                    : Result(frame, new PhoneHomeWorkspaceSlotReleaseResponse("released", slot, 1)),
                _ => null,
            };
            (await Prepare(returning)).PreparationId.ShouldBe(original.PreparationId);
            await using (var db = rig.NewDb())
            {
                var task = await db.AgentTasks.SingleAsync(t => t.Id == id, ct);
                task.Status = AgentTaskStatus.Succeeded;
                task.CompletedAt = rig.Now;
                await db.SaveChangesAsync(ct);
            }
            (await Reconcile(rig, ct)).ShouldBe(0);
            returning.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(1, "the newer preparation does not own this lease");
            var current = await rig.ReadTaskAsync(id);
            await Should.ThrowAsync<ConflictException>(() => RecordRelease(rig, current, ct));
            (await rig.ReadTaskAsync(id)).RemoteWorktreePath.ShouldBe(path);
            (await rig.EventsAsync(id, AgentTaskEventType.Warning)).ShouldContain(e =>
                e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseUnknown) && e.Detail.Contains(original.PreparationId.ToString("D"))
                && e.Detail.Contains("attempt 1 of 3"));
            (await Reconcile(rig, ct)).ShouldBe(1);
            (await rig.ReadTaskAsync(id)).RemoteWorkspaceSlotReleasedAt.ShouldBe(rig.Now);
        }
        finally { RetireAndClear(); }

        async Task<PhoneHomeWorkspaceMirrorBinding> Prepare(PhoneHomeScriptedPeer peer)
        {
            rig.Preparer.TryBegin(id, rig.RunnerId).ShouldBeTrue();
            await rig.Preparer.WhenIdleAsync(ct);
            var sent = peer.Incoming.Single(f => f.Operation == PhoneHomeOperation.WorkspaceMirror)
                .Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json)!;
            sent.Slot.ShouldBe(true);
            var task = await rig.ReadTaskAsync(id);
            task.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();
            task.RemoteWorktreePath.ShouldBe(path);
            task.Attempt.ShouldBe(1);
            return sent.Binding.ShouldNotBeNull();
        }

        void RetireAndClear()
        {
            _host.Directory.Disconnect(_host.Directory.SnapshotLive(rig.RunnerId).ShouldNotBeNull(), "store-replaced");
            Clock.Advance(TimeSpan.FromSeconds(91));
            var now = Clock.GetUtcNow();
            _host.Directory.ApplyState(rig.RunnerId, new(true, now, "retire", null, false, null, now, "store-replaced"));
            _host.Directory.ApplyState(rig.RunnerId, new(false, null, null, null, false, null, null, null));
        }
    }

    private static TaskWorktreeMirrorBinding Preparation(Guid id, string runner, Guid store, DateTime at) => new()
    {
        Id = Guid.NewGuid(), TaskId = id, Attempt = 1, RunnerId = runner, RunnerStoreId = store.ToString("D"),
        PreparationId = Guid.NewGuid(), CreatedAt = at, CreationBaselineSha = new string('1', 40),
        RepositoryIdentity = "repo", SourceFullRef = "refs/heads/" + RemoteWorkspaceService.OwnedBranch(id),
    };

    private static async Task RecordRelease(Rig rig, AgentTask task, CancellationToken ct)
    {
        await using var db = rig.NewDb();
        await WorkspaceSlotReleaseService.RecordOperatorReleaseAsync(new WorkspaceSlotReleaseStore(db),
            new EfUnitOfWork(db), new EfSetBasedWriter(db), Clock, task.RunnerId!, task.RemoteWorkspaceSlotId!,
            task.Id, 1, "released", "operator", ct);
    }

    private static PhoneHomeFrame Result(PhoneHomeFrame frame, object body) =>
        new(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
            JsonSerializer.SerializeToElement(body, PhoneHomeFraming.Json));

    private static PhoneHomeFrame Refusal(PhoneHomeFrame frame) =>
        new(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
            ErrorCode: PhoneHomeProblemTypes.UnsupportedTarget, ErrorDetail: WorkspaceSlotCodes.GenerationMismatch, StatusCode: 409);

    private static Task<Rig> ReleaseRig(PhoneHomeScriptedPeer peer) =>
        Rig.StartAsync(s => s.WorkspaceSlotsEnabled = true, runnerSettings: Configure,
            transport: new(Clock, _host, peer, _host.Directory.SnapshotLive(_host.AllowedRunnerId).ShouldNotBeNull()),
            configure: services => services.AddScoped<WorkspaceSlotReleaseService>());

    private static async Task<int> Reconcile(Rig rig, CancellationToken ct)
    {
        await using var scope = rig.Provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkspaceSlotReleaseService>().ReconcileAsync(ct);
    }

    private static async Task OccupyRedirect(Rig rig, CancellationToken ct)
    {
        await rig.SeedOccupantAsync(SessionStatus.Running);
        await using var db = rig.NewDb();
        var occupant = await db.AgentSessions.SingleAsync(ct);
        occupant.RunnerId = Redirect;
        occupant.RunnerStoreId = RedirectStore;
        await db.SaveChangesAsync(ct);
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
        await OccupyRedirect(rig, ct);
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
            ((int)row.Kind).ShouldBe(70);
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
