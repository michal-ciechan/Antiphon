using System.Collections.Concurrent;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using Rig = Antiphon.Tests.Application.RemoteWorkspacePreparerFixture.Rig;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0824 S3 CP-4 (D-3, D-8, D-12). A Windows runner leases only when its id is on
/// <c>Delegation:WindowsSlotRunnerIds</c> and its role is on <c>Delegation:WindowsSlotRoles</c>.
/// The server2 global role string does not admit it. Catalogue id <c>desktop</c> never leases.
/// </summary>
[Category("Integration")]
[Timeout(60_000)]
public sealed class C0824WindowsSlotAdmissionTests
{
    [Test]
    public async Task Windows_runner_stays_legacy_until_listed()
    {
        // Global roles are "*". The runner advertises workspaceSlotV1 and reports windows.
        // Defaults leave the Windows allow-list empty, so the preparation stays legacy.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var taskId = Guid.Parse("08240000-0000-4000-8000-000000000001");
        var task = new AgentTask
        {
            Id = taskId,
            RootTaskId = taskId,
            Title = "windows slot",
            Goal = "windows slot",
            Role = AgentTaskRole.Investigate,
            RunnerId = "desktop-win",
            Attempt = 1,
            WorktreeBranch = "feat/card-task-08240000",
            CreatedAt = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc),
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();

        var service = new RemoteWorkspaceService(
            new WindowsRunnerDirectory("desktop-win"),
            new UnusedGit(),
            NullLogger<RemoteWorkspaceService>.Instance,
            settings: Options.Create(new DelegationSettings { WorkspaceSlotsEnabled = true }));
        var at = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var expectation = new MirrorBindingExpectation(
            taskId, 1, Guid.Parse("08240000-0000-4000-8000-0000000000aa"), "desktop-win",
            Guid.Parse("08240000-0000-4000-8000-0000000000bb").ToString("D"),
            "/work/antiphon", "refs/heads/feat/card-task-08240000", new string('a', 40));

        var decision = await service.ResolveSlotDecisionAsync(new RemoteWorkspaceStore(db), new EfUnitOfWork(db), task, expectation, at, CancellationToken.None);

        decision.ShouldBe(new WorkspaceSlotDecision(false, "windows_roles_none", Recorded: true, At: at));
    }

    [Test]
    public async Task Listed_investigate_runner_leases()
    {
        // The Windows role string admits Investigate. Global roles stay "*". The recorded reason is the
        // Windows list's "listed", and catalogue id "desktop" stays legacy even when that id is listed.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var listedId = Guid.Parse("08240000-0000-4000-8000-000000000002");
        var desktopId = Guid.Parse("08240000-0000-4000-8000-000000000003");
        var at = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        db.AgentTasks.Add(TaskRow(listedId, "desktop-win", at));
        db.AgentTasks.Add(TaskRow(desktopId, RunnerPlatformWire.DesktopId, at));
        await db.SaveChangesAsync();

        var service = new RemoteWorkspaceService(
            new WindowsRunnerDirectory("desktop-win", RunnerPlatformWire.DesktopId),
            new UnusedGit(),
            NullLogger<RemoteWorkspaceService>.Instance,
            settings: Options.Create(new DelegationSettings
            {
                WorkspaceSlotsEnabled = true,
                WorkspaceSlotRoles = "*",
                WindowsSlotRoles = "Investigate",
                WindowsSlotRunnerIds = ["desktop-win", RunnerPlatformWire.DesktopId],
            }));
        var listedExpectation = Expectation(listedId, "desktop-win");
        var listed = await service.ResolveSlotDecisionAsync(new RemoteWorkspaceStore(db), new EfUnitOfWork(db), db.AgentTasks.Single(t => t.Id == listedId), listedExpectation, at, CancellationToken.None);
        listed.ShouldBe(new WorkspaceSlotDecision(true, WorkspaceSlotRoleVerdict.Listed, Recorded: true, At: at));
        db.AgentTaskEvents.Local.Single(e => e.AgentTaskId == listedId).Detail.ShouldContain("reason=listed");

        var desktop = await service.ResolveSlotDecisionAsync(
            new RemoteWorkspaceStore(db), new EfUnitOfWork(db), db.AgentTasks.Single(t => t.Id == desktopId), Expectation(desktopId, RunnerPlatformWire.DesktopId), at, CancellationToken.None);
        desktop.Slot.ShouldBeFalse();
        desktop.Reason.ShouldBe(WorkspaceSlotRoleVerdict.WindowsRunnerDesktop);
    }

