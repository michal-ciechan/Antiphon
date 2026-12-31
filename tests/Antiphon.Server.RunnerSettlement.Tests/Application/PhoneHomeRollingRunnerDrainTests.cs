using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class PhoneHomeRollingRunnerTests
{
    /// <summary>Options for a rolling world that is not the V-2 pair. Null keeps that pair.</summary>
    private sealed class RollingOptions
    {
        public PhoneHomeRunnerSettings? Settings { get; init; }
        public Action<PhoneHomeRunnerSettings>? ConfigureSettings { get; init; }
        public Func<PhoneHomeTestHost, ISessionRunnerDirectory>? Directory { get; init; }
        public TimeProvider? Clock { get; init; }
        public int? PeerACapacity { get; init; }
        public int? PeerBCapacity { get; init; }
        public bool PeerBWorkspacePublish { get; init; } = true;
        public string PeerBPlatform { get; init; } = RunnerPlatformWire.Linux;
    }

    [Test]
    [Timeout(120_000)]
    public async Task Drain_requires_the_operator_token_persists_the_state_and_survives_a_directory_rebuild()
    {
        await using var world = await RollingWorld.StartAsync();
        var body = new DrainBody("image upgrade", RollingRunnerSettings.Server2Temp, false);

        var denied = await PostDrainAsync(world, RollingRunnerSettings.Server2, body, token: false, proxied: true);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await using (var db = world.NewDb())
            (await db.SessionRunnerStates.CountAsync()).ShouldBe(0);

        var drained = await PostDrainAsync(world, RollingRunnerSettings.Server2, body, token: true);
        drained.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using (var db = world.NewDb())
        {
            var row = await db.SessionRunnerStates.SingleAsync(s => s.RunnerId == RollingRunnerSettings.Server2);
            row.Draining.ShouldBeTrue();
            row.DrainedAt.ShouldNotBeNull();
            row.RedirectTo.ShouldBe(RollingRunnerSettings.Server2Temp);
        }

        var status = await ReadStatusAsync(world, RollingRunnerSettings.Server2);
        status.GetProperty("draining").GetBoolean().ShouldBeTrue();
        status.GetProperty("acceptingNewWork").GetBoolean().ShouldBeFalse();
        status.GetProperty("dispatchEligible").GetBoolean().ShouldBeTrue();

        var rebuilt = new PhoneHomeRunnerDirectory(
            world.Host.Local,
            Options.Create(world.Configured),
            world.Host.App.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System);
        var loader = new RunnerStateLoader(world.Host.App.Services.GetRequiredService<IServiceScopeFactory>(), rebuilt);
        await loader.StartAsync(CancellationToken.None);
        var refused = Should.Throw<ServiceUnavailableException>(() => rebuilt.ResolveForNewWork(RollingRunnerSettings.Server2));
        refused.Code.ShouldBe(PhoneHomeProblemTypes.RunnerDraining);
    }

    [Test]
    [Timeout(120_000)]
    public async Task A_draining_runner_still_serves_input_transcript_kill_and_release_for_its_sessions()
    {
        await using var world = await RollingWorld.StartAsync();
        // Attach the scripted terminal and load its generation before the queue's bounded
        // dialog read. The session must already be ready for input when the drain starts.
        var routing = new RoutingSessionRunnerClient(world.RunnerDirectory);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var ready = await routing.GetSnapshotAsync(world.SessionA, CancellationToken.None);
        Console.WriteLine($"Initial runner snapshot {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1}ms");
        ready.Dialog.ShouldNotBeNull().State.ShouldBe(ProviderDialogState.Clear);

        var drained = await PostDrainAsync(
            world, RollingRunnerSettings.Server2, new DrainBody("keep sessions", RollingRunnerSettings.Server2Temp), token: true);
        drained.StatusCode.ShouldBe(HttpStatusCode.OK);

        const string message = "queued-while-draining";
        await world.Queue.EnqueueAsync(world.SessionA, message, MessageSendMode.WhenIdle, CancellationToken.None);
        world.PeerA.Inputs.ShouldContain(frame => InputText(frame) == message);
        world.PeerB.Inputs.ShouldNotContain(frame => InputText(frame) == message);

        await routing.SendInputAsync(world.SessionA, "still-here", CancellationToken.None);
        await routing.GetTranscriptAsync(world.SessionA, CancellationToken.None);
        await routing.KillGenerationAsync(world.SessionA, DateTime.UtcNow, CancellationToken.None);
        await routing.ReleaseSlotAsync(world.SessionA, "drain", CancellationToken.None);
        foreach (var operation in new[]
                 {
                     PhoneHomeOperation.Input, PhoneHomeOperation.Transcript,
                     PhoneHomeOperation.KillGeneration, PhoneHomeOperation.ReleaseSlot,
                 })
        {
            world.PeerA.RequestCount(operation).ShouldBeGreaterThanOrEqualTo(1);
            world.PeerB.RequestCount(operation).ShouldBe(0);
        }

        var inventory = await world.RunnerDirectory.GetInventoryAsync(RollingRunnerSettings.Server2, CancellationToken.None);
        inventory.ShouldBeOfType<RunnerInventory.Available>();
        world.PeerA.RequestCount(PhoneHomeOperation.List).ShouldBeGreaterThanOrEqualTo(1);

        await using var db = world.NewDb();
        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == world.SessionA);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    [Test]
    [Timeout(120_000)]
    public async Task Default_placement_follows_the_drain_redirect_and_falls_back_without_one()
    {
        await using var world = await RollingWorld.StartAsync();
        world.RunnerDirectory.ApplyState(RollingRunnerSettings.Server2, Draining(RollingRunnerSettings.Server2Temp));
        await world.SetDefaultsAsync(RollingRunnerSettings.Server2);

        var redirected = await world.ReadTaskAsync((await world.CreateTaskAsync("global redirect")).Id);
        redirected.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        redirected.Created.ShouldContain("source=default");
        redirected.Created.ShouldContain("reason=drain_redirect:server2");
        redirected.Warnings.ShouldBeEmpty();

        await world.SetDefaultsAsync(
            RollingRunnerSettings.Server2,
            new PutRunnerKindDefault(AgentKind.ClaudeCode, RollingRunnerSettings.Server2));
        var kind = await world.ReadTaskAsync((await world.CreateTaskAsync("kind redirect")).Id);
        kind.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        kind.Created.ShouldContain("source=kind-default");
        kind.Created.ShouldContain("reason=drain_redirect:server2");

        var liveB = world.RunnerDirectory.SnapshotLive(RollingRunnerSettings.Server2Temp)!;
        world.RunnerDirectory.Disconnect(liveB, "offline");
        var offline = await world.ReadTaskAsync((await world.CreateTaskAsync("offline redirect")).Id);
        offline.Task.RunnerId.ShouldBeNull();
        offline.Created.ShouldContain("reason=runner_draining");
        offline.Warnings.Count.ShouldBe(1);

        world.RunnerDirectory.ApplyState(RollingRunnerSettings.Server2, Draining(null));
        var nowhere = await world.ReadTaskAsync((await world.CreateTaskAsync("no redirect")).Id);
        nowhere.Task.RunnerId.ShouldBeNull();
        nowhere.Created.ShouldContain("reason=runner_draining");
        nowhere.Warnings.Count.ShouldBe(1);

        var pinned = await world.ReadTaskAsync((await world.CreateTaskAsync("explicit", runnerId: RollingRunnerSettings.Server2)).Id);
        pinned.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2);
        pinned.Task.RunnerSelectionSource.ShouldBe(RunnerSelectionSource.Explicit);
    }

    [Test]
    [Timeout(120_000)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2904_Platform_default_redirects_before_dispatch_and_can_launch_on_the_return_trip(
        bool disconnectTemp, CancellationToken ct)
    {
        const string standing = RollingRunnerSettings.Server2;
        const string temp = RollingRunnerSettings.Server2Temp;
        await using var world = await RollingWorld.StartAsync();
        await world.SetDefaultsAsync(standing);
        (await PostDrainAsync(world, standing, new DrainBody("upgrade", temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        var created = await world.CreateTaskAsync("during drain", platform: RequiredPlatform.Linux);
        var saved = await world.ReadTaskAsync(created.Id);
        saved.Task.RunnerId.ShouldBe(temp);
        created.RunnerId.ShouldBe(temp);
        saved.Task.Status.ShouldBe(AgentTaskStatus.Queued);
        saved.Task.RunnerSelectionSource.ShouldBe(RunnerSelectionSource.GlobalDefault);
        saved.Task.ObservedPlatform.ShouldBe(RunnerPlatformWire.Linux);
        saved.Created.ShouldContain("default=server2 selected=server2-temp reason=drain_redirect:server2");
        saved.Warnings.ShouldBeEmpty();

        (await PostClearAsync(world, standing, token: true)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PostDrainAsync(world, temp, new DrainBody("return", standing, RetireWhenIdle: true), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        if (disconnectTemp)
            world.RunnerDirectory.Disconnect(world.RunnerDirectory.SnapshotLive(temp)!, "offline");
        await world.StampDesktopWorktreeAsync(created.Id);
        for (var tick = 0; tick < 5 && !world.PeerA.FirstLaunch.IsCompleted; tick++)
        {
            await world.TickAsync();
            await world.WaitPrepAsync();
        }

        var launched = (await world.ReadTaskAsync(created.Id)).Task;
        launched.RunnerId.ShouldBe(standing);
        var sessionId = launched.AgentSessionId.ShouldNotBeNull();
        await world.Harness.Provider.GetRequiredService<AgentSessionLaunchQueue>().WaitForIdleAsync(TimeSpan.FromSeconds(60), ct);
        var launch = world.PeerA.Launches.ShouldHaveSingleItem();
        launch.Operation.ShouldBe(PhoneHomeOperation.LaunchPlatformConstrained);
        var request = launch.Payload?.Deserialize<RunnerLaunchRequest>(PhoneHomeFraming.Json);
        request.ShouldNotBeNull().SessionId.ShouldBe(sessionId);
        request.RequiredPlatform.ShouldBe(RunnerPlatformWire.Linux);
        world.PeerB.Launches.ShouldBeEmpty();

        await using var db = world.NewDb();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId, ct);
        session.Status.ShouldBe(SessionStatus.Running, session.FailureReason);
        await world.Queue.FlushSessionAsync(sessionId, ct);
        var brief = await db.SessionQueuedMessages.SingleAsync(m =>
            m.AgentSessionId == sessionId && m.ExecutionTaskId == created.Id, ct);
        // The first submission on a fresh session has no earlier transcript entry.
        var prompt = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.UserPrompt, ct);
        prompt.Sequence.ShouldBeGreaterThan(brief.LastDeliveryBaselineSequence ?? 0);
        prompt.Text.ShouldBe(brief.Body);

        await world.SetDefaultsAsync(standing, new PutRunnerKindDefault(AgentKind.ClaudeCode, temp));
        var kind = await world.ReadTaskAsync((await world.CreateTaskAsync("kind", platform: RequiredPlatform.Linux)).Id);
        kind.Task.RunnerId.ShouldBe(standing);
        kind.Task.RunnerSelectionSource.ShouldBe(RunnerSelectionSource.KindDefault);
        kind.Task.PlacementReason.ShouldBe("drain_redirect:server2-temp");
        var pinned = await world.ReadTaskAsync((await world.CreateTaskAsync("pin", temp, RequiredPlatform.Linux)).Id);
        pinned.Task.RunnerId.ShouldBe(temp);
        pinned.Task.RunnerSelectionSource.ShouldBe(RunnerSelectionSource.Explicit);
    }

    [Test]
    [Timeout(120_000)]
    [Arguments(RunnerPlatformWire.Windows, true)]
    [Arguments(RunnerPlatformWire.Linux, false)]
    public async Task C2904_Drain_redirect_must_match_and_enforce_the_queued_platform(
        string platform, bool currentPeer, CancellationToken ct)
    {
        await using var world = await RollingWorld.StartAsync(new RollingOptions
        {
            PeerBPlatform = platform, PeerBWorkspacePublish = currentPeer,
        });
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "requires enforcement",
            task => task.RequiredPlatform = RequiredPlatform.Linux);
        world.RunnerDirectory.ApplyState(RollingRunnerSettings.Server2, Draining(RollingRunnerSettings.Server2Temp));

        await world.TickAsync();
        await world.WaitPrepAsync();

        await using var db = world.NewDb();
        var saved = await db.AgentTasks.SingleAsync(t => t.Id == id, ct);
        saved.RunnerId.ShouldBe(RollingRunnerSettings.Server2);
        saved.Status.ShouldBe(AgentTaskStatus.Queued);
        world.PeerB.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBe(0);
        world.PeerB.Launches.ShouldBeEmpty();
    }

    [Test]
    [Timeout(120_000)]
    public async Task C2904_Platform_fallback_cannot_reselect_a_draining_runner_when_the_redirect_lacks_platform_support(
        CancellationToken ct)
    {
        // The older temp peer advertises only workspace-repository support.
        await using var world = await RollingWorld.StartAsync(new RollingOptions { PeerBWorkspacePublish = false });
        await world.SetDefaultsAsync(RollingRunnerSettings.Server2);
        world.RunnerDirectory.ApplyState(RollingRunnerSettings.Server2, Draining(RollingRunnerSettings.Server2Temp));

        var refusal = await Should.ThrowAsync<ConflictException>(() =>
            world.CreateTaskAsync("no eligible Linux host", platform: RequiredPlatform.Linux));
        refusal.Code.ShouldBe(RunnerPlatformProblems.Unavailable);
        await using var db = world.NewDb();
        (await db.AgentTasks.AnyAsync(ct)).ShouldBeFalse();
    }

    [Test]
    [Timeout(120_000)]
    public async Task Default_placement_follows_a_retired_runners_redirect_and_falls_back_without_one()
    {
        await using var world = await RollingWorld.StartAsync();
        var now = DateTimeOffset.UtcNow;
        world.RunnerDirectory.ApplyState(RollingRunnerSettings.Server2, new RunnerState(
            true, now, "upgrade", RollingRunnerSettings.Server2Temp, true, now, now, "idle"));
        await world.SetDefaultsAsync(RollingRunnerSettings.Server2);

        var redirected = await world.ReadTaskAsync((await world.CreateTaskAsync("retired redirect")).Id);
        redirected.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        redirected.Created.ShouldContain("reason=drain_redirect:server2");
        redirected.Warnings.ShouldBeEmpty();

        world.RunnerDirectory.ApplyState(RollingRunnerSettings.Server2, new RunnerState(
            true, now, "upgrade", null, true, now, now, "idle"));
        var nowhere = await world.ReadTaskAsync((await world.CreateTaskAsync("retired nowhere")).Id);
        nowhere.Task.RunnerId.ShouldBeNull();
        nowhere.Created.ShouldContain("reason=runner_retired");
        nowhere.Warnings.Count.ShouldBe(1);
    }

    [Test]
    [Timeout(180_000)]
    public async Task A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror()
    {
        await using var world = await RollingWorld.StartAsync();
        world.PeerA.SilentFor(PhoneHomeOperation.WorkspaceMirror);
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "in-flight-drain");

        await world.TickAsync();
        var mirror = await world.PeerA.WaitForAsync(PhoneHomeOperation.WorkspaceMirror, TimeSpan.FromSeconds(15));
        var request = mirror.Payload?.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json);
        request.ShouldNotBeNull();
        var oldPath = "/work/runners/server2/" + request.Name;
        var newPath = "/work/worktrees/" + request.Name;

        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2, new DrainBody("during mirror", RollingRunnerSettings.Server2Temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        await world.TickAsync();

        var during = await world.ReadTaskAsync(id);
        during.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2);
        during.Task.RemoteWorktreePath.ShouldBeNull();
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(0);
        world.PeerB.Launches.ShouldBeEmpty();

        await world.PeerA.EmitAsync(new PhoneHomeFrame(
            PhoneHomeFrameKind.Result, mirror.Epoch, mirror.RequestId, mirror.Operation,
            JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceMirrorResponse(oldPath), PhoneHomeFraming.Json)));
        await world.WaitPrepAsync();

        for (var tick = 0; tick < 6 && !world.PeerB.FirstLaunch.IsCompleted; tick++)
        {
            await world.TickAsync();
            await world.WaitPrepAsync();
        }

        // CARD-2737: the dispatch tick only enqueues the launch; wait for the frame itself, not for a tick count.
        await world.PeerB.FirstLaunch.WaitAsync(TimeSpan.FromSeconds(60));
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBeGreaterThanOrEqualTo(1);
        world.PeerB.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBeGreaterThanOrEqualTo(1);
        world.PeerB.Launches.Count.ShouldBe(1);
        var cwd = world.PeerB.Launches[0].Payload?.Deserialize<RunnerLaunchRequest>(PhoneHomeFraming.Json)?.Cwd;
        cwd.ShouldBe(newPath);
        cwd.ShouldNotBe(oldPath);
        var saved = await world.ReadTaskAsync(id);
        saved.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        saved.Task.RemoteWorktreePath.ShouldBe(newPath);
    }

    [Test]
    [Timeout(180_000)]
    public async Task A_mirror_that_finishes_after_the_queued_snapshot_is_removed_before_the_redirect_launch()
    {
        await using var world = await RollingWorld.StartAsync();
        world.PeerA.SilentFor(PhoneHomeOperation.WorkspaceMirror);
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "stale-snapshot");

        await world.TickAsync();
        var mirror = await world.PeerA.WaitForAsync(PhoneHomeOperation.WorkspaceMirror, TimeSpan.FromSeconds(15));
        var request = mirror.Payload?.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json);
        request.ShouldNotBeNull();
        var oldPath = "/work/runners/server2/" + request.Name;
        var newPath = "/work/worktrees/" + request.Name;

        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2, new DrainBody("after snapshot", RollingRunnerSettings.Server2Temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        // The mirror commits after this tick has loaded Queued rows and before that row's hold
        // check. The preparer records the path before it drops the in-flight entry.
        await world.TickAsync(dispatcher =>
        {
            dispatcher.AfterQueuedSnapshotAsync = async (_, _) =>
            {
                await world.PeerA.EmitAsync(new PhoneHomeFrame(
                    PhoneHomeFrameKind.Result, mirror.Epoch, mirror.RequestId, mirror.Operation,
                    JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceMirrorResponse(oldPath), PhoneHomeFraming.Json)));
                await world.WaitPrepAsync();
            };
        });

        for (var tick = 0; tick < 6 && !world.PeerB.FirstLaunch.IsCompleted; tick++)
        {
            await world.TickAsync();
            await world.WaitPrepAsync();
        }

        // CARD-2737: the dispatch tick only enqueues the launch; wait for the frame itself, not for a tick count.
        await world.PeerB.FirstLaunch.WaitAsync(TimeSpan.FromSeconds(60));
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBeGreaterThanOrEqualTo(1);
        world.PeerB.Launches.Count.ShouldBe(1);
        var cwd = world.PeerB.Launches[0].Payload?.Deserialize<RunnerLaunchRequest>(PhoneHomeFraming.Json)?.Cwd;
        cwd.ShouldBe(newPath);
        var saved = await world.ReadTaskAsync(id);
        saved.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        saved.Task.RemoteWorktreePath.ShouldBe(cwd);
    }

    [Test]
    [Timeout(120_000)]
    public async Task A_rebind_after_the_tracker_is_cleared_saves_the_runner_it_announces()
    {
        await using var world = await RollingWorld.StartAsync();
        const string stalePath = "/work/runners/server2/detached";
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "detached", task =>
            task.RemoteWorktreePath = stalePath);
        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2, new DrainBody("detach", RollingRunnerSettings.Server2Temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        // An earlier row's claim rollback calls ChangeTracker.Clear. This tick has only one
        // queued row, so the hook is that clear: the snapshot entity is detached before rebind.
        await world.TickAsync(dispatcher =>
        {
            dispatcher.AfterQueuedSnapshotAsync = (db, _) =>
            {
                ((AppDbContext)db).ChangeTracker.Clear();
                return Task.CompletedTask;
            };
        });

        var saved = await world.ReadTaskAsync(id);
        saved.Warnings.ShouldContain(text => text.Contains(
            "drain_redirect from=server2 to=server2-temp", StringComparison.Ordinal));
        saved.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        saved.Task.RemoteWorktreePath.ShouldNotBe(stalePath);
    }

    [Test]
    [Timeout(120_000)]
    public async Task Loader_skips_a_state_row_for_an_unknown_runner_and_still_applies_configured_rows()
    {
        await using var world = await RollingWorld.StartAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var db = world.NewDb())
        {
            db.SessionRunnerStates.Add(new SessionRunnerState
            {
                RunnerId = RollingRunnerSettings.Server2,
                Draining = true,
                DrainReason = "kept",
                UpdatedAt = now,
            });
            db.SessionRunnerStates.Add(new SessionRunnerState
            {
                RunnerId = "gone-runner",
                Draining = true,
                DrainReason = "unknown",
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var rebuilt = new PhoneHomeRunnerDirectory(
            world.Host.Local,
            Options.Create(world.Configured),
            world.Host.App.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System);
        var loader = new RunnerStateLoader(
            world.Host.App.Services.GetRequiredService<IServiceScopeFactory>(), rebuilt);
        await loader.StartAsync(CancellationToken.None);

        var kept = rebuilt.DrainState(RollingRunnerSettings.Server2);
        kept.ShouldNotBeNull();
        kept!.Draining.ShouldBeTrue();
        kept.DrainReason.ShouldBe("kept");
        rebuilt.DrainState("gone-runner").ShouldBeNull();
    }

    [Test]
    [Timeout(180_000)]
    public async Task A_queued_task_bound_to_a_draining_runner_is_rebound_to_the_redirect_before_claim()
    {
        await using var world = await RollingWorld.StartAsync();
        var later = DateTime.UtcNow.AddMinutes(10);
        var moved = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "moved", task =>
        {
            task.RemoteWorktreePath = "/work/worktrees/old";
            task.RemotePrepFailures = 2;
            task.DispatchNotBeforeAt = later;
            task.RunnerSelectionSource = RunnerSelectionSource.GlobalDefault;
        });
        var explicitTask = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "explicit", task =>
            task.RunnerSelectionSource = RunnerSelectionSource.Explicit);
        var stayed = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "live", task =>
        {
            task.Status = AgentTaskStatus.Dispatched;
            task.AgentSessionId = world.SessionA;
            task.RunnerSelectionSource = RunnerSelectionSource.Explicit;
        });

        var drained = await PostDrainAsync(
            world, RollingRunnerSettings.Server2, new DrainBody("move unlaunched", RollingRunnerSettings.Server2Temp), token: true);
        drained.StatusCode.ShouldBe(HttpStatusCode.OK);

        for (var tick = 0; tick < 5 && world.PeerB.Launches.Count < 2; tick++)
        {
            await world.TickAsync();
            await world.WaitPrepAsync();
        }

        // CARD-2737: the dispatch tick only enqueues the launches; wait for the frames themselves.
        await world.PeerB.FirstLaunch.WaitAsync(TimeSpan.FromSeconds(60));
        var secondFrame = DateTime.UtcNow.AddSeconds(60);
        while (world.PeerB.Launches.Count < 2 && DateTime.UtcNow < secondFrame)
            await Task.Delay(20);

        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(1);
        world.PeerA.Launches.ShouldBeEmpty();
        world.PeerB.Launches.Count.ShouldBe(2);
        world.PeerB.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBeGreaterThanOrEqualTo(1);
        await AssertRebindAsync(world, moved, RunnerSelectionSource.GlobalDefault);
        await AssertRebindAsync(world, explicitTask, RunnerSelectionSource.Explicit);
        await using var db = world.NewDb();
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == stayed)).RunnerId.ShouldBe(RollingRunnerSettings.Server2);
    }

    [Test]
    [Timeout(180_000)]
    [Arguments("released")]
    [Arguments("old-runner-refuses")]
    public async Task C0824_DrainRebindReleasesTheOldSlotFirst(string mode)
    {
        // CARD-0824 D-3 (review 3a354688). A queued task still bound to a workspace slot on the draining runner A
        // moves to B only after A confirms the slot released. A refusal keeps the task on A with the slot and a
        // workspace_slot_release_pending hold; a later tick (a fresh dispatcher scope, as after a server restart)
        // retries. B is never asked to release A's slot, and no lease is ever left on A for a task bound to B.
        await using var world = await RollingWorld.StartAsync();
        var refuse = mode == "old-runner-refuses";
        world.PeerA.Reply = frame => frame.Operation != PhoneHomeOperation.WorkspaceSlotRelease
            ? null
            : refuse
                ? new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                    ErrorCode: PhoneHomeProblemTypes.UnsupportedTarget, ErrorDetail: WorkspaceSlotCodes.GenerationMismatch, StatusCode: 409)
                : new PhoneHomeFrame(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                    JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceSlotReleaseResponse("released", "ws-01", 3), PhoneHomeFraming.Json));
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "slot-bound", task =>
        {
            task.RemoteWorktreePath = "/work/worktrees/ws-01";
            task.RemoteWorkspaceSlotId = "ws-01";
            task.RemoteWorkspaceSlotGeneration = 3;
        });
        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2, new DrainBody("slot drain", RollingRunnerSettings.Server2Temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        await world.TickAsync();

        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(1, "the old runner is asked first");
        var sent = world.PeerA.Incoming.ToArray().First(frame => frame.Kind == PhoneHomeFrameKind.Request
            && frame.Operation == PhoneHomeOperation.WorkspaceSlotRelease).Payload!.Value
            .Deserialize<PhoneHomeWorkspaceSlotReleaseRequest>(PhoneHomeFraming.Json);
        sent.ShouldBe(new PhoneHomeWorkspaceSlotReleaseRequest("ws-01", 3, id));
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(0, "a slot is never a legacy removal");
        if (refuse)
        {
            var held = await world.ReadTaskAsync(id);
            held.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2, "no rebind while the old lease is unconfirmed");
            held.Task.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();
            held.Task.RemoteWorktreePath.ShouldBe("/work/worktrees/ws-01");
            (await world.EventTextAsync(id)).ShouldContain(text => text.Contains(DispatchHoldDetails.WorkspaceSlotReleasePending(
                RollingRunnerSettings.Server2, "ws-01", 3, RollingRunnerSettings.Server2Temp), StringComparison.Ordinal));
            world.PeerB.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBe(0);
            refuse = false;
            await world.TickAsync();
            world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(2, "the pending release is retried");
        }

        var moved = await world.ReadTaskAsync(id);
        moved.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        moved.Task.RemoteWorkspaceSlotReleasedAt.ShouldNotBeNull("released on the old runner before the move");
        moved.Task.RemoteWorkspaceSlotId.ShouldBe("ws-01", "slot history kept");
        world.PeerB.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(0, "the new runner is never asked for the old slot");
    }

    [Test]
    [Timeout(180_000)]
    public async Task C0824_DrainSlotUnknownIsBoundedAndAnOperatorRecordsTheRelease()
    {
        // CARD-0824 review f4c293bc D-1. The draining runner A answers every release with 409 slot_unknown. The drain
        // rebind asks at most three times, records workspace_slot_release_stuck once and holds with that code; it never
        // guesses a release. The operator route records the release (operator token, matching task and generation,
        // only once the bound is reached), and the next tick moves the task to B without asking A again.
        await using var world = await RollingWorld.StartAsync();
        world.PeerA.Reply = frame => frame.Operation != PhoneHomeOperation.WorkspaceSlotRelease
            ? null
            : new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                ErrorCode: PhoneHomeProblemTypes.UnsupportedTarget, ErrorDetail: WorkspaceSlotCodes.UnknownSlot, StatusCode: 409);
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "slot-unknown", task =>
        {
            task.RemoteWorktreePath = "/work/worktrees/ws-01";
            task.RemoteWorkspaceSlotId = "ws-01";
            task.RemoteWorkspaceSlotGeneration = 3;
        });
        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2, new DrainBody("slot drain", RollingRunnerSettings.Server2Temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var record = $"/api/session-runners/{RollingRunnerSettings.Server2}/workspace-slots/ws-01/record-release";
        var token = OperatorTokenFile.ReadOrCreate(world.Host.OperatorTokenPath);

        await world.TickAsync();
        (await world.Host.PostOperatorAsync(record, new RecordReleaseBody(id, 3, "runner lost the slot"), token))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict, "the operator records a release only once the bound is reached");
        for (var tick = 0; tick < 4; tick++)
            await world.TickAsync();

        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(3, "slot_unknown is asked a bounded number of times");
        var held = await world.ReadTaskAsync(id);
        held.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2, "an unknown slot is never a guessed release");
        held.Task.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();
        var events = await world.EventTextAsync(id);
        events.Count(text => text.StartsWith(WorkspaceSlotCodes.ReleaseUnknown + ": slot ws-01 generation 3 ", StringComparison.Ordinal)).ShouldBe(3);
        events.Count(text => text.StartsWith(WorkspaceSlotCodes.ReleaseStuck + ": slot ws-01 generation 3 ", StringComparison.Ordinal)).ShouldBe(1);
        events.ShouldContain(text => text.Contains("Held: " + WorkspaceSlotCodes.ReleaseStuck + ": ", StringComparison.Ordinal),
            "the hold names the stuck code for the operator");
        world.PeerB.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBe(0);

        (await world.Host.PostOperatorAsync(record, new RecordReleaseBody(id, 3, "runner lost the slot"), token: null))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await world.Host.PostOperatorAsync(record, new RecordReleaseBody(id, 2, "runner lost the slot"), token))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict, "the generation must match");
        (await world.Host.PostOperatorAsync(
                $"/api/session-runners/{RollingRunnerSettings.Server2Temp}/workspace-slots/ws-01/record-release",
                new RecordReleaseBody(id, 3, "runner lost the slot"), token))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict, "the runner must be the one the task is bound to");
        (await world.Host.PostOperatorAsync(record, new RecordReleaseBody(id, 3, "runner lost the slot"), token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await world.ReadTaskAsync(id)).Task.RemoteWorkspaceSlotReleasedAt.ShouldNotBeNull();

        await world.TickAsync();
        var moved = await world.ReadTaskAsync(id);
        moved.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        moved.Task.RemoteWorkspaceSlotId.ShouldBe("ws-01", "slot history kept");
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(3, "a recorded release is not asked again");
        world.PeerB.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(0);
        (await world.EventTextAsync(id)).ShouldContain(
            text => text.StartsWith("workspace_slot_release_recorded: slot ws-01 generation 3 ", StringComparison.Ordinal));
    }

    [Test]
    [Timeout(180_000)]
    public async Task C1649_RecordReleaseStampsOnlyTheStuckAttemptOfATaskThatIsNotLive()
    {
        // CARD-1649 A-1 and A-2 (review f742a321). The stuck record names the task attempt whose release is stuck. A runner
        // whose state was reset can hand the same task the same slot and generation again on a new attempt: the operator
        // route then refuses with workspace_slot_release_attempt_mismatch and never stamps that live lease. A task that is
        // Dispatched, Working or Blocked is refused with workspace_slot_release_task_live. The stuck attempt of a task that
        // is not live is still recorded, and the audit event names the requester (bounded, never the operator token).
        await using var world = await RollingWorld.StartAsync();
        world.PeerA.Reply = frame => frame.Operation != PhoneHomeOperation.WorkspaceSlotRelease
            ? null
            : new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                ErrorCode: PhoneHomeProblemTypes.UnsupportedTarget, ErrorDetail: WorkspaceSlotCodes.UnknownSlot, StatusCode: 409);
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "slot-stuck-attempt", task =>
        {
            task.RemoteWorktreePath = "/work/worktrees/ws-01";
            task.RemoteWorkspaceSlotId = "ws-01";
            task.RemoteWorkspaceSlotGeneration = 3;
        });
        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2, new DrainBody("slot drain", RollingRunnerSettings.Server2Temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        for (var tick = 0; tick < 4; tick++)
            await world.TickAsync();
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(3);
        (await world.EventTextAsync(id)).Count(text => text.StartsWith(
            WorkspaceSlotCodes.ReleaseStuck + ": slot ws-01 generation 3 ", StringComparison.Ordinal)).ShouldBe(1);
        var record = $"/api/session-runners/{RollingRunnerSettings.Server2}/workspace-slots/ws-01/record-release";
        var token = OperatorTokenFile.ReadOrCreate(world.Host.OperatorTokenPath);
        var body = new RecordReleaseBody(id, 3, "runner lost the slot", "operator-x");

        async Task SetAsync(int attempt, AgentTaskStatus status)
        {
            await using var db = world.NewDb();
            var row = await db.AgentTasks.SingleAsync(t => t.Id == id);
            row.Attempt = attempt;
            row.Status = status;
            await db.SaveChangesAsync();
        }

        async Task RefusedAsync(RecordReleaseBody request, HttpStatusCode status, string? code, string because)
        {
            using var response = await world.Host.PostOperatorAsync(record, request, token);
            response.StatusCode.ShouldBe(status, because);
            if (code is not null)
                (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().ShouldBe(code, because);
            (await world.ReadTaskAsync(id)).Task.RemoteWorkspaceSlotReleasedAt.ShouldBeNull(because);
        }

        // A reset runner leased the same slot and generation to the same task again on attempt 2.
        await SetAsync(2, AgentTaskStatus.Queued);
        await RefusedAsync(body, HttpStatusCode.Conflict, "workspace_slot_release_attempt_mismatch", "a new attempt is a live lease");
        await SetAsync(2, AgentTaskStatus.Working);
        // CARD-1673 (M49-L): the live-status pre-check answers before the attempt check, so a running new attempt is
        // task_live, never attempt_mismatch.
        await RefusedAsync(
            body, HttpStatusCode.Conflict, "workspace_slot_release_task_live", "a new attempt that runs is a live lease");
        foreach (var live in new[] { AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked })
        {
            await SetAsync(1, live);
            await RefusedAsync(body, HttpStatusCode.Conflict, "workspace_slot_release_task_live", $"a {live} task holds its lease");
        }

        await SetAsync(1, AgentTaskStatus.Queued);
        using (var denied = await world.Host.PostOperatorAsync(record, body, token: null))
            denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await RefusedAsync(body with { Requester = new string('r', 65) }, HttpStatusCode.BadRequest, null, "the requester is bounded");
        await RefusedAsync(body with { Requester = token }, HttpStatusCode.BadRequest, null, "the requester is never the operator token");
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(3, "no refusal asks the runner");

        using (var recorded = await world.Host.PostOperatorAsync(record, body, token))
            recorded.StatusCode.ShouldBe(HttpStatusCode.OK, "the stuck attempt of a task that is not live is recorded");
        (await world.ReadTaskAsync(id)).Task.RemoteWorkspaceSlotReleasedAt.ShouldNotBeNull();
        var audit = (await world.EventTextAsync(id)).Where(text => text.StartsWith(
            WorkspaceSlotCodes.ReleaseRecorded + ": slot ws-01 generation 3 ", StringComparison.Ordinal)).ShouldHaveSingleItem();
        audit.ShouldContain("by the operator 'operator-x'");
        audit.ShouldContain("runner lost the slot");
        audit.ShouldNotContain(token);
    }

    [Test]
    [Timeout(120_000)]
    public async Task A_queued_task_on_a_draining_runner_without_an_eligible_redirect_is_held()
    {
        await using (var world = await RollingWorld.StartAsync())
        {
            var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "no-redirect");
            (await PostDrainAsync(world, RollingRunnerSettings.Server2, new DrainBody("hold"), token: true))
                .StatusCode.ShouldBe(HttpStatusCode.OK);
            await world.TickAsync();
            await world.TickAsync();
            await AssertHeldAsync(world, id);
        }

        await using (var world = await RollingWorld.StartAsync())
        {
            var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "offline-redirect");
            var liveB = world.RunnerDirectory.SnapshotLive(RollingRunnerSettings.Server2Temp)!;
            world.RunnerDirectory.Disconnect(liveB, "offline");
            (await PostDrainAsync(
                    world, RollingRunnerSettings.Server2,
                    new DrainBody("hold", RollingRunnerSettings.Server2Temp), token: true))
                .StatusCode.ShouldBe(HttpStatusCode.OK);
            await world.TickAsync();
            await world.TickAsync();
            await AssertHeldAsync(world, id);
            (await world.ReadTaskAsync(id)).Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2);
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task Clear_drain_restores_new_work_and_resets_the_retire_fields()
    {
        await using var world = await RollingWorld.StartAsync();
        world.RunnerDirectory.ApplyState(RollingRunnerSettings.Server2, new RunnerState(
            true, DateTimeOffset.UtcNow, "upgrade", RollingRunnerSettings.Server2Temp, true,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "idle"));
        await world.SetDefaultsAsync(RollingRunnerSettings.Server2);

        var denied = await PostClearAsync(world, RollingRunnerSettings.Server2, token: false, proxied: true);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        world.RunnerDirectory.DrainState(RollingRunnerSettings.Server2)!.Draining.ShouldBeTrue();

        var (raw, hash) = AgentTaskService.NewToken();
        var callerId = await world.SeedQueuedAsync(RollingRunnerSettings.Server2Temp, "clear-caller", task =>
            task.TokenHash = hash);
        var cleared = await PostClearAsync(world, RollingRunnerSettings.Server2, token: true, taskToken: raw);
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using (var db = world.NewDb())
        {
            var row = await db.SessionRunnerStates.SingleAsync(s => s.RunnerId == RollingRunnerSettings.Server2);
            row.Draining.ShouldBeFalse();
            row.DrainReason.ShouldBe("cleared");
            row.UpdatedByTaskId.ShouldBe(callerId);
            row.RedirectTo.ShouldBeNull();
            row.RetiredAt.ShouldBeNull();
            row.RetireWhenIdle.ShouldBeFalse();
            row.IdleObservedAt.ShouldBeNull();
            row.RetireReason.ShouldBeNull();
        }

        var created = await world.ReadTaskAsync((await world.CreateTaskAsync("after clear")).Id);
        created.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2);
        var status = await ReadStatusAsync(world, RollingRunnerSettings.Server2);
        status.GetProperty("acceptingNewWork").GetBoolean().ShouldBeTrue();
        status.GetProperty("draining").GetBoolean().ShouldBeFalse();
        status.GetProperty("drainReason").GetString().ShouldBe("cleared");
    }

    [Test]
    [Timeout(120_000)]
    public async Task Status_reports_sessions_queued_tasks_and_runner_sessions_per_runner()
    {
        await using var world = await RollingWorld.StartAsync();
        await world.SeedSessionAsync(SessionStatus.Starting, RollingRunnerSettings.Server2);
        await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "waiting");
        world.PeerA.Sessions.Add(new RunnerSessionDto(
            Guid.NewGuid(), 1, DateTime.UtcNow, "Running", null, "", 0, AcceptedStartedAt: DateTime.UtcNow));
        world.PeerA.Sessions.Add(new RunnerSessionDto(
            Guid.NewGuid(), 1, DateTime.UtcNow, "Exited", 0, "done", 0, AcceptedStartedAt: DateTime.UtcNow));
        await world.RunnerDirectory.GetInventoryAsync(RollingRunnerSettings.Server2, CancellationToken.None);
        await world.RunnerDirectory.GetInventoryAsync(RollingRunnerSettings.Server2Temp, CancellationToken.None);

        var server2 = await ReadStatusAsync(world, RollingRunnerSettings.Server2);
        NullableInt(server2, "sessions").ShouldBe(2);
        NullableInt(server2, "queuedTasks").ShouldBe(1);
        NullableInt(server2, "runnerSessions").ShouldBe(1);
        var temp = await ReadStatusAsync(world, RollingRunnerSettings.Server2Temp);
        NullableInt(temp, "sessions").ShouldBe(0);
        NullableInt(temp, "queuedTasks").ShouldBe(0);
        NullableInt(temp, "runnerSessions").ShouldBe(0);

        world.RunnerDirectory.ApplyState(RollingRunnerSettings.Server2, Draining(null, "upgrade window"));
        var drained = await ReadStatusAsync(world, RollingRunnerSettings.Server2);
        drained.GetProperty("drainReason").GetString().ShouldBe("upgrade window");
        drained.GetProperty("drainedAt").ValueKind.ShouldNotBe(JsonValueKind.Null);
    }

    [Test]
    [Timeout(180_000)]
    public async Task A_source_landing_mutation_for_a_draining_runner_is_admitted_held_and_never_moved()
    {
        await using var world = await RollingWorld.StartAsync();
        var drained = await PostDrainAsync(
            world, RollingRunnerSettings.Server2, new DrainBody("keep snapshot", RollingRunnerSettings.Server2Temp), token: true);
        drained.StatusCode.ShouldBe(HttpStatusCode.OK);

        HttpStatusCode status;
        AgentTaskCreatedDto? created = null;
        var refusedBecause = "";
        try
        {
            created = await world.CreateSourceLandingAsync();
            status = HttpStatusCode.Created;
        }
        catch (ServiceUnavailableException ex)
        {
            status = HttpStatusCode.ServiceUnavailable;
            refusedBecause = ex.Code + " " + ex.Message;
        }
        catch (ConflictException ex)
        {
            status = (HttpStatusCode)ex.StatusCode;
            refusedBecause = ex.Code + " " + ex.Message;
        }

        status.ShouldBe(HttpStatusCode.Created, refusedBecause);
        var saved = await world.ReadTaskAsync(created!.Id);
        await world.TickAsync();
        saved = await world.ReadTaskAsync(created.Id);
        saved.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2);
        saved.Task.Status.ShouldBe(AgentTaskStatus.Queued);
        var events = await world.EventTextAsync(created.Id);
        events.ShouldContain(text => text.Contains(DispatchHoldDetails.RunnerDraining(
            RollingRunnerSettings.Server2, "keep snapshot", RollingRunnerSettings.Server2Temp), StringComparison.Ordinal));
        events.ShouldNotContain(text => text.Contains("drain_redirect", StringComparison.Ordinal));
        world.PeerB.Launches.ShouldBeEmpty();
        world.PeerB.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBe(0);
    }

    [Test]
    [Timeout(180_000)]
    public async Task A_rebound_task_waits_for_capacity_on_the_redirect_target()
    {
        await using var world = await RollingWorld.StartAsync(new RollingOptions
        {
            ConfigureSettings = settings => settings.Runners[RollingRunnerSettings.Server2Temp].MaxCapacity = 1,
            PeerBCapacity = 1,
        });
        await world.SeedSessionAsync(SessionStatus.Running, RollingRunnerSettings.Server2Temp);
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "capacity");
        var beforeRedirect = (await world.ReadTaskAsync(id)).Task.ConcurrencyToken;
        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2, new DrainBody("to temp", RollingRunnerSettings.Server2Temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        await world.TickAsync();
        await world.WaitPrepAsync();
        var held = await world.ReadTaskAsync(id);
        held.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        held.Task.Status.ShouldBe(AgentTaskStatus.Queued);
        held.Task.ConcurrencyToken.ShouldNotBe(beforeRedirect, "a stale claim on the original runner must lose");
        world.PeerB.Launches.Count.ShouldBe(0);

        await using (var db = world.NewDb())
        {
            await db.AgentSessions.Where(s => s.RunnerId == RollingRunnerSettings.Server2Temp)
                .ExecuteUpdateAsync(s => s.SetProperty(row => row.Status, SessionStatus.Stopped));
        }

        for (var tick = 0; tick < 5 && !world.PeerB.FirstLaunch.IsCompleted; tick++)
        {
            await world.TickAsync();
            await world.WaitPrepAsync();
        }

        // CARD-2737: the dispatch tick only enqueues the launch; wait for the frame itself, not for a tick count.
        await world.PeerB.FirstLaunch.WaitAsync(TimeSpan.FromSeconds(60));
        world.PeerB.Launches.Count.ShouldBe(1);
    }

    [Test]
    [Timeout(180_000)]
    public async Task A_rebind_survives_a_failed_target_mirror_and_a_fresh_dispatcher_without_a_second_rebind()
    {
        var clock = QueueTestClock.Advancing();
        await using var world = await RollingWorld.StartAsync(new RollingOptions { Clock = clock });
        world.PeerBMirrorErrors = 1;
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "retry-mirror", task =>
            task.RemoteWorktreePath = "/work/worktrees/once");
        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2, new DrainBody("once", RollingRunnerSettings.Server2Temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        await world.TickAsync();
        await world.WaitPrepAsync();
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(1);
        (await world.EventTextAsync(id)).Count(text => text.Contains("drain_redirect from=server2 to=server2-temp", StringComparison.Ordinal))
            .ShouldBe(1);

        clock.Advance(TimeSpan.FromSeconds(31));
        for (var tick = 0; tick < 5 && !world.PeerB.FirstLaunch.IsCompleted; tick++)
        {
            await world.TickAsync();
            await world.WaitPrepAsync();
        }

        // CARD-2737: the dispatch tick only enqueues the launch; wait for the frame itself, not for a tick count.
        await world.PeerB.FirstLaunch.WaitAsync(TimeSpan.FromSeconds(60));
        world.PeerB.Launches.Count.ShouldBe(1);
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(1);
        (await world.EventTextAsync(id)).Count(text => text.Contains("drain_redirect from=server2 to=server2-temp", StringComparison.Ordinal))
            .ShouldBe(1);
    }

    [Test]
    [Timeout(180_000)]
    public async Task A_failed_workspace_remove_on_the_draining_runner_does_not_block_the_rebind()
    {
        await using var world = await RollingWorld.StartAsync();
        world.PeerARemoveErrors = 1;
        const string oldPath = "/work/worktrees/stuck";
        var dispatchSha = new string('a', 40);
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "remove-fails", task =>
        {
            task.RemoteWorktreePath = oldPath;
            task.WorktreeBaseSha = dispatchSha;
        });
        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2, new DrainBody("remove fails", RollingRunnerSettings.Server2Temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        for (var tick = 0; tick < 5 && !world.PeerB.FirstLaunch.IsCompleted; tick++)
        {
            await world.TickAsync();
            await world.WaitPrepAsync();
        }

        // CARD-2737: the dispatch tick only enqueues the launch; wait for the frame itself, not for a tick count.
        await world.PeerB.FirstLaunch.WaitAsync(TimeSpan.FromSeconds(60));
        var saved = await world.ReadTaskAsync(id);
        saved.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        (await world.EventTextAsync(id)).ShouldContain(text => text.Contains(oldPath, StringComparison.Ordinal));
        world.PeerA.Incoming.Single(frame => frame.Operation == PhoneHomeOperation.WorkspaceRemove)
            .Payload!.Value.Deserialize<PhoneHomeWorkspaceRemoveRequest>(PhoneHomeFraming.Json)!
            .PublishedSha.ShouldBe(dispatchSha);
        world.PeerB.Launches.Count.ShouldBe(1);
    }

    [Test]
    [Timeout(120_000)]
    public async Task A_message_queued_while_a_session_on_a_draining_runner_is_busy_is_delivered_after_its_turn()
    {
        await using var world = await RollingWorld.StartAsync();
        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2, new DrainBody("busy session", RollingRunnerSettings.Server2Temp), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        await StoreAwareTranscript.WriteAsync(world.Harness.Provider, world.SessionA, () => BridgeQueueHarness.InsertEntryAsync(
            world.SessionA, TranscriptKinds.UserPrompt, "open-turn", timestamp: DateTime.UtcNow,
            connectionString: world.Schema.ConnectionString));

        const string message = "after-the-turn";
        await world.Queue.EnqueueAsync(
            world.SessionA, message, MessageSendMode.WhenIdle, CancellationToken.None, deliverIfIdle: false);
        world.PeerA.Inputs.ShouldNotContain(frame => InputText(frame) == message);

        await StoreAwareTranscript.SetWorkingAsync(world.Harness.Provider, world.Schema.ConnectionString, world.SessionA, false);
        await world.Queue.OnTurnEndAsync(world.SessionA, CancellationToken.None);

        world.PeerA.Inputs.ShouldContain(frame => InputText(frame) == message);
        await using var db = world.NewDb();
        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == world.SessionA);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    [Test]
    [Timeout(120_000)]
    public async Task Remote_prep_refuses_a_runner_that_began_draining_after_the_claim_check()
    {
        await using var world = await RollingWorld.StartAsync(new RollingOptions
        {
            Directory = host => new AfterClaimCheckDirectory(host.Directory, () =>
                host.Directory.ApplyState(RollingRunnerSettings.Server2, Draining(null, "after claim check"))),
        });
        var id = await world.SeedQueuedAsync(RollingRunnerSettings.Server2, "late-drain");
        await world.TickAsync();
        await world.WaitPrepAsync();

        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBe(0);
        var saved = await world.ReadTaskAsync(id);
        saved.Task.Status.ShouldBe(AgentTaskStatus.Queued);
        saved.Task.FailureReason.ShouldBeNull();
        (await world.EventTextAsync(id)).ShouldContain(text =>
            text.Contains("draining", StringComparison.OrdinalIgnoreCase));
    }

    [Test]
    public async Task C0750_Disconnect_after_claim_check_records_a_warning_without_starting_remote_prep()
    {
        const string runner = RollingRunnerSettings.Server2;
        await using var world = await RollingWorld.StartAsync(new RollingOptions
        {
            Directory = host => new AfterClaimCheckDirectory(host.Directory, () =>
                host.Directory.Disconnect(host.Directory.SnapshotLive(runner)!, "transport_abort")),
        });
        var id = await world.SeedQueuedAsync(runner, "late-disconnect");
        await world.TickAsync();
        await world.WaitPrepAsync();

        var saved = await world.ReadTaskAsync(id);
        saved.Warnings.ShouldContain(text => text.Contains(
            $"RunnerUnavailable: runner '{runner}' is not dispatch-eligible", StringComparison.Ordinal));
        saved.Task.Status.ShouldBe(AgentTaskStatus.Queued);
        saved.Task.RemoteWorktreePath.ShouldBeNull();
        saved.Task.RemotePrepFailures.ShouldBe(0);
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBe(0);
    }

    [Test]
    [Timeout(120_000)]
    public async Task Drain_redirect_validation_refuses_unknown_disabled_desktop_self_and_draining_targets()
    {
        var secretA = "rolling-a-" + Guid.NewGuid().ToString("N");
        var secretB = "rolling-b-" + Guid.NewGuid().ToString("N");
        var settings = RollingRunnerSettings.Pair(secretA, secretB);
        settings.Runners["server2-off"] = RollingRunnerSettings.Entry("off", "off-secret");
        settings.Runners["server2-off"].Enabled = false;
        await using var world = await RollingWorld.StartAsync(new RollingOptions { Settings = settings });

        await RefuseRedirectAsync(world, "nope", "unknown");
        await RefuseRedirectAsync(world, "server2-off", "disabled");
        await RefuseRedirectAsync(world, "desktop", "desktop");
        await RefuseRedirectAsync(world, RollingRunnerSettings.Server2, "self");

        (await PostDrainAsync(
                world, RollingRunnerSettings.Server2Temp, new DrainBody("temp first", RollingRunnerSettings.Server2), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        await RefuseRedirectAsync(world, RollingRunnerSettings.Server2Temp, "draining target");

        (await PostDrainAsync(world, RollingRunnerSettings.Server2, new DrainBody(""), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest, "empty reason");
        (await PostDrainAsync(world, RollingRunnerSettings.Server2, new DrainBody(new string('x', 201)), token: true))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest, "201-character reason");
    }

    private static RunnerState Draining(string? redirect, string reason = "upgrade") => new(
        true, DateTimeOffset.UtcNow, reason, redirect, false, null, null, null);

    private static async Task AssertRebindAsync(RollingWorld world, Guid id, RunnerSelectionSource source)
    {
        var saved = await world.ReadTaskAsync(id);
        saved.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        saved.Task.RunnerSelectionSource.ShouldBe(source);
        (await world.EventTextAsync(id)).ShouldContain(text =>
            text.Contains("drain_redirect from=server2 to=server2-temp", StringComparison.Ordinal));
    }

    private static async Task AssertHeldAsync(RollingWorld world, Guid id)
    {
        var saved = await world.ReadTaskAsync(id);
        saved.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2);
        saved.Task.Status.ShouldBe(AgentTaskStatus.Queued);
        var held = (await world.EventTextAsync(id)).Where(text => text.StartsWith("Held:", StringComparison.Ordinal)).ToList();
        held.Count.ShouldBe(1);
        held[0].ShouldStartWith("Held: runner 'server2' is draining");
        world.PeerA.Launches.ShouldBeEmpty();
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBe(0);
    }

    private static async Task RefuseRedirectAsync(RollingWorld world, string redirect, string arm)
    {
        var response = await PostDrainAsync(
            world, RollingRunnerSettings.Server2, new DrainBody("bad target", redirect), token: true);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, arm);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().ShouldBe(PhoneHomeProblemTypes.RedirectInvalid, arm);
        await using var db = world.NewDb();
        (await db.SessionRunnerStates.CountAsync(s => s.RunnerId == RollingRunnerSettings.Server2)).ShouldBe(0, arm);
    }

    private static Task<HttpResponseMessage> PostDrainAsync(
        RollingWorld world, string runnerId, DrainBody body, bool token, bool proxied = false) =>
        world.Host.PostOperatorAsync(
            $"/api/session-runners/{runnerId}/drain",
            body,
            token ? OperatorTokenFile.ReadOrCreate(world.Host.OperatorTokenPath) : null,
            proxied);

    private static Task<HttpResponseMessage> PostClearAsync(
        RollingWorld world, string runnerId, bool token, bool proxied = false, string? taskToken = null) =>
        world.Host.PostOperatorAsync(
            $"/api/session-runners/{runnerId}/drain/clear",
            new ClearBody("cleared"),
            token ? OperatorTokenFile.ReadOrCreate(world.Host.OperatorTokenPath) : null,
            proxied,
            taskToken);

    private static async Task<JsonElement> ReadStatusAsync(RollingWorld world, string runnerId)
    {
        var response = await world.Host.Http.GetAsync($"/api/session-runners/{runnerId}/status");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static int? NullableInt(JsonElement body, string name)
    {
        var value = body.GetProperty(name);
        return value.ValueKind == JsonValueKind.Null ? null : value.GetInt32();
    }

    private sealed record DrainBody(string Reason, string? RedirectTo = null, bool RetireWhenIdle = false);

    private sealed record ClearBody(string Reason);

    private sealed record RecordReleaseBody(Guid TaskId, int Generation, string Reason, string? Requester = null);

    private sealed partial class RollingWorld
    {
        public PhoneHomeRunnerSettings Configured { get; private set; } = null!;
        public int PeerBMirrorErrors { get; set; }
        public int PeerARemoveErrors { get; set; }
        public string? PeerARemoveUnpublishedTip { get; set; }

        public async Task SetDefaultsAsync(string? globalRunner, params PutRunnerKindDefault[] kinds)
        {
            await using var db = NewDb();
            var defaults = new RunnerDefaultSettingsService(
                new RunnerDefaultSettingsStore(db), Options.Create(Harness.Delegation), TimeProvider.System, Harness.EventBus, RunnerDirectory);
            await defaults.EnsureInitializedAsync(CancellationToken.None);
            var current = await defaults.GetAsync(CancellationToken.None);
            await defaults.PutAsync(new PutRunnerDefaultsRequest(
                current.Revision, globalRunner, kinds, "drain placement", "Human"), null, CancellationToken.None);
        }

        public async Task<AgentTaskCreatedDto> CreateTaskAsync(
            string goal, string? runnerId = null, RequiredPlatform? platform = null)
        {
            using var scope = Harness.Provider.CreateScope();
            _scopes.Add(scope);
            return await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CreateAsync(
                new CreateAgentTaskRequest(goal, Role: AgentTaskRole.Code, AgentKind: AgentKind.ClaudeCode,
                    Workspace: WorkspaceMode.Worktree, RunnerId: runnerId, RequiredPlatform: platform),
                new AgentTaskService.Caller(null, null, _root),
                CancellationToken.None);
        }

        public async Task<Guid> SeedQueuedAsync(string runnerId, string title, Action<AgentTask>? edit = null)
        {
            var id = Guid.NewGuid();
            var task = new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Title = title,
                Goal = title,
                Kind = AgentTaskKind.Worker,
                Role = AgentTaskRole.Code,
                AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Frontier,
                Workspace = WorkspaceMode.Worktree,
                RepoPath = _root,
                WorkingDirectory = _root,
                WorktreePath = _root,
                WorktreeBranch = DelegateBranchName.Legacy(id),
                RunnerId = runnerId,
                Status = AgentTaskStatus.Queued,
                ReplyTo = AgentTaskReplyTo.None,
                CreatedAt = DateTime.UtcNow,
                ConcurrencyToken = Guid.NewGuid(),
                RunnerSelectionSource = RunnerSelectionSource.GlobalDefault,
            };
            edit?.Invoke(task);
            await using var db = NewDb();
            db.AgentTasks.Add(task);
            db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = id,
                Type = AgentTaskEventType.Created,
                Detail = "seeded",
                At = task.CreatedAt,
            });
            await db.SaveChangesAsync();
            return id;
        }

        public async Task SeedSessionAsync(SessionStatus status, string runnerId)
        {
            var now = DateTime.UtcNow;
            await using var db = NewDb();
            db.AgentSessions.Add(new AgentSession
            {
                Id = Guid.NewGuid(),
                DefinitionName = "claude",
                AgentKind = AgentKind.ClaudeCode,
                Status = status,
                Cwd = _root,
                Cols = 80,
                Rows = 24,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
                RunnerId = runnerId,
                RunnerStoreId = runnerId == RollingRunnerSettings.Server2 ? StoreA : StoreB,
                RunnerCwd = "/work",
            });
            await db.SaveChangesAsync();
        }

        public async Task<IReadOnlyList<string>> EventTextAsync(Guid taskId)
        {
            await using var db = NewDb();
            return await db.AgentTaskEvents.AsNoTracking()
                .Where(e => e.AgentTaskId == taskId)
                .Select(e => e.Detail ?? "")
                .ToListAsync();
        }

        public async Task WaitPrepAsync()
        {
            using var scope = Harness.Provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<RemoteWorkspacePreparer>().WhenIdleAsync();
        }

        public async Task<AgentTaskCreatedDto> CreateSourceLandingAsync()
        {
            var sha = new string('a', 40);
            var fingerprint = new string('b', 64);
            var sourceId = Guid.NewGuid();
            var operationId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            var boardId = Guid.NewGuid();
            var columnId = Guid.NewGuid();
            var sourceCard = Guid.NewGuid();
            var companion = Guid.NewGuid();
            var now = DateTime.UtcNow;
            await using (var db = NewDb())
            {
                db.Projects.Add(new Project
                {
                    Id = projectId, Name = "rolling", LocalRepositoryPath = _root, CreatedAt = now,
                });
                db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "board", CreatedAt = now });
                db.BoardColumns.Add(new BoardColumn
                {
                    Id = columnId, BoardId = boardId, Name = "Ready", StateKey = "ready", CreatedAt = now,
                });
                db.Cards.Add(new Card
                {
                    Id = sourceCard, BoardId = boardId, BoardColumnId = columnId, Identifier = "CARD-1000",
                    Title = "source", CreatedAt = now, UpdatedAt = now,
                });
                db.Cards.Add(new Card
                {
                    Id = companion, BoardId = boardId, BoardColumnId = columnId, Identifier = "CARD-1001",
                    Title = "companion", CreatedAt = now, UpdatedAt = now,
                });
                db.AgentTasks.Add(new AgentTask
                {
                    Id = sourceId,
                    RootTaskId = sourceId,
                    Title = "landed",
                    Goal = "landed",
                    Kind = AgentTaskKind.Worker,
                    Role = AgentTaskRole.Code,
                    AgentKind = AgentKind.ClaudeCode,
                    ModelLevel = AgentModelLevel.Frontier,
                    Workspace = WorkspaceMode.Worktree,
                    WorkingDirectory = _root,
                    RepoPath = Path.GetFullPath(_root),
                    ProjectId = projectId,
                    CardId = sourceCard,
                    Status = AgentTaskStatus.Succeeded,
                    ReplyTo = AgentTaskReplyTo.None,
                    CreatedAt = now,
                    ConcurrencyToken = Guid.NewGuid(),
                });
                db.AgentTaskLandings.Add(new AgentTaskLanding
                {
                    Id = operationId,
                    TaskId = sourceId,
                    SchemaVersion = 1,
                    Active = true,
                    Phase = LandPhase.PublicationConfirmed,
                    Publication = LandPublicationOutcome.Landed,
                    RepositoryPath = Path.GetFullPath(_root),
                    CommonDirectory = Path.GetFullPath(_root),
                    WorktreePath = Path.GetFullPath(_root),
                    GitDirectory = Path.GetFullPath(_root),
                    SourceFullRef = "refs/heads/feat/source",
                    TargetFullRef = "refs/heads/master",
                    DestinationFullRef = "refs/heads/master",
                    OriginalSourceSha = sha,
                    VerifiedSourceSha = sha,
                    TargetBeforeSha = sha,
                    ObservedRemoteTargetSha = sha,
                    RemoteFingerprint = fingerprint,
                    RemoteConfirmedAt = now,
                    VerifiedAt = now,
                    SourcePinned = true,
                    TargetPinned = true,
                    VerificationPassed = true,
                    ConfirmationMethod = "push-endpoint-read-fetch-ancestry",
                    RecoveryRefPrefix = $"refs/antiphon/land/{sourceId:N}/{operationId:N}",
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                await db.SaveChangesAsync();
            }

            using var scope = Harness.Provider.CreateScope();
            _scopes.Add(scope);
            return await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CreateAsync(
                new CreateAgentTaskRequest(
                    "mutate the snapshot",
                    Role: AgentTaskRole.Mutation,
                    AgentKind: AgentKind.ClaudeCode,
                    Workspace: WorkspaceMode.Worktree,
                    RunnerId: RollingRunnerSettings.Server2,
                    Card: companion.ToString("D"),
                    SourceLandingOperationId: operationId),
                new AgentTaskService.Caller(null, null, _root, ProjectId: projectId),
                CancellationToken.None);
        }
    }
}