    [Test]
    public async Task Cleared_list_after_checkout_replaces_the_pending_sentinel()
    {
        // S3 review A-1. The checkout admitted the slot and recorded the sentinel. The allow-list is then
        // cleared (the D-12 rollback) before preparation, so preparation decides legacy and the runner
        // returns a task-<id8> mirror with no slot. The sentinel must not outlive that mirror.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var taskId = Guid.Parse("08240000-0000-4000-8000-000000000004");
        var at = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var listed = new DelegationSettings
        {
            WorkspaceSlotsEnabled = true,
            WindowsSlotRoles = "Investigate",
            WindowsSlotRunnerIds = ["desktop-win"],
        };
        var task = TaskRow(taskId, "desktop-win", at);
        WindowsSlotCheckout.DecideListed(listed, task).Slot.ShouldBeTrue();
        task.WorktreePath = WindowsSlotCheckout.Pending(taskId);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();

        var monitor = new MutableMonitor(listed);
        var service = new RemoteWorkspaceService(
            new WindowsRunnerDirectory("desktop-win"),
            new UnusedGit(),
            NullLogger<RemoteWorkspaceService>.Instance,
            settings: Options.Create(listed),
            monitor: monitor);
        monitor.Value = new DelegationSettings
        {
            WorkspaceSlotsEnabled = true,
            WindowsSlotRoles = "Investigate",
            WindowsSlotRunnerIds = [],
        };

        var decision = await service.ResolveSlotDecisionAsync(new RemoteWorkspaceStore(db), new EfUnitOfWork(db), task, Expectation(taskId, "desktop-win"), at, CancellationToken.None);
        decision.Slot.ShouldBeFalse();
        decision.Reason.ShouldBe(WorkspaceSlotRoleVerdict.WindowsRunnerNotListed);

        const string mirror = @"C:\Antiphon\runner\workspaces\task-00000004";
        (await new RemoteWorkspaceReadiness(new RemoteWorkspaceReadinessStore(db), new EfUnitOfWork(db))
            .RecordPathAsync(taskId, 1, "desktop-win", mirror, CancellationToken.None))
            .ShouldBeTrue();

        db.ChangeTracker.Clear();
        var row = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        row.RemoteWorktreePath.ShouldBe(mirror);
        row.RemoteWorkspaceSlotId.ShouldBeNull();
        row.WorktreePath.ShouldBe(mirror, "the pending sentinel must not survive a legacy mirror");
    }

    /// <summary>
    /// CARD-2140 S2 R-2. A direct (null runner) Investigate task holding the sentinel is handed to the preparer,
    /// never launched. A slot path inside the repository is refused, a full pool holds it, and neither falls back to
    /// a card-task checkout. The lease carries Slot=true, runner <c>desktop</c>, the direct store and the pinned SHA.
    /// The recorded slot replaces the sentinel and the next tick launches there with a null session runner.
    /// </summary>
    [Test]
    public async Task C2140_Direct_investigate_waits_for_a_slot_then_launches_in_it(CancellationToken ct)
    {
        var store = Guid.Parse("21400000-0000-4000-8000-0000000000bb");
        var direct = new ScriptedDirectSlots(store);
        await using var rig = await Rig.StartAsync(
            tweak: d => d.DesktopWorkspaceSlotsEnabled = true,
            configure: s => s.AddSingleton<IDirectWorkspaceSlotClient>(direct));
        var pinned = new string('1', 40);
        var taskId = await rig.SeedAsync(t =>
        {
            t.RunnerId = null;
            t.Role = AgentTaskRole.Investigate;
            t.WorktreePath = WindowsSlotCheckout.Pending(t.Id);
            t.WorktreeBaseSha = pinned;
            t.WorktreeBaseRef = "refs/heads/master";
            t.WorktreeBaseSource = WorktreeBaseSource.DefaultBranch;
        });
        // Nothing reads the slot directory in this witness, so it is a path outside the repository, never created.
        var slot = Path.Combine(Path.GetTempPath(), "c2140-direct-slots-" + taskId.ToString("N")[..8], "workspace-slots", "ws-01");
        direct.Replies.Enqueue(_ => Path.Combine(rig.WorkspacePath, "ws-01"));
        direct.Replies.Enqueue(_ => throw new ConflictException(
            WorkspaceSlotCodes.UnavailableDetail(WorkspaceSlotCodes.OverflowCap), WorkspaceSlotCodes.Unavailable));
        direct.Replies.Enqueue(_ => slot);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await rig.TickAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);
            await rig.Preparer.WhenIdleAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            direct.Requests.Count.ShouldBe(attempt, "the pending direct task is handed to the preparer");
            var waiting = await rig.ReadTaskAsync(taskId);
            waiting.Status.ShouldBe(AgentTaskStatus.Queued, waiting.FailureReason);
            waiting.WorktreePath.ShouldBe(WindowsSlotCheckout.Pending(taskId), "no card-task fallback");
            waiting.RemoteWorktreePath.ShouldBeNull("a refused slot is never recorded");
            rig.Sink.Specs.ShouldBeEmpty("a pending direct task never launches");
            await rig.AdvanceAsync(TimeSpan.FromMinutes(16));
        }
        (await rig.EventsAsync(taskId, AgentTaskEventType.Held))
            .ShouldContain(e => e.Detail.StartsWith(WorkspaceSlotCodes.Unavailable, StringComparison.Ordinal));

        await rig.TickAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);
        await rig.Preparer.WhenIdleAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        direct.Requests.Count.ShouldBe(3);
        var sent = direct.Requests[^1];
        sent.Slot.ShouldBe(true);
        sent.Sha.ShouldBe(pinned, "the lease asks for the pinned SHA");
        sent.Binding.ShouldNotBeNull();
        sent.Binding.RunnerId.ShouldBe(RunnerPlatformWire.DesktopId);
        sent.Binding.RunnerStoreId.ShouldBe(store.ToString("D"));
        sent.Binding.SourceFullRef.ShouldBe("refs/heads/" + RemoteWorkspaceService.OwnedBranch(taskId));
        var prepared = await rig.ReadTaskAsync(taskId);
        prepared.WorktreePath.ShouldBe(slot);
        prepared.RemoteWorktreePath.ShouldBe(slot);
        prepared.RemoteWorkspaceSlotId.ShouldBe("ws-01");
        prepared.RemoteWorkspaceSlotGeneration.ShouldBe(3);
        prepared.RunnerId.ShouldBeNull();

        await rig.TickAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);
        var launched = await rig.ReadTaskAsync(taskId);
        launched.Status.ShouldBe(AgentTaskStatus.Dispatched, launched.FailureReason);
        rig.Sink.Specs.ShouldHaveSingleItem().Cwd.ShouldBe(slot);
        await using (var db = rig.NewDb())
        {
            var session = await db.AgentSessions.SingleAsync(s => s.Id == launched.AgentSessionId, ct);
            session.RunnerId.ShouldBeNull();
            session.Cwd.ShouldBe(slot);
        }
        direct.Requests.Count.ShouldBe(3);

        // An ordinary direct task (no sentinel) never takes a direct slot binding.
        var ordinary = await rig.SeedAsync(t => { t.RunnerId = null; t.Role = AgentTaskRole.Investigate; });
        await using (var db = rig.NewDb())
        {
            (await new RemoteWorkspaceReadiness(new RemoteWorkspaceReadinessStore(db), new EfUnitOfWork(db))
                .RecordPathAsync(ordinary, 1, RunnerPlatformWire.DesktopId, slot, ct, "ws-01", 4, Guid.NewGuid()))
                .ShouldBeFalse();
        }
        (await rig.ReadTaskAsync(ordinary)).RemoteWorktreePath.ShouldBeNull();
    }

    /// <summary>
    /// CARD-2140 S3a V-3a (and A-3). With the setting already off, an admitted sentinel task still leases and launches.
    /// After it settles, the release goes to the direct runner's recorded store. A <c>deferred</c> reply keeps the slot;
    /// a changed direct store sends nothing; <c>released</c> stamps the release and retires <c>WorktreePath</c>, so the
    /// old task can never be resolved to the slot once it is reused.
    /// </summary>
    [Test]
    public async Task C2140_Direct_slot_release_holds_on_deferral_then_retires_the_path(CancellationToken ct)
    {
        var store = Guid.Parse("21400000-0000-4000-8000-0000000000cc");
        var direct = new ScriptedDirectSlots(store);
        await using var rig = await Rig.StartAsync(
            tweak: d => d.DesktopWorkspaceSlotsEnabled = false,
            configure: s => s.AddSingleton<IDirectWorkspaceSlotClient>(direct).AddScoped<WorkspaceSlotReleaseService>());
        var taskId = await rig.SeedAsync(t =>
        {
            t.RunnerId = null;
            t.Role = AgentTaskRole.Investigate;
            t.WorktreePath = WindowsSlotCheckout.Pending(t.Id);
            t.WorktreeBaseSha = new string('2', 40);
        });
        var slot = Path.Combine(Path.GetTempPath(), "c2140-release-" + taskId.ToString("N")[..8], "workspace-slots", "ws-01");
        direct.Replies.Enqueue(_ => slot);

        await rig.TickAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);
        await rig.Preparer.WhenIdleAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        await rig.TickAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);
        var launched = await rig.ReadTaskAsync(taskId);
        launched.Status.ShouldBe(AgentTaskStatus.Dispatched, "A-3: an admitted task still leases after the setting is off");
        launched.WorktreePath.ShouldBe(slot);

        await using (var db = rig.NewDb())
        {
            await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(set => set
                .SetProperty(t => t.Status, AgentTaskStatus.Succeeded).SetProperty(t => t.CompletedAt, rig.Now), ct);
            await db.AgentSessions.Where(s => s.Id == launched.AgentSessionId).ExecuteUpdateAsync(set => set
                .SetProperty(s => s.Status, SessionStatus.Stopped).SetProperty(s => s.EndedAt, rig.Now), ct);
        }

        async Task<int> PassAsync()
        {
            using var scope = rig.Provider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<WorkspaceSlotReleaseService>().ReconcileAsync(ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        direct.ReleaseReplies.Enqueue(new PhoneHomeWorkspaceSlotReleaseResponse("deferred", "ws-01", 1, "1"));
        (await PassAsync()).ShouldBe(0);
        var sent = direct.Releases.ShouldHaveSingleItem("the settled direct slot is released through the direct runner");
        sent.StoreId.ShouldBe(store);
        sent.Request.ShouldBe(new PhoneHomeWorkspaceSlotReleaseRequest("ws-01", 1, taskId, TaskSettled: true));
        var held = await rig.ReadTaskAsync(taskId);
        held.WorktreePath.ShouldBe(slot, "deferred: the task keeps its slot");
        held.RemoteWorktreePath.ShouldBe(slot);
        held.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();

        direct.Store = Guid.NewGuid();
        (await PassAsync()).ShouldBe(0);
        direct.Releases.Count.ShouldBe(1, "a changed direct store is never sent the old lease");
        (await rig.ReadTaskAsync(taskId)).WorktreePath.ShouldBe(slot);

        direct.Store = store;
        direct.ReleaseReplies.Enqueue(new PhoneHomeWorkspaceSlotReleaseResponse("released", "ws-01", 1));
        (await PassAsync()).ShouldBe(1);
        direct.Releases.Count.ShouldBe(2);
        var released = await rig.ReadTaskAsync(taskId);
        released.RemoteWorkspaceSlotReleasedAt.ShouldNotBeNull();
        released.RemoteWorktreePath.ShouldBeNull();
        released.WorktreePath.ShouldBe(WindowsSlotCheckout.Released(taskId), "the old task never resolves to a reusable slot");
        released.RemoteWorkspaceSlotId.ShouldBe("ws-01", "slot history kept");
        released.RemoteWorkspaceSlotGeneration.ShouldBe(1);
        released.RunnerId.ShouldBeNull();
        (await PassAsync()).ShouldBe(0);
        direct.Releases.Count.ShouldBe(2, "a recorded release is not sent again");
    }

    /// <summary>
    /// CARD-2140 S3a D-1 (review 705619e1). A Reply or retry between the deferral pass and the release gives the task a new
    /// attempt that holds no slot lease. It is held with a reason and never launches in the slot; the release pass keeps the
    /// slot while it is queued, and once it is canceled the slot is still released, never leaked.
    /// </summary>
    [Test]
    public async Task C2140_Direct_slot_requeue_before_release_is_held_then_released_after_cancel(CancellationToken ct)
    {
        var (rig, direct, taskId, slot) = await SettledDirectSlotAsync(ct);
        await using var owned = rig;
        direct.ReleaseReplies.Enqueue(new PhoneHomeWorkspaceSlotReleaseResponse("deferred", "ws-01", 1, "1"));
        (await ReleasePassAsync(rig, ct)).ShouldBe(0);

        await RetryAsync(rig, taskId, ct);
        await TickHeldNotLaunchedAsync(rig, taskId, ct);
        (await ReleasePassAsync(rig, ct)).ShouldBe(0);
        direct.Releases.Count.ShouldBe(1, "a queued attempt keeps the slot");
        (await rig.ReadTaskAsync(taskId)).WorktreePath.ShouldBe(slot);

        await using (var db = rig.NewDb())
            await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(set => set
                .SetProperty(t => t.Status, AgentTaskStatus.Canceled).SetProperty(t => t.CompletedAt, rig.Now), ct);
        direct.ReleaseReplies.Enqueue(new PhoneHomeWorkspaceSlotReleaseResponse("released", "ws-01", 1));
        (await ReleasePassAsync(rig, ct)).ShouldBe(1, "the canceled requeue still releases the earlier attempt's slot");
        var released = await rig.ReadTaskAsync(taskId);
        released.RemoteWorkspaceSlotReleasedAt.ShouldNotBeNull();
        released.WorktreePath.ShouldBe(WindowsSlotCheckout.Released(taskId));
    }

    /// <summary>
    /// CARD-2140 S3a D-1. A requeue that lands while the runner is answering the release: the runner has freed the slot,
    /// but the stamp is conditional on the task still being finished on the same attempt, so the live attempt is never
    /// moved to the released marker, and the dispatcher holds it instead of launching it in the freed slot.
    /// </summary>
    [Test]
    public async Task C2140_Direct_slot_requeue_during_release_keeps_the_record_and_is_held(CancellationToken ct)
    {
        var (rig, direct, taskId, slot) = await SettledDirectSlotAsync(ct);
        await using var owned = rig;
        direct.BeforeReleaseReply = () => RetryAsync(rig, taskId, ct);
        direct.ReleaseReplies.Enqueue(new PhoneHomeWorkspaceSlotReleaseResponse("released", "ws-01", 1));
        (await ReleasePassAsync(rig, ct)).ShouldBe(0, "the task changed before the answer was stored");
        direct.Releases.Count.ShouldBe(1);

        var requeued = await rig.ReadTaskAsync(taskId);
        requeued.Status.ShouldBe(AgentTaskStatus.Queued);
        requeued.RemoteWorkspaceSlotReleasedAt.ShouldBeNull("a live attempt never gets the release stamp");
        requeued.WorktreePath.ShouldBe(slot, "a live attempt is never moved to the released marker");
        await TickHeldNotLaunchedAsync(rig, taskId, ct);
    }

    /// <summary>CARD-2140 S3a D-1. A retry after the release never launches in the released marker path.</summary>
    [Test]
    public async Task C2140_Direct_slot_requeue_after_release_is_held(CancellationToken ct)
    {
        var (rig, direct, taskId, _) = await SettledDirectSlotAsync(ct);
        await using var owned = rig;
        direct.ReleaseReplies.Enqueue(new PhoneHomeWorkspaceSlotReleaseResponse("released", "ws-01", 1));
        (await ReleasePassAsync(rig, ct)).ShouldBe(1);

        await RetryAsync(rig, taskId, ct);
        await TickHeldNotLaunchedAsync(rig, taskId, ct);
        (await rig.ReadTaskAsync(taskId)).WorktreePath.ShouldBe(WindowsSlotCheckout.Released(taskId));
    }

    /// <summary>A direct Investigate task leased ws-01, launched there, then settled with its session stopped.</summary>
    private static async Task<(Rig Rig, ScriptedDirectSlots Direct, Guid TaskId, string Slot)> SettledDirectSlotAsync(CancellationToken ct)
    {
        var direct = new ScriptedDirectSlots(Guid.Parse("21400000-0000-4000-8000-0000000000dd"));
        var rig = await Rig.StartAsync(
            tweak: d => d.DesktopWorkspaceSlotsEnabled = false,
            configure: s => s.AddSingleton<IDirectWorkspaceSlotClient>(direct).AddScoped<WorkspaceSlotReleaseService>());
        try
        {
            var taskId = await rig.SeedAsync(t =>
            {
                t.RunnerId = null;
                t.Role = AgentTaskRole.Investigate;
                t.WorktreePath = WindowsSlotCheckout.Pending(t.Id);
                t.WorktreeBaseSha = new string('2', 40);
            });
            var slot = Path.Combine(Path.GetTempPath(), "c2140-requeue-" + taskId.ToString("N")[..8], "workspace-slots", "ws-01");
            direct.Replies.Enqueue(_ => slot);
            await rig.TickAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);
            await rig.Preparer.WhenIdleAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            await rig.TickAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);
            var launched = await rig.ReadTaskAsync(taskId);
            launched.Status.ShouldBe(AgentTaskStatus.Dispatched);
            launched.WorktreePath.ShouldBe(slot);
            await using (var db = rig.NewDb())
            {
                await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(set => set
                    .SetProperty(t => t.Status, AgentTaskStatus.Succeeded).SetProperty(t => t.CompletedAt, rig.Now), ct);
                await db.AgentSessions.Where(s => s.Id == launched.AgentSessionId).ExecuteUpdateAsync(set => set
                    .SetProperty(s => s.Status, SessionStatus.Stopped).SetProperty(s => s.EndedAt, rig.Now), ct);
            }
            return (rig, direct, taskId, slot);
        }
        catch
        {
            await rig.DisposeAsync();
            throw;
        }
    }

    private static async Task<int> ReleasePassAsync(Rig rig, CancellationToken ct)
    {
        await using var scope = rig.Provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkspaceSlotReleaseService>().ReconcileAsync(ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);
    }

    /// <summary>The operator's retry, which also models a Reply: a new attempt, Queued, WorktreePath kept.</summary>
    private static async Task RetryAsync(Rig rig, Guid taskId, CancellationToken ct)
    {
        await using var scope = rig.Provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(taskId, ct);
    }

    /// <summary>One tick: the requeued attempt stays Queued, nothing is launched and the hold names its reason.</summary>
    private static async Task TickHeldNotLaunchedAsync(Rig rig, Guid taskId, CancellationToken ct)
    {
        var launches = rig.Sink.Specs.Count;
        await rig.TickAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);
        var task = await rig.ReadTaskAsync(taskId);
        task.Attempt.ShouldBe(2);
        task.Status.ShouldBe(AgentTaskStatus.Queued, "a direct slot attempt without its own lease never launches");
        rig.Sink.Specs.Count.ShouldBe(launches);
        // The rig clock is frozen, so Held rows share one instant: look for the reason, not the last row.
        (await rig.EventsAsync(taskId, AgentTaskEventType.Held))
            .ShouldContain(e => e.Detail.StartsWith("Held: direct_slot_rearm_held: "), "the hold names its reason");
    }

    /// <summary>The direct runner's slot route, scripted: each lease takes the next reply.</summary>
    private sealed class ScriptedDirectSlots(Guid store) : IDirectWorkspaceSlotClient
    {
        public ConcurrentQueue<Func<PhoneHomeWorkspaceMirrorRequest, string>> Replies { get; } = new();
        public List<PhoneHomeWorkspaceMirrorRequest> Requests { get; } = [];
        public Guid Store { get; set; } = store;
        public ConcurrentQueue<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseReplies { get; } = new();
        public List<DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest>> Releases { get; } = [];
        /// <summary>Runs after the runner has acted on a release and before its answer reaches the server.</summary>
        public Func<Task>? BeforeReleaseReply { get; set; }

        public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
            Task.FromResult<RunnerCapabilitiesDto?>(new RunnerCapabilitiesDto("ModernConPty", "ModernConPty", "test", false,
                Features: [RunnerCapabilityFeatures.WorkspaceSlotV1], Platform: RunnerPlatformWire.Windows, WorkspaceStoreId: Store));

        public Task<PhoneHomeWorkspaceMirrorResponse> LeaseWorkspaceSlotAsync(PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            if (!Replies.TryDequeue(out var reply))
                throw new InvalidOperationException("unexpected lease");
            var path = reply(request);
            var generation = Requests.Count;
            var binding = new CompletedCardWorkspaceBinding(request.Binding!.TaskId, request.Binding.Attempt, Guid.NewGuid(),
                request.Binding.PreparationId, request.Binding.RunnerId, request.Binding.RunnerStoreId!, request.Repository!,
                "/slots/repos/antiphon/.git", "/slots/repos/antiphon/.git/worktrees/ws-01", path,
                request.Binding.SourceFullRef!, request.Sha);
            return Task.FromResult(new PhoneHomeWorkspaceMirrorResponse(path, binding, "ws-01", generation));
        }

        public Task<PhoneHomeWorkspacePublishResponse> PublishWorkspaceSlotAsync(DirectWorkspaceSlotPublish request, CancellationToken ct) =>
            throw new NotSupportedException();
        public async Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseWorkspaceSlotAsync(
            DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest> request, CancellationToken ct)
        {
            lock (Releases) Releases.Add(request);
            var reply = ReleaseReplies.TryDequeue(out var next) ? next : throw new InvalidOperationException("unexpected release");
            if (BeforeReleaseReply is { } before)
                await before();
            return reply;
        }
        public Task<PhoneHomeWorkspaceSlotColdResetResponse> ColdResetWorkspaceSlotsAsync(
            DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotColdResetRequest> request, string? operatorToken, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> ReleaseWorkspaceSlotQuarantineAsync(
            DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotQuarantineReleaseRequest> request, string? operatorToken, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static AgentTask TaskRow(Guid taskId, string runnerId, DateTime at) => new()
    {
        Id = taskId,
        RootTaskId = taskId,
        Title = "windows slot",
        Goal = "windows slot",
        Role = AgentTaskRole.Investigate,
        RunnerId = runnerId,
        Attempt = 1,
        WorktreeBranch = "feat/card-task-" + taskId.ToString("N")[^8..],
        CreatedAt = at,
    };

    private static MirrorBindingExpectation Expectation(Guid taskId, string runnerId) => new(
        taskId, 1, Guid.Parse("08240000-0000-4000-8000-0000000000aa"), runnerId,
        Guid.Parse("08240000-0000-4000-8000-0000000000bb").ToString("D"),
        "/work/antiphon", "refs/heads/feat/card-task-08240000", new string('a', 40));

    private sealed class MutableMonitor(DelegationSettings value) : IOptionsMonitor<DelegationSettings>
    {
        public DelegationSettings Value { get; set; } = value;
        public DelegationSettings CurrentValue => Value;
        public DelegationSettings Get(string? name) => Value;
        public IDisposable? OnChange(Action<DelegationSettings, string?> listener) => null;
    }

    private sealed class WindowsRunnerDirectory(params string[] runnerIds) : ISessionRunnerDirectory
    {
        private readonly FakeSessionRunnerClient _local = new();

        public ISessionRunnerClient Local => _local;

        public ISessionRunnerClient Resolve(string? id) => _local;

        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(null);

        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);

        public Task<RunnerInventory> GetInventoryAsync(string? id, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable(RunnerInventoryReasons.PhoneHomeUnavailable));

        public IReadOnlyList<string> KnownRunnerIds => runnerIds;

        public Guid? GetLiveStoreId(string? id) =>
            runnerIds.Contains(id, StringComparer.Ordinal) ? Guid.Parse("08240000-0000-4000-8000-0000000000bb") : null;

        public Task<RunnerDescriptor?> DescribeAsync(string? id, CancellationToken ct)
        {
            if (id is null || !runnerIds.Contains(id, StringComparer.Ordinal))
                return Task.FromResult<RunnerDescriptor?>(null);
            return Task.FromResult<RunnerDescriptor?>(new RunnerDescriptor(
                id, id, RunnerPlatformWire.Windows, DateTimeOffset.UnixEpoch,
                true, true, false, 2,
                new RunnerCapabilitiesDto("ModernConPty", "ModernConPty", "test", false,
                    Features: [RunnerCapabilityFeatures.WorkspaceSlotV1],
                    Platform: RunnerPlatformWire.Windows)));
        }
    }

    private sealed class UnusedGit : ILandingGit
    {
        public Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> RunOwnedAsync(string repository, IReadOnlyList<string> arguments, Func<int, long, CancellationToken, Task> started, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool?> IsProcessAliveAsync(int processId, long startTicks, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> CanonicalDirectoryAsync(string path, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> CommonDirectoryAsync(string repository, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> HasActiveSequencerAsync(string repository, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<LandingRegistration>> RegistrationsAsync(string repository, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingDestination> DestinationAsync(string repository, string targetFullRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingRemoteObservation> ObserveAsync(string repository, LandingDestination destination, string sourceSha, string observationRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingSourceObservation> ObserveSourceAsync(string repository, string sourceFullRef, string observationPrefix, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> PinAsync(string repository, string recoveryRef, string sha, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> PushAsync(string repository, LandingDestination destination, string sha, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> PushOwnedAsync(string repository, LandingDestination destination, string sha, Func<int, long, CancellationToken, Task> started, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingIndexLockObservation> InspectIndexLockAsync(string checkout, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
