using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Tests.Application;

// CARD-0679 D-8. A phone-home drop inside a remote launch's Start-to-ready segment used to fail the
// row at once with a live session left on the runner. The segment now retries for a remote session
// only: re-attach after the runner acknowledged the Launch, re-launch before it, bounded by
// LaunchTransportRetries and LaunchReattachWaitSeconds, with the row Starting throughout.
[Category("Integration")]
public class PhoneHomeLaunchTransportTests
{
    private const int ReattachWaitSeconds = 90;

    [Test]
    [Arguments("kill")]
    [Arguments("list")]
    [Arguments("reload")]
    public async Task C2584_Cancelled_conditional_stop_retains_the_committed_retry_identity(string cut)
    {
        using var stop = new CancellationTokenSource();
        var reload = new CancelOnSessionRead(stop);
        await using var world = await LaunchWorld.CreateAsync(fault: reload);
        await using var db = world.OpenDb();
        await db.AgentSessions.Where(s => s.Id == world.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running));
        var peer = world.PeerA;
        peer.Sessions.Add(new(world.SessionId, 1, world.Generation, "Running", null, "", 0,
            AcceptedStartedAt: world.Generation));
        Guid? committed = null;
        SessionStatus? statusAtRequest = null;
        peer.ReplyAsync = async request =>
        {
            if (request.Operation == PhoneHomeOperation.KillGeneration)
            {
                statusAtRequest = (await world.ReadSessionAsync()).Status;
                committed = await db.AgentIncidents.AsNoTracking().Where(i => i.SessionId == world.SessionId
                    && i.FailureReason == world.Pending).Select(i => (Guid?)i.Id).SingleOrDefaultAsync();
                if (cut == "kill") stop.Cancel();
                return Result(request, new RunnerKillGenerationResult(
                    world.SessionId, true, KillGenerationOutcomes.Killed, world.Generation));
            }
            if (request.Operation == PhoneHomeOperation.List)
            {
                if (cut == "list") stop.Cancel();
                if (cut == "reload") reload.Armed = true;
            }
            return null;
        };
        await Should.ThrowAsync<OperationCanceledException>(() => world.StopAsync(stop.Token));
        statusAtRequest.ShouldBe(SessionStatus.Stopping);
        committed.ShouldNotBeNull("the peer must already have a durable retry obligation at the first RPC");
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(1);
        if (cut != "kill") peer.RequestCount(PhoneHomeOperation.List).ShouldBe(1);
        if (cut == "reload") reload.Fired.ShouldBeTrue();
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Stopping);
        (await world.ReadKillIntentsAsync()).ShouldBe([world.Pending]);
        (await world.ReapAsync()).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(1);

        peer.ReplyAsync = null;
        peer.Reply = request =>
        {
            if (request.Operation != PhoneHomeOperation.KillGeneration) return null;
            var target = request.Payload!.Value.GetProperty("expectedAcceptedStartedAt").GetDateTime();
            if (target != world.Generation) return Refusal(request);
            peer.Sessions[0] = peer.Sessions.Single() with { Status = "Exited" };
            return Result(request, new RunnerKillGenerationResult(world.SessionId, true, KillGenerationOutcomes.Killed, target));
        };
        world.Clock.Advance(TimeSpan.FromMinutes(2));
        (await world.ReapAsync()).ShouldBe(1);
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(2);
        (await world.ReadKillIntentsAsync()).ShouldBe(["reconciled"]);
        (await db.AgentIncidents.AsNoTracking().SingleAsync(i => i.Id == committed)).FailureReason.ShouldBe("reconciled");
    }

    private sealed class CancelOnSessionRead(CancellationTokenSource stop) : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public bool Fired { get; private set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("FROM \"AgentSessions\"", StringComparison.Ordinal))
            {
                Fired = true;
                stop.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Test]
    public async Task C2584_Rejected_remote_stop_insert_rolls_back_stopping_and_sends_nothing()
    {
        await using var world = await LaunchWorld.CreateAsync();
        await using var db = world.OpenDb();
        await db.AgentSessions.Where(s => s.Id == world.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running));
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AgentIncidents" ADD CONSTRAINT reject_stop
            CHECK ("FailureReason" NOT LIKE 'pending:kill-generation:%') NOT VALID
            """);
        world.PeerA.Sessions.Add(new(world.SessionId, 1, world.Generation, "Running", null, "", 0,
            AcceptedStartedAt: world.Generation));
        world.PeerA.Reply = request => request.Operation == PhoneHomeOperation.KillGeneration ? Refusal(request) : null;
        var failure = await Should.ThrowAsync<DbUpdateException>(() => world.StopAsync(default));
        failure.GetBaseException().Message.ShouldContain("reject_stop");
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Running);
        (await world.ReadKillIntentsAsync()).ShouldBeEmpty();
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AgentIncidents" DROP CONSTRAINT reject_stop""");
        (await world.StopAsync(default)).ShouldBeFalse();
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Stopping);
        (await world.ReadKillIntentsAsync()).ShouldBe([world.Pending]);
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(1);
    }

    [Test]
    public async Task C2584_Refused_reattach_before_adapter_binding_still_reaps_the_accepted_generation()
    {
        await using var world = await LaunchWorld.CreateAsync();
        world.PeerA.SilentFor(PhoneHomeOperation.Snapshot);
        var launch = world.Launch();
        await world.WaitForRequestOrEndAsync(world.PeerA, PhoneHomeOperation.Snapshot, launch);
        world.PeerA.Socket.Abort();
        await world.WaitForLossRecordedOrEndAsync(launch);
        await using var next = await world.ReconnectAsync(peer =>
        {
            peer.Sessions.Add(world.PeerA.Sessions.Single());
            peer.Reply = request => request.Operation is PhoneHomeOperation.Get or PhoneHomeOperation.KillGeneration
                ? Refusal(request) : null;
        });
        (await world.AdvanceUntilEndedAsync(launch)).ShouldNotBeNull();
        next.RequestCount(PhoneHomeOperation.Get).ShouldBeGreaterThan(0);
        next.Launches.ShouldBeEmpty();
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Failed);
        (await world.ReadKillIntentsAsync()).ShouldBe([world.Pending]);
        next.Reply = request =>
        {
            if (request.Operation != PhoneHomeOperation.KillGeneration) return null;
            var gen = request.Payload!.Value.GetProperty("expectedAcceptedStartedAt").GetDateTime();
            if (gen != world.Generation) return Refusal(request);
            next.Sessions[0] = next.Sessions.Single() with { Status = "Exited" };
            return Result(request, new RunnerKillGenerationResult(world.SessionId, true, KillGenerationOutcomes.Killed, gen));
        };
        world.Clock.Advance(TimeSpan.FromMinutes(2));
        (await world.ReapAsync()).ShouldBe(1);
        next.Sessions.Single().Status.ShouldBe("Exited");
        (await world.ReadKillIntentsAsync()).ShouldBe(["reconciled"]);
        await world.SettleDeadTaskAsync();
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(false, false)]
    public async Task C2584_Intent_write_failure_cannot_publish_a_terminal_session(bool interrupted, bool beforeInsert)
    {
        var fault = beforeInsert ? new RejectIntentLock() : null;
        await using var world = await LaunchWorld.CreateAsync(launchTransportRetries: 0, fault: fault);
        await using var db = world.OpenDb();
        if (!beforeInsert)
            await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AgentIncidents" ADD CONSTRAINT fail_intent_write
            CHECK ("FailureReason" NOT LIKE 'pending:kill-generation:%') NOT VALID
            """);
        if (interrupted)
        {
            world.PeerA.Sessions.Add(new(world.SessionId, 1, world.Generation, "Running", null, "", 0,
                AcceptedStartedAt: world.Generation));
            world.PeerA.Reply = request => request.Operation is PhoneHomeOperation.Snapshot or PhoneHomeOperation.KillGeneration
                ? Refusal(request) : null;
            await world.RecoverWithFailedEnqueueAsync();
            world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        }
        else
        {
            world.PeerA.SilentFor(PhoneHomeOperation.Snapshot);
            var launch = world.Launch();
            await world.WaitForRequestOrEndAsync(world.PeerA, PhoneHomeOperation.Snapshot, launch);
            world.PeerA.Socket.Abort();
            (await world.AdvanceUntilEndedAsync(launch)).ShouldNotBeNull();
        }
        if (fault is not null) fault.Rejections.ShouldBe(1);
        world.PeerA.Sessions.Single().Status.ShouldBe("Running");
        (await world.ReadKillIntentsAsync()).ShouldBeEmpty();
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Starting);
        (await new WorkspaceSlotReleaseStore(db).SessionHoldsSeatAsync(world.SessionId, default)).ShouldBeTrue();
    }

    [Test]
    public async Task C2584_Repeated_sweeps_respect_the_locked_retry_deadline_after_each_429()
    {
        await using var world = await LaunchWorld.CreateAsync();
        await using var db = world.OpenDb();
        await RunnerSlotService.RecordDeferredKillAsync(new RunnerSlotStore(db), new EfUnitOfWork(db),
            world.RunnerId, world.SessionId, world.Generation, "cleanup", default);
        world.PeerA.Reply = request => request.Operation == PhoneHomeOperation.KillGeneration ? Refusal(request) : null;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            (await world.ReapAsync()).ShouldBe(0);
            world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(attempt);
            (await world.ReapAsync()).ShouldBe(0);
            world.Clock.Advance(TimeSpan.FromSeconds(119));
            (await world.ReapAsync()).ShouldBe(0);
            world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(attempt);
            (await world.ReadKillIntentsAsync()).ShouldBe([world.Pending]);
            world.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        world.PeerA.Reply = request => request.Operation == PhoneHomeOperation.KillGeneration
            ? Result(request, new RunnerKillGenerationResult(world.SessionId, false, KillGenerationOutcomes.Missing)) : null;
        (await world.ReapAsync()).ShouldBe(1);
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(3);
        (await world.ReadKillIntentsAsync()).ShouldBe(["reconciled"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2584_Initial_kill_ack_requires_exit_before_inventory_and_workspace_release(bool listFailed)
    {
        await using var world = await LaunchWorld.CreateAsync(kind: AgentKind.Codex);
        var peer = world.PeerA;
        peer.Reply = request => request.Operation switch
        {
            PhoneHomeOperation.Snapshot => Refusal(request),
            PhoneHomeOperation.KillGeneration => Result(request, new RunnerKillGenerationResult(
                world.SessionId, true, KillGenerationOutcomes.Killed, world.Generation)),
            PhoneHomeOperation.List when listFailed => Refusal(request),
            _ => null,
        };

        (await world.AdvanceUntilEndedAsync(world.Launch())).ShouldNotBeNull();
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(1);
        peer.Sessions.Single().Status.ShouldBe("Running");
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Failed);
        world.Directory.LiveRemoteSessionIds().ShouldContain(world.SessionId);
        listFailed = false;
        await world.RefreshInventoryAsync();
        world.Directory.LiveRemoteSessionIds().ShouldContain(world.SessionId);
        (await world.ReadKillIntentsAsync()).ShouldBe([world.Pending]);
        await using var db = world.OpenDb();
        var slots = new WorkspaceSlotReleaseStore(db);
        (await slots.SessionHoldsSeatAsync(world.SessionId, default)).ShouldBeTrue();

        peer.Sessions[0] = peer.Sessions.Single() with { Status = "Exited", ExitReason = "KilledByRequest" };
        world.Clock.Advance(TimeSpan.FromMinutes(2));
        (await world.ReapAsync()).ShouldBe(1);
        (await world.ReadKillIntentsAsync()).ShouldBe(["reconciled"]);
        world.Directory.LiveRemoteSessionIds().ShouldNotContain(world.SessionId);
        (await slots.SessionHoldsSeatAsync(world.SessionId, default)).ShouldBeFalse();
        await world.SettleDeadTaskAsync();
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == world.TaskId)).Status.ShouldBe(AgentTaskStatus.Failed);
    }

    [Test]
    [Arguments("dispatch")]
    [Arguments("watchdog")]
    [Arguments("turn-end")]
    public async Task C2584_Legacy_running_kill_blocks_automatic_briefs_until_a_safe_generation(string wake)
    {
        // Raw always spills the task into a file. Exercise the complete inline
        // brief, including the guarded write, composer echo and transcript.
        await using var world = await LaunchWorld.CreateAsync(kind: AgentKind.ClaudeCode);
        await using var db = world.OpenDb();
        await db.AgentSessions.Where(s => s.Id == world.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running));
        world.PeerA.Sessions.Add(new(world.SessionId, 1, world.Generation, "Running", null, "", 0,
            AcceptedStartedAt: world.Generation));
        await world.RefreshInventoryAsync();
        await RunnerSlotService.RecordDeferredKillAsync(new RunnerSlotStore(db), new EfUnitOfWork(db),
            world.RunnerId, world.SessionId, world.Generation, "cleanup", default);
        world.ObserveSubmittedPrompts();
        if (wake != "dispatch") await world.MarkBusyAsync();
        await world.DispatchAsync(db);
        var brief = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.ExecutionTaskId == world.TaskId);
        brief.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
        brief.Body.ShouldContain("Do the thing.");
        await world.RecoverWithFailedEnqueueAsync();
        if (wake == "watchdog")
        {
            await db.SessionQueuedMessages.Where(m => m.Id == brief.Id).ExecuteUpdateAsync(u => u
                .SetProperty(m => m.CreatedAt, DateTime.UtcNow.AddMinutes(-5)));
            await world.FlushIdleWatchdogAsync();
        }
        if (wake == "turn-end") await world.WakeAsync();

        world.PeerA.Inputs.ShouldBeEmpty();
        world.PeerA.RequestCount(PhoneHomeOperation.ConditionalInput).ShouldBe(0);
        var pending = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == brief.Id);
        pending.Status.ShouldBe(QueuedMessageStatus.Pending);
        pending.DeliveryAttempts.ShouldBe(0);
        pending.LastDeliveryStartedAt.ShouldBeNull();
        pending.DeliveryVerdict.ShouldBeNull();
        (await world.ReadKillIntentsAsync()).ShouldBe([world.Pending]);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == world.TaskId)).Status.ShouldBe(AgentTaskStatus.Dispatched);

        // Same session and pending brief, different accepted generation. The old
        // obligation is still durable and cannot exclude this recipient.
        var safe = world.Generation.AddMilliseconds(1);
        await db.AgentSessions.Where(s => s.Id == world.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, safe));
        world.PeerA.Sessions[0] = world.PeerA.Sessions.Single() with { StartedAt = safe, AcceptedStartedAt = safe };
        await world.RefreshInventoryAsync();
        if (wake == "watchdog") await world.FlushIdleWatchdogAsync();
        else await world.WakeAsync();
        await AssertDeliveredAsync(world, db, brief.Id, brief.Body);
        world.PeerA.RequestCount(PhoneHomeOperation.Input).ShouldBe(0);
        world.PeerA.RequestCount(PhoneHomeOperation.ConditionalInput).ShouldBe(2);
        foreach (var input in world.PeerA.Inputs)
            input.Payload!.Value.GetProperty("expectedAcceptedStartedAt").GetDateTime().ShouldBe(safe);
        (await world.ReadKillIntentsAsync()).ShouldBe([world.Pending]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2584_Restart_with_a_committed_kill_never_delivers_the_outstanding_brief(bool busy)
    {
        await using var world = await LaunchWorld.CreateAsync();
        await using var db = world.OpenDb();
        var brief = await world.SeedBriefAsync(db, busy);
        // Crash image from the old writer, after the intent committed but before Failed.
        world.PeerA.Sessions.Add(new(world.SessionId, 1, world.Generation, "Running", null, "", 0,
            AcceptedStartedAt: world.Generation));
        await RunnerSlotService.RecordDeferredKillAsync(new RunnerSlotStore(db), new EfUnitOfWork(db),
            world.RunnerId, world.SessionId, world.Generation, "cleanup", default);

        await world.RecoverWithFailedEnqueueAsync();

        world.PeerA.Inputs.ShouldBeEmpty();
        world.PeerA.RequestCount(PhoneHomeOperation.ConditionalInput).ShouldBe(0);
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Starting);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == world.TaskId)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == brief);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(0);
        row.DeliveryVerdict.ShouldBeNull();
        (await world.ReadKillIntentsAsync()).ShouldBe([world.Pending]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2584_Failure_write_rollback_leaves_no_kill_and_the_recovered_brief_has_a_full_prompt(bool busy)
    {
        var wireClock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var world = await LaunchWorld.CreateAsync(wireClock: wireClock);
        await using var db = world.OpenDb();
        var brief = await world.SeedBriefAsync(db, busy);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AgentSessions" ADD CONSTRAINT fail_terminal_write CHECK ("EndedAt" IS NULL) NOT VALID
            """);
        // The runner accepted the mutation but cannot execute it yet. Only the server
        // waiter expires. Reads and input can continue while the command is queued.
        world.PeerA.SilentFor(PhoneHomeOperation.KillGeneration);
        world.PeerA.Reply = request => request.Operation == PhoneHomeOperation.Snapshot ? Refusal(request) : null;
        var launch = world.Launch();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!launch.IsCompleted && DateTime.UtcNow < deadline && world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration) == 0)
            await Task.WhenAny(launch, Task.Delay(20));
        var delayed = world.PeerA.Incoming.SingleOrDefault(f => f.Operation == PhoneHomeOperation.KillGeneration);
        if (delayed is not null)
        {
            delayed.Payload!.Value.GetProperty("expectedAcceptedStartedAt").GetDateTime().ShouldBe(world.Generation);
            world.ExpireKillWaiter(wireClock);
        }
        var failure = await world.AdvanceUntilEndedAsync(launch);
        failure.ShouldNotBeNull();
        failure.GetBaseException().Message.ShouldContain("fail_terminal_write");
        var debtAtRestart = await world.ReadKillIntentsAsync();
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Starting);
        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AgentSessions" DROP CONSTRAINT fail_terminal_write""");
        world.PeerA.Reply = null;

        await world.RecoverWithFailedEnqueueAsync();

        if (delayed is not null)
        {
            world.PeerA.Sessions[0] = world.PeerA.Sessions.Single() with { Status = "Exited" };
            await world.PeerA.EmitAsync(Result(delayed, new RunnerKillGenerationResult(
                world.SessionId, true, KillGenerationOutcomes.Killed, world.Generation)));
        }
        world.PeerA.Sessions.Single().Status.ShouldBe("Running", "a rolled back failure must never arm a late kill");
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        debtAtRestart.ShouldBeEmpty();
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Running);
        if (busy)
        {
            world.PeerA.Inputs.ShouldBeEmpty();
            await world.WakeAsync();
        }
        await AssertDeliveredAsync(world, db, brief);
    }

    [Test]
    public async Task C2584_Eligible_restart_without_a_kill_recovers_the_complete_brief_even_if_enqueue_fails()
    {
        await using var world = await LaunchWorld.CreateAsync();
        await using var db = world.OpenDb();
        var brief = await world.SeedBriefAsync(db, busy: false);
        world.PeerA.Sessions.Add(new(world.SessionId, 1, world.Generation, "Running", null, "", 0,
            AcceptedStartedAt: world.Generation));
        await world.RecoverWithFailedEnqueueAsync();
        await AssertDeliveredAsync(world, db, brief);
    }

    private static async Task AssertDeliveredAsync(LaunchWorld world, AppDbContext db, Guid brief, string? original = null)
    {
        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == brief);
        world.PeerA.Inputs.Count.ShouldBe(2);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        row.DeliveryAttempts.ShouldBe(1);
        var prompt = await db.TranscriptEntries.SingleAsync(e =>
            e.AgentSessionId == world.SessionId && e.Kind == TranscriptKinds.UserPrompt);
        prompt.Text.ShouldBe(row.Body);
        if (original is not null) prompt.Text.ShouldBe(original);
        prompt.Text.ShouldNotBeNull().ShouldContain("Do the thing.");
    }

    private static PhoneHomeFrame Refusal(PhoneHomeFrame request) =>
        new(PhoneHomeFrameKind.Error, request.Epoch, request.RequestId, request.Operation,
            ErrorCode: PhoneHomeProblemTypes.RequestLimit, ErrorDetail: "In-flight request limit reached.", StatusCode: 429);

    // Fail before EF starts tracking an Added incident. An insert fault alone can be
    // accidentally retried by the next SaveChanges on the very same context.
    private sealed class RejectIntentLock : DbCommandInterceptor
    {
        public int Rejections { get; private set; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.Parameters.Cast<DbParameter>().Any(p => p.Value is string value
                && value.StartsWith("runner-slot-release:", StringComparison.Ordinal)))
            {
                Rejections++;
                throw new IOException("intent lock unavailable");
            }
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FailingReconcileJobs : IBackgroundJobClient
    {
        public int Attempts { get; private set; }
        public string Create(Job job, IState state)
        {
            if (job.Type == typeof(RunnerSlotReconcileJob)) Attempts++;
            throw new InvalidOperationException("reconcile unavailable");
        }
        public bool ChangeState(string jobId, IState state, string expectedState) => false;
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2584_Refused_cleanup_survives_another_refusal_and_releases_the_workspace(bool refusedBeforeSend)
    {
        // The exit watch holds the only request on the test connection. The readiness snapshot then
        // hits the real server admission gate, which lets a kill pass (CARD-2786). With normal capacity
        // fail the snapshot separately. Either way the runner answers the first kills with its wire 429.
        await using var world = await LaunchWorld.CreateAsync(kind: AgentKind.Codex,
            limits: refusedBeforeSend ? new PhoneHomeLimits(MaxInFlightRequests: 1) : null);
        var peer = world.PeerA;
        if (refusedBeforeSend)
            peer.SilentFor(PhoneHomeOperation.Get);
        const int initialKills = 1;
        peer.Reply = request =>
        {
            if (request.Operation == PhoneHomeOperation.Snapshot)
                return new PhoneHomeFrame(PhoneHomeFrameKind.Error, request.Epoch, request.RequestId, request.Operation,
                    ErrorCode: "snapshot_failed", ErrorDetail: "Snapshot failed.", StatusCode: 409);
            if (request.Operation == PhoneHomeOperation.WorkspaceSlotRelease)
            {
                var slot = request.Payload!.Value.Deserialize<PhoneHomeWorkspaceSlotReleaseRequest>(PhoneHomeFraming.Json)!;
                return Result(request, new PhoneHomeWorkspaceSlotReleaseResponse(
                    peer.Sessions.Single().Status == "Exited" ? "released" : "deferred", slot.SlotId, slot.Generation));
            }
            if (request.Operation != PhoneHomeOperation.KillGeneration)
                return null;
            if (peer.RequestCount(PhoneHomeOperation.KillGeneration) <= initialKills + 1)
                return new PhoneHomeFrame(PhoneHomeFrameKind.Error, request.Epoch, request.RequestId, request.Operation,
                    ErrorCode: PhoneHomeProblemTypes.RequestLimit, ErrorDetail: "In-flight request limit reached.", StatusCode: 429);

            var payload = request.Payload!.Value;
            var session = peer.Sessions.Single();
            var matches = payload.GetProperty("sessionId").GetGuid() == session.SessionId
                && payload.GetProperty("expectedAcceptedStartedAt").GetDateTime() == session.AcceptedStartedAt;
            if (matches)
                peer.Sessions[0] = session with { Status = "Exited", ExitReason = nameof(AgentExitReason.KilledByRequest) };
            return Result(request, new RunnerKillGenerationResult(session.SessionId, matches,
                matches ? KillGenerationOutcomes.Killed : KillGenerationOutcomes.Mismatch, session.AcceptedStartedAt));
        };

        var failure = await world.AdvanceUntilEndedAsync(world.Launch());
        if (refusedBeforeSend)
            failure.ShouldBeOfType<PhoneHomeTransportException>().Code.ShouldBe(PhoneHomeProblemTypes.RequestLimit);
        else
            failure.ShouldBeOfType<ConflictException>().Code.ShouldBe("snapshot_failed");
        peer.Speak(PhoneHomeOperation.Get);
        peer.Launches.Count.ShouldBe(1);
        peer.RequestCount(PhoneHomeOperation.Snapshot).ShouldBe(refusedBeforeSend ? 0 : 1);
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(initialKills);
        peer.Sessions.ShouldHaveSingleItem().Status.ShouldBe("Running");
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Failed);
        var pending = $"pending:kill-generation:{world.RunnerId}:{world.Generation.Ticks}";
        (await world.ReadKillIntentsAsync()).ShouldBe([pending]);
        await using var db = world.OpenDb();
        await world.FailTaskAsync(db);
        var workspace = new WorkspaceSlotReleaseService(new WorkspaceSlotReleaseStore(db), new EfUnitOfWork(db),
            new RemoteWorkspaceService(world.Directory, new LandingGit(), NullLogger<RemoteWorkspaceService>.Instance),
            world.Clock, NullLogger<WorkspaceSlotReleaseService>.Instance);

        (await world.ReapAsync()).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(initialKills);
        world.Clock.Advance(TimeSpan.FromMinutes(2));
        (await world.ReapAsync()).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(initialKills + 1);
        (await world.ReadKillIntentsAsync()).ShouldBe([pending]);
        (await workspace.ReconcileAsync(default)).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(0);

        (await world.ReapAsync()).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(initialKills + 1);
        world.Clock.Advance(TimeSpan.FromMinutes(2));
        (await world.ReapAsync()).ShouldBe(1);
        (await world.ReadKillIntentsAsync()).ShouldBe(["reconciled"]);
        (await world.ReapAsync()).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(initialKills + 2);
        peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(0);
        var slots = await RunnerSlotService.ListAsync(world.Directory, new RunnerSlotStore(db), world.RunnerId, default);
        slots.Slots.ShouldHaveSingleItem().Status.ShouldBe("Exited");
        slots.Occupied.ShouldBe(0);
        (await workspace.ReconcileAsync(default)).ShouldBe(1);
        peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(1);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == world.TaskId)).RemoteWorktreePath.ShouldBeNull();
    }

    // CARD-2618. The server's own phone-home admission gate refuses a request before its frame
    // is written. Inside the launch's Start-to-ready segment that refusal is retried at 1, 2 and
    // 4 s on the service clock: the Launch is re-sent before its ack, readiness is re-awaited on
    // the same adapter after it. A runner answer (its wire 429 included) is never retried.
    [Test]
    public async Task C2618_Readiness_read_refused_before_send_retries_and_ends_Running()
    {
        await using var world = await LaunchWorld.CreateAsync(limits: new PhoneHomeLimits(MaxInFlightRequests: 2));
        world.HoldExitWatch();
        var held = world.HoldAsync();

        var launch = world.Launch();
        await world.WaitForAdmissionRetriesOrEndAsync(launch, 1);

        launch.IsCompleted.ShouldBeFalse($"the refused readiness read is retried; the launch ended: {launch.Exception?.GetBaseException()}");
        (await world.ReadAdmissionRetryWarningsAsync()).ShouldHaveSingleItem().Detail.ShouldContain("attempt 1");
        world.PeerA.RequestCount(PhoneHomeOperation.Snapshot).ShouldBe(0);
        world.PeerA.Launches.Count.ShouldBe(1);

        await world.ReleaseHeldAsync(held);
        var error = await world.AdvanceUntilEndedAsync(launch);

        var session = await world.ReadSessionAsync();
        error.ShouldBeNull();
        session.Status.ShouldBe(SessionStatus.Running);
        world.PeerA.Launches.Count.ShouldBe(1, "an acknowledged launch only re-awaits readiness");
        world.PeerA.RequestCount(PhoneHomeOperation.Snapshot).ShouldBeGreaterThanOrEqualTo(1);
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        (await world.ReadKillIntentsAsync()).ShouldBeEmpty();
        (await world.ReadAdmissionRetryWarningsAsync()).Count.ShouldBe(1);
    }

    [Test]
    public async Task C2618_Launch_refused_before_send_is_resent_once_admitted()
    {
        await using var world = await LaunchWorld.CreateAsync(limits: new PhoneHomeLimits(MaxInFlightRequests: 2));
        world.HoldExitWatch();
        var held = new[] { world.HoldAsync(), world.HoldAsync() };

        var launch = world.Launch();
        await world.WaitForAdmissionRetriesOrEndAsync(launch, 1);

        launch.IsCompleted.ShouldBeFalse($"the refused Launch is re-sent; the launch ended: {launch.Exception?.GetBaseException()}");
        world.PeerA.Launches.Count.ShouldBe(0);
        (await world.ReadAdmissionRetryWarningsAsync()).ShouldHaveSingleItem().Detail.ShouldContain("attempt 1");

        await world.ReleaseHeldAsync(held);
        var error = await world.AdvanceUntilEndedAsync(launch);

        var session = await world.ReadSessionAsync();
        error.ShouldBeNull();
        session.Status.ShouldBe(SessionStatus.Running);
        world.PeerA.Launches.Count.ShouldBe(1);
        SessionGeneration.Equal(AcceptedStartedAtOf(world.PeerA.Launches[0]), world.Generation)
            .ShouldBeTrue("the re-sent Launch carries the accepted generation fence");
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        (await world.ReadKillIntentsAsync()).ShouldBeEmpty();
        (await world.ReadAdmissionRetryWarningsAsync()).Count.ShouldBe(1);
    }

    [Test]
    public async Task C2618_Retries_are_bounded_on_the_service_clock()
    {
        // The C2584 world: the exit watch holds the only slot, so the gate never frees.
        await using var world = await LaunchWorld.CreateAsync(kind: AgentKind.Codex,
            limits: new PhoneHomeLimits(MaxInFlightRequests: 1));
        world.PeerA.SilentFor(PhoneHomeOperation.Get);

        var launch = world.Launch();
        await world.WaitForAdmissionRetriesOrEndAsync(launch, 1);
        launch.IsCompleted.ShouldBeFalse($"the refused readiness read is retried; the launch ended: {launch.Exception?.GetBaseException()}");

        await world.AdvanceUntilAdmissionRetriesAsync(launch, 2, TimeSpan.FromSeconds(1.5));
        await world.AdvanceUntilAdmissionRetriesAsync(launch, 3, TimeSpan.FromSeconds(2.5));
        var warnings = await world.ReadAdmissionRetryWarningsAsync();
        warnings.Count.ShouldBe(3);
        // Each delay starts after its warning is saved, stamped on the service clock.
        (warnings[1].At - warnings[0].At).ShouldBeInRange(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5));
        (warnings[2].At - warnings[1].At).ShouldBeInRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2.5));

        await world.AdvanceClockToAsync(warnings[2].At + TimeSpan.FromSeconds(3.9));
        launch.IsCompleted.ShouldBeFalse("the third backoff is 4 s");
        (await world.ReadAdmissionRetryWarningsAsync()).Count.ShouldBe(3);

        var error = await world.AdvanceUntilEndedAsync(launch);
        error.ShouldBeOfType<PhoneHomeTransportException>().Code.ShouldBe(PhoneHomeProblemTypes.RequestLimit);
        var details = (await world.ReadAdmissionRetryWarningsAsync()).Select(w => w.Detail).ToList();
        details.Count.ShouldBe(3, "the retries are bounded");
        details[0].ShouldContain("attempt 1");
        details[1].ShouldContain("attempt 2");
        details[2].ShouldContain("attempt 3");
        world.PeerA.RequestCount(PhoneHomeOperation.Snapshot).ShouldBe(0);
        world.PeerA.Launches.Count.ShouldBe(1);
        // CARD-2786: the full gate lets the cleanup's kill pass. The peer answers for another generation, so the intent stays.
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(1);
        (await world.ReadKillIntentsAsync()).ShouldBe([world.Pending]);
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Failed);
    }

    [Test]
    public async Task C2618_Stop_during_backoff_cancels_the_retry_and_launches_nothing()
    {
        await using var world = await LaunchWorld.CreateAsync(limits: new PhoneHomeLimits(MaxInFlightRequests: 2));
        world.HoldExitWatch();
        var held = new[] { world.HoldAsync(), world.HoldAsync() };

        var launch = world.Launch();
        await world.WaitForAdmissionRetriesOrEndAsync(launch, 1);
        launch.IsCompleted.ShouldBeFalse($"the refused Launch is re-sent; the launch ended: {launch.Exception?.GetBaseException()}");

        // The cancel-launch kill passes the gate and finds no session; the stop still marks the row.
        (await world.StopAsync(default)).ShouldBeFalse();
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Stopping);

        await world.ReleaseHeldAsync(held);
        var error = await world.AdvanceUntilEndedAsync(launch);

        error.ShouldBeOfType<ConflictException>().Code.ShouldBe("specialist_start_intent_revoked");
        world.PeerA.Launches.Count.ShouldBe(0, "a stop during the backoff wins over the retry");
        world.PeerA.Sessions.ShouldBeEmpty();
        (await world.ReadAdmissionRetryWarningsAsync()).Count.ShouldBe(1);
        (await world.ReadSessionAsync()).Status.ShouldNotBeOneOf(SessionStatus.Running, SessionStatus.Starting);
    }

    [Test]
    public async Task C2618_Runner_429_on_readiness_is_not_retried()
    {
        await using var world = await LaunchWorld.CreateAsync(kind: AgentKind.Codex);
        world.PeerA.Reply = request => request.Operation == PhoneHomeOperation.Snapshot ? Refusal(request) : null;

        var error = await world.AdvanceUntilEndedAsync(world.Launch());

        error.ShouldBeOfType<ConflictException>().Code.ShouldBe(PhoneHomeProblemTypes.RequestLimit);
        world.PeerA.RequestCount(PhoneHomeOperation.Snapshot).ShouldBe(1, "the runner answered; its 429 is not retried");
        (await world.ReadAdmissionRetryWarningsAsync()).ShouldBeEmpty();
        world.PeerA.Launches.Count.ShouldBe(1);
        (await world.ReadSessionAsync()).Status.ShouldBe(SessionStatus.Failed);
    }

    [Test]
    public async Task C2584_Failed_task_is_orphan_despite_pool_pointer_but_a_successful_warm_seat_is_owned()
    {
        await using var world = await LaunchWorld.CreateAsync();
        await using var db = world.OpenDb();
        await world.FailTaskAsync(db);
        world.PeerA.Sessions.Add(new RunnerSessionDto(world.SessionId, 1, DateTime.UtcNow, "Running", null, "", 0,
            AcceptedStartedAt: world.Generation));
        var store = new RunnerSlotStore(db);
        var failed = (await RunnerSlotService.ListAsync(world.Directory, store, world.RunnerId, default)).Slots.Single();
        failed.OccupiesCapacity.ShouldBeTrue();
        failed.OpenTaskId.ShouldBeNull();
        failed.Orphan.ShouldBeTrue();

        await db.AgentTasks.Where(t => t.Id == world.TaskId).ExecuteUpdateAsync(
            u => u.SetProperty(t => t.Status, AgentTaskStatus.Succeeded));
        await db.AgentSessions.Where(s => s.Id == world.SessionId).ExecuteUpdateAsync(
            u => u.SetProperty(s => s.Status, SessionStatus.Running));
        (await RunnerSlotService.ListAsync(world.Directory, store, world.RunnerId, default)).Slots.Single().Orphan.ShouldBeFalse();
    }

    [Test]
    public async Task C2584_Deferred_kill_ack_while_still_running_keeps_the_intent_and_workspace_held()
    {
        await using var world = await LaunchWorld.CreateAsync();
        await using var db = world.OpenDb();
        await world.FailTaskAsync(db);
        world.PeerA.Sessions.Add(new RunnerSessionDto(world.SessionId, 1, DateTime.UtcNow, "Running", null, "", 0,
            AcceptedStartedAt: world.Generation));
        await RunnerSlotService.RecordDeferredKillAsync(new RunnerSlotStore(db), new EfUnitOfWork(db),
            world.RunnerId, world.SessionId, world.Generation, "cleanup", default);
        // The runner can return Killed after the exit wait expired. Its inventory still says Running.
        world.PeerA.Reply = request => request.Operation == PhoneHomeOperation.KillGeneration
            ? Result(request, new RunnerKillGenerationResult(world.SessionId, true, KillGenerationOutcomes.Killed, world.Generation))
            : null;
        (await world.ReapAsync()).ShouldBe(0);
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(1);
        (await world.ReadKillIntentsAsync()).ShouldBe([$"pending:kill-generation:{world.RunnerId}:{world.Generation.Ticks}"]);
        (await new WorkspaceSlotReleaseStore(db).SessionHoldsSeatAsync(world.SessionId, default)).ShouldBeTrue();
    }

    private static PhoneHomeFrame Result(PhoneHomeFrame request, object payload) =>
        new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));

    [Test]
    public async Task Loss_after_the_launch_ack_reattaches_and_ends_Running()
    {
        await using var world = await LaunchWorld.CreateAsync();
        // The Launch is acknowledged; the first ready read is never answered and the socket drops
        // under it.
        world.PeerA.SilentFor(PhoneHomeOperation.Snapshot);

        var launch = world.Launch();
        await world.WaitForRequestOrEndAsync(world.PeerA, PhoneHomeOperation.Snapshot, launch);
        world.PeerA.Socket.Abort();

        await using var peerB = await world.ReconnectAsync(peer => peer.Sessions.Add(new RunnerSessionDto(
            world.SessionId, 1, DateTime.UtcNow, "Running", null, "", 0, AcceptedStartedAt: world.Generation)));
        var error = await world.AdvanceUntilEndedAsync(launch);

        var session = await world.ReadSessionAsync();
        session.Status.ShouldBe(SessionStatus.Running,
            $"a post-ack loss re-attaches to the runner's session; the launch failed with: {session.FailureReason} {error}");
        error.ShouldBeNull();
        peerB.RequestCount(PhoneHomeOperation.Get).ShouldBeGreaterThanOrEqualTo(1, "the re-attach reads the runner's session");
        world.PeerA.Launches.Count.ShouldBe(1);
        peerB.Launches.Count.ShouldBe(0, "an acknowledged launch is never launched again");
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        peerB.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        var warnings = await world.ReadTaskWarningsAsync();
        warnings.Count.ShouldBe(1);
        warnings[0].ShouldContain("post-ack");
        warnings[0].ShouldContain("attempt 1");
        (await world.ReadKillIntentsAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Loss_before_the_ack_requeues_the_launch_within_the_bound()
    {
        await using var world = await LaunchWorld.CreateAsync();
        // The Launch frame is written and never answered; the socket drops before the ack.
        world.PeerA.SilentFor(PhoneHomeOperation.Launch);

        var launch = world.Launch();
        await world.WaitForRequestOrEndAsync(world.PeerA, PhoneHomeOperation.Launch, launch);
        world.PeerA.Socket.Abort();

        await using var peerB = await world.ReconnectAsync();
        var error = await world.AdvanceUntilEndedAsync(launch);

        var session = await world.ReadSessionAsync();
        session.Status.ShouldBe(SessionStatus.Running,
            $"a pre-ack loss re-sends the Launch; the launch failed with: {session.FailureReason} {error}");
        error.ShouldBeNull();
        world.PeerA.Launches.Count.ShouldBe(1);
        peerB.Launches.Count.ShouldBe(1, "the lost Launch is sent once to the replacement connection");
        AcceptedStartedAtOf(peerB.Launches[0]).ShouldBe(AcceptedStartedAtOf(world.PeerA.Launches[0]),
            "the retried Launch carries the same generation fence");
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        peerB.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        var warnings = await world.ReadTaskWarningsAsync();
        warnings.Count.ShouldBe(1);
        warnings[0].ShouldContain("pre-ack");
    }

    [Test]
    public async Task Exhausted_retries_fail_with_a_transport_reason_and_a_deferred_kill()
    {
        await using var world = await LaunchWorld.CreateAsync(launchTransportRetries: 1);
        world.PeerA.SilentFor(PhoneHomeOperation.Snapshot);

        var launch = world.Launch();
        await world.WaitForRequestOrEndAsync(world.PeerA, PhoneHomeOperation.Snapshot, launch);
        world.PeerA.Socket.Abort();

        // No reconnect. Before the wait can have run out the row must still read Starting, so the
        // dead-session reconciler has nothing to act on while the launch waits for the runner.
        await world.WaitForLossRecordedOrEndAsync(launch);
        var statuses = new List<SessionStatus>();
        var steps = ReattachWaitSeconds * 2 - 1;
        for (var step = 0; step < steps && !launch.IsCompleted; step++)
        {
            world.Clock.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(2);
            statuses.Add((await world.ReadSessionAsync()).Status);
        }

        var endedBeforeTheWaitRanOut = launch.IsCompleted;
        var error = await world.AdvanceUntilEndedAsync(launch);

        var session = await world.ReadSessionAsync();
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldNotBeNull();
        session.FailureReason.ShouldContain(world.RunnerId);
        session.FailureReason.ShouldContain("post-ack");
        session.FailureReason.ShouldContain("1 retry");
        session.FailureReason.ShouldContain($"within {ReattachWaitSeconds} s");
        session.FailureReason.ShouldNotContain("A task was canceled.");
        session.RestartFailureKind.ShouldBe(RestartFailureKind.Infrastructure);
        error.ShouldNotBeNull();
        endedBeforeTheWaitRanOut.ShouldBeFalse("the launch waits for the runner before it fails");
        statuses.Count.ShouldBe(steps);
        statuses.ShouldAllBe(s => s == SessionStatus.Starting);
        var intents = await world.ReadKillIntentsAsync();
        intents.Count.ShouldBe(1, "the runner holds the acknowledged session, so its kill is deferred");
        intents[0].ShouldBe($"pending:kill-generation:{world.RunnerId}:{world.Generation.Ticks}");
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
    }

    [Test]
    public async Task Local_runner_launch_failures_are_unchanged()
    {
        var local = new TransportLosingLocalClient();
        await using var world = await LaunchWorld.CreateAsync(localClient: local, remote: false);

        var launch = world.Launch();
        // The fake clock is never advanced: a local launch must not wait for any runner.
        Exception? error = null;
        try
        {
            await launch.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            error = ex;
        }

        error.ShouldBeOfType<PhoneHomeTransportException>().Message.ShouldBe(TransportLosingLocalClient.Message);
        local.Starts.ShouldBe(1, "a local launch is never retried");
        var session = await world.ReadSessionAsync();
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldBe(TransportLosingLocalClient.Message);
        (await world.ReadTaskWarningsAsync()).ShouldBeEmpty();
        // CARD-2857: nothing confirmed that the process ended, so its stop stays recorded for the retry job.
        (await world.ReadKillIntentsAsync()).ShouldBe(
            [$"pending:kill-generation:{PhoneHomeProtocol.LocalRunnerId}:{world.Generation.Ticks}"]);
    }

    // --- CARD-0679 R5 repair (review 137c1631). ---

    [Test]
    public async Task Pre_ack_resend_answered_already_exited_ends_the_launch_without_a_second_start()
    {
        await using var world = await LaunchWorld.CreateAsync();
        world.PeerA.SilentFor(PhoneHomeOperation.Launch);

        var launch = world.Launch();
        await world.WaitForRequestOrEndAsync(world.PeerA, PhoneHomeOperation.Launch, launch);
        world.PeerA.Socket.Abort();

        // The first Launch did land: its process ran and exited before the re-send arrived, so the
        // runner answers the re-send with that exited session instead of starting it again.
        await using var peerB = await world.ReconnectAsync(peer => peer.Reply = frame => AlreadyExited(frame, exitCode: 3));
        var error = await world.AdvanceUntilEndedAsync(launch);

        var session = await world.ReadSessionAsync();
        session.Status.ShouldBe(SessionStatus.Failed);
        error.ShouldNotBeNull();
        session.ExitCode.ShouldBe(3, $"the launch ran and ended; it failed with: {session.FailureReason}");
        session.FailureReason.ShouldNotBeNull();
        session.FailureReason.ShouldContain(world.RunnerId);
        session.FailureReason.ShouldContain("exit code 3");
        session.FailureReason.ShouldContain(nameof(AgentExitReason.ProcessExited));
        // R5 repair 2 (review 18f52a40): a process that ran and exited is a process failure, charged as one.
        session.RestartFailureKind.ShouldBe(RestartFailureKind.LaunchOrProcessFailure, "a process that ran and exited before ready is a launch or process failure");
        session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
        peerB.Launches.Count.ShouldBe(1, "the lost Launch is re-sent once and never again");
        AcceptedStartedAtOf(peerB.Launches[0]).ShouldBe(AcceptedStartedAtOf(world.PeerA.Launches[0]));
        peerB.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0, "an exited session has nothing to kill");
        peerB.RequestCount(PhoneHomeOperation.Snapshot).ShouldBe(0, "an exited session is never waited on for readiness");
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        (await world.ReadKillIntentsAsync()).ShouldBeEmpty();
        var warnings = await world.ReadTaskWarningsAsync();
        warnings.Count.ShouldBe(1);
        warnings[0].ShouldContain("pre-ack");
    }

    [Test]
    public async Task Zero_retries_after_an_in_flight_pre_ack_loss_fail_at_once_with_a_deferred_kill()
    {
        await using var world = await LaunchWorld.CreateAsync(launchTransportRetries: 0);
        world.PeerA.SilentFor(PhoneHomeOperation.Launch);

        var launch = world.Launch();
        await world.WaitForRequestOrEndAsync(world.PeerA, PhoneHomeOperation.Launch, launch);
        // The Launch frame reached the runner, so the runner may hold the session.
        world.PeerA.Socket.Abort();

        // The fake clock is never advanced: with no retry left the launch must not wait for the runner.
        Exception? error = null;
        try
        {
            await launch.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            error = ex;
        }

        error.ShouldNotBeNull();
        var session = await world.ReadSessionAsync();
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldNotBeNull();
        session.FailureReason.ShouldContain(world.RunnerId);
        session.FailureReason.ShouldContain("pre-ack");
        session.FailureReason.ShouldContain("attempt 1");
        session.FailureReason.ShouldContain("0 retries allowed");
        session.FailureReason.ShouldContain("no retry was left");
        session.RestartFailureKind.ShouldBe(RestartFailureKind.Infrastructure);
        var intents = await world.ReadKillIntentsAsync();
        intents.Count.ShouldBe(1, "an in-flight Launch may have landed, so its kill is deferred");
        intents[0].ShouldBe($"pending:kill-generation:{world.RunnerId}:{world.Generation.Ticks}");
        world.PeerA.Launches.Count.ShouldBe(1);
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        var warnings = await world.ReadTaskWarningsAsync();
        warnings.Count.ShouldBe(1);
        warnings[0].ShouldContain("pre-ack");
    }

    [Test]
    public async Task Second_loss_during_reattach_is_read_through_its_wrapper_and_exhausts_the_retries()
    {
        await using var world = await LaunchWorld.CreateAsync(launchTransportRetries: 1);
        world.PeerA.SilentFor(PhoneHomeOperation.Snapshot);

        var launch = world.Launch();
        await world.WaitForRequestOrEndAsync(world.PeerA, PhoneHomeOperation.Snapshot, launch);
        world.PeerA.Socket.Abort();
        // The loop is waiting for the runner. The first adapter's exit watcher polls Get every
        // 250 ms until one fails; give it that failure before B exists, so the only Get B ever sees
        // is the re-attach's.
        await world.WaitForLossRecordedOrEndAsync(launch);
        await Task.Delay(600);

        // The replacement connection drops under the re-attach's Get, which the attach wraps.
        await using var peerB = await world.ReconnectAsync(peer => peer.SilentFor(PhoneHomeOperation.Get));
        await world.AdvanceUntilRequestOrEndAsync(peerB, PhoneHomeOperation.Get, launch);
        peerB.Socket.Abort();
        var error = await world.AdvanceUntilEndedAsync(launch);

        var session = await world.ReadSessionAsync();
        session.Status.ShouldBe(SessionStatus.Failed);
        error.ShouldNotBeNull();
        session.FailureReason.ShouldNotBeNull();
        session.FailureReason.ShouldContain(world.RunnerId);
        session.FailureReason.ShouldContain("post-ack");
        session.FailureReason.ShouldContain("attempt 2");
        session.FailureReason.ShouldContain("1 retry allowed");
        session.FailureReason.ShouldContain("no retry was left");
        session.FailureReason.ShouldNotContain("Cannot attach",
            customMessage: "the reason names the transport loss, not the attach wrapper that says the runner does not know the session");
        session.RestartFailureKind.ShouldBe(RestartFailureKind.Infrastructure);
        var warnings = await world.ReadTaskWarningsAsync();
        warnings.Count.ShouldBe(2);
        warnings[0].ShouldContain("post-ack");
        warnings[0].ShouldContain("attempt 1");
        warnings[1].ShouldContain("post-ack");
        warnings[1].ShouldContain("attempt 2");
        var intents = await world.ReadKillIntentsAsync();
        intents.Count.ShouldBe(1, "the runner holds the acknowledged session, so its kill is deferred");
        intents[0].ShouldBe($"pending:kill-generation:{world.RunnerId}:{world.Generation.Ticks}");
        world.PeerA.Launches.Count.ShouldBe(1);
        peerB.Launches.Count.ShouldBe(0, "an acknowledged launch is never launched again");
        world.PeerA.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        peerB.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
    }

    /// <summary>
    /// What the runner answers a re-sent Launch whose generation already ran and exited: a typed 409
    /// carrying the exited session. The wire code is pinned as a literal.
    /// </summary>
    private static PhoneHomeFrame? AlreadyExited(PhoneHomeFrame request, int exitCode)
    {
        if (request.Operation != PhoneHomeOperation.Launch)
            return null;
        var launch = request.Payload!.Value.Deserialize<RunnerLaunchRequest>(PhoneHomeFraming.Json)!;
        var exited = new RunnerSessionDto(launch.SessionId, 1, DateTime.UtcNow, "Exited", exitCode,
            nameof(AgentExitReason.ProcessExited), 0, AcceptedStartedAt: launch.AcceptedStartedAt);
        return new PhoneHomeFrame(
            PhoneHomeFrameKind.Error, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(exited, PhoneHomeFraming.Json),
            ErrorCode: "phone_home_session_already_exited",
            ErrorDetail: $"Session '{launch.SessionId}' already ran under this generation and exited.",
            StatusCode: 409);
    }

    private static DateTime AcceptedStartedAtOf(PhoneHomeFrame launch) =>
        launch.Payload!.Value.Deserialize<RunnerLaunchRequest>(PhoneHomeFraming.Json)!.AcceptedStartedAt!.Value.ToUniversalTime();

    private sealed class LaunchWorld : IAsyncDisposable
    {
        private static readonly RunnerCapabilitiesDto InlineCapabilities = new(
            "UnixPty", "unix", "test", false, Features: [ProviderDialogObservation.Capability]);
        private IsolatedTestSchema _schema = null!;
        private PhoneHomeTestHost _host = null!;
        private BridgeQueueHarness _harness = null!;
        private IServiceScope? _scope;

        public PhoneHomeScriptedPeer PeerA { get; private set; } = null!;
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        public Guid SessionId { get; } = Guid.NewGuid();
        public Guid TaskId { get; } = Guid.NewGuid();
        public DateTime Generation { get; private set; }
        public string RunnerId => _host.AllowedRunnerId;
        public ISessionRunnerDirectory Directory => _host.Directory;
        private AgentKind Kind { get; init; }

        public static async Task<LaunchWorld> CreateAsync(
            int? launchTransportRetries = null, ISessionRunnerClient? localClient = null, bool remote = true,
            AgentKind kind = AgentKind.Raw, PhoneHomeLimits? limits = null, DbCommandInterceptor? fault = null,
            TimeProvider? wireClock = null)
        {
            var world = new LaunchWorld { Kind = kind };
            world._schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            // Each case owns an independent connection epoch, admission limit and isolated database.
            using (TestTrace.Span("launch transport host start"))
                world._host = await PhoneHomeTestHost.StartAsync(clock: wireClock, connectionString: world._schema.ConnectionString, limits: limits);
            world.PeerA = await world._host.ConnectPeerAsync(
                capabilities: kind == AgentKind.ClaudeCode ? InlineCapabilities : null);
            world._host.Directory.MarkRecovered(await world._host.WaitLiveAsync());
            var phoneHome = PhoneHomeSettings(world._host, launchTransportRetries);
            var host = world._host;
            world._harness = await BridgeQueueHarness.CreateAsync(new BridgeQueueHarness.HarnessOptions
            {
                AlwaysOn = false,
                ConnectionString = world._schema.ConnectionString,
                ConfigureDbContext = options => { if (fault is not null) options.AddInterceptors(fault); },
                ConfigureServices = s =>
                {
                    if (remote)
                        s.AddSingleton<ISessionRunnerClient>(new RoutingSessionRunnerClient(host.Directory));
                    s.AddPhase9DispatcherStore();
                    s.AddSingleton<DelegationWorkspaceResolver>();
                    s.AddDelegationWorktreeGraph(new GitSettings { WorktreeBasePath = Path.GetTempPath() });
                    s.AddScoped<IDelegateSessionStopper>(sp => sp.GetRequiredService<AgentSessionService>());
                    s.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
                    s.AddScoped<AgentTaskService>();
                    s.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
                    s.AddScoped(sp => ActivatorUtilities.CreateInstance<AgentSessionService>(sp, world.Clock));
                    s.AddSingleton<IAgentProtocolAdapterFactory>(sp => new AgentProtocolAdapterFactory(
                        Options.Create(new AgentRegistrySettings()),
                        localClient ?? sp.GetRequiredService<ISessionRunnerClient>(),
                        directory: host.Directory));
                    s.AddSingleton<ISessionRunnerDirectory>(host.Directory);
                    // Resolve the same runner-reported write envelope at dispatch
                    // and queue flush, including after an interrupted launch.
                    s.AddSingleton<PtyDeliveryProfile>();
                    s.AddSingleton<SessionDeliveryProfile>();
                    s.AddSingleton<IOptions<PhoneHomeRunnerSettings>>(Options.Create(phoneHome));
                    s.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings
                    {
                        KillGraceMs = 100,
                        SessionLogPath = Path.Combine(Path.GetTempPath(), $"antiphon-launch-transport-{Guid.NewGuid():N}"),
                    }));
                },
            });
            await world.SeedAsync(remote);
            return world;
        }

        /// <summary>
        /// Bound from configuration so the red tests compile before the settings exist: an unknown
        /// key is ignored by the binder, which is exactly today's behaviour.
        /// </summary>
        private static PhoneHomeRunnerSettings PhoneHomeSettings(PhoneHomeTestHost host, int? launchTransportRetries)
        {
            var values = new Dictionary<string, string?>
            {
                ["Enabled"] = "true",
                ["AllowedRunnerId"] = host.AllowedRunnerId,
                ["SharedSecret"] = host.Secret,
                ["LaunchReattachWaitSeconds"] = ReattachWaitSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            if (launchTransportRetries is { } retries)
                values["LaunchTransportRetries"] = retries.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var settings = new PhoneHomeRunnerSettings();
            new ConfigurationBuilder().AddInMemoryCollection(values).Build().Bind(settings);
            return settings;
        }

        private async Task SeedAsync(bool remote)
        {
            var now = DateTime.UtcNow;
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));
            db.AgentSessions.Add(new AgentSession
            {
                Id = SessionId,
                DefinitionName = "fake",
                AgentKind = Kind,
                SessionBackend = SessionBackend.PtyHost,
                Status = SessionStatus.Starting,
                Cwd = _harness.TempRoot,
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
                RunnerId = remote ? _host.AllowedRunnerId : null,
                RunnerStoreId = remote ? _host.StoreId : null,
                RunnerCwd = remote ? "/work" : null,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = TaskId,
                RootTaskId = TaskId,
                Title = "launch transport loss",
                Goal = "Do the thing.",
                Role = AgentTaskRole.Code,
                AgentKind = Kind,
                ModelLevel = AgentModelLevel.Frontier,
                Workspace = WorkspaceMode.Shared,
                WorkingDirectory = _harness.TempRoot,
                AgentSessionId = SessionId,
                AgentId = _harness.AgentId,
                Status = AgentTaskStatus.Dispatched,
                CreatedAt = now,
                DispatchedAt = now,
            });
            await db.SaveChangesAsync();
            await db.Agents.Where(a => a.Id == _harness.AgentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.Status, AgentStatus.Running)
                .SetProperty(a => a.PersistentSessionId, SessionId.ToString("D")));
            var startedAt = (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == SessionId)).StartedAt;
            Generation = new DateTime(startedAt.Ticks - startedAt.Ticks % 10, DateTimeKind.Utc);
        }

        public string Pending => $"pending:kill-generation:{RunnerId}:{Generation.Ticks}";

        public void ExpireKillWaiter(FakeTimeProvider clock)
        {
            var live = _host.Directory.SnapshotLive()!;
            var timeout = PhoneHomeLiveConnection.RequestTimeoutFor(PhoneHomeOperation.KillGeneration);
            live.NoteHeartbeat(clock.GetUtcNow() + timeout);
            clock.Advance(timeout);
        }

        public async Task WakeAsync()
        {
            await _harness.MarkIdleAsync(SessionId);
            await _harness.Queue.OnTurnEndAsync(SessionId, default);
        }

        public Task MarkBusyAsync() => _harness.MarkWorkingAsync(SessionId);

        public async Task FlushIdleWatchdogAsync()
        {
            await _harness.MarkIdleAsync(SessionId);
            await _harness.Queue.FlushStrandedQueuesAsync(default);
        }

        public async Task DispatchAsync(AppDbContext db)
        {
            using var scope = _harness.Provider.CreateScope();
            var dispatcher = ActivatorUtilities.CreateInstance<AgentTaskDispatcher>(
                scope.ServiceProvider, Clock, Directory.Resolve(RunnerId), new DeadSessionFirstSeenState());
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == TaskId);
            await dispatcher.EnsureLaunchBriefAsync(task, SessionId, Generation, default);
        }

        public async Task<Guid> SeedBriefAsync(AppDbContext db, bool busy)
        {
            var body = DelegationReportFormatter.TaskMarker(TaskId) + "\n\nDo the thing.";
            var id = await _harness.SeedPendingMessageAsync(body, SessionId,
                createdAtUtc: DateTime.UtcNow, origin: QueuedMessageOrigin.Delegation);
            await db.SessionQueuedMessages.Where(m => m.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(m => m.ExecutionTaskId, TaskId).SetProperty(m => m.SourceTaskId, TaskId));
            if (busy) await _harness.MarkWorkingAsync(SessionId);
            ObserveSubmittedPrompts();
            return id;
        }

        public void ObserveSubmittedPrompts()
        {
            // Derive the transcript from actual wire bytes, including the final Enter.
            var input = new System.Text.StringBuilder();
            var epoch = Guid.NewGuid();
            PeerA.ReplyAsync = async frame =>
            {
                if (Kind == AgentKind.ClaudeCode)
                {
                    if (frame.Operation == PhoneHomeOperation.Capabilities) return Result(frame, InlineCapabilities);
                    var session = PeerA.Sessions.Single();
                    if (frame.Operation == PhoneHomeOperation.Snapshot)
                    {
                        var screen = input.ToString();
                        var dialog = new ProviderDialogObservation(SessionId, epoch, session.AcceptedStartedAt,
                            session.LastSequence, PeerA.Inputs.Count, ProviderDialogState.Clear,
                            InputHistoryKnown: true, ScreenState: ProviderDialogState.Clear);
                        return Result(frame, new RunnerSnapshotDto(SessionId, screen, screen, session.LastSequence,
                            session.StartedAt, session.AcceptedStartedAt, dialog));
                    }
                    if (frame.Operation != PhoneHomeOperation.ConditionalInput) return null;
                    PeerA.Inputs.Add(frame);
                    PeerA.Sessions[0] = session with { LastSequence = session.LastSequence + 1 };
                }
                else if (frame.Operation != PhoneHomeOperation.Input) return null;
                input.Append(frame.Payload!.Value.GetProperty("input").GetString());
                if (input.ToString().EndsWith('\r'))
                {
                    var submitted = input.ToString().TrimEnd('\r').Replace("\u001b[200~", "").Replace("\u001b[201~", "");
                    await _harness.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, submitted, sessionId: SessionId,
                        timestamp: DateTime.UtcNow);
                    input.Clear();
                }
                return null;
            };
        }

        public async Task RecoverWithFailedEnqueueAsync()
        {
            var jobs = new FailingReconcileJobs();
            using var stop = new CancellationTokenSource();
            using var pump = new PhoneHomeRecoveryPump(_host.Directory, Options.Create(PhoneHomeSettings(_host, null)),
                _harness.Provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<PhoneHomeRecoveryPump>.Instance, jobs);
            try
            {
                (await pump.RunCycleAsync(stop.Token)).ShouldBeTrue();
                jobs.Attempts.ShouldBe(1);
                await using var db = OpenDb();
                var queue = _harness.Provider.GetRequiredService<AgentSessionLaunchQueue>();
                var scan = SessionReconciliationFixture.BuildService(db, _host.Local, new MockEventBus(),
                    ownership: queue, directory: _host.Directory);
                await scan.ScanAsync(stop.Token);
                await queue.WaitForIdleAsync(LoadTimeoutBounds.RestartScanIdleWait, stop.Token);
                queue.Owns(SessionId).ShouldBeFalse();
            }
            finally
            {
                stop.Cancel();
                await pump.EndPumpForTest().WaitAsync(LoadTimeoutBounds.PhoneHomeSignalWait);
            }
        }

        public async Task RefreshInventoryAsync()
        {
            var live = _host.Directory.SnapshotLive()!;
            var stamp = live.BeginInventoryRead();
            var listed = await Directory.Resolve(RunnerId).ListAsync(default);
            live.ReplaceKnownLiveSessions(listed.Where(s => s.Status == "Running")
                .Select(s => (s.SessionId, s.AcceptedStartedAt)), stamp);
        }

        public async Task SettleDeadTaskAsync()
        {
            using var scope = _harness.Provider.CreateScope();
            var dispatcher = ActivatorUtilities.CreateInstance<AgentTaskDispatcher>(
                scope.ServiceProvider, Clock, Directory.Resolve(RunnerId), new DeadSessionFirstSeenState());
            (await dispatcher.FailDeadSessionTasksAsync(default)).ShouldBe(0);
            Clock.Advance(TimeSpan.FromMinutes(5));
            (await dispatcher.FailDeadSessionTasksAsync(default)).ShouldBe(1);
        }

        public async Task<bool> StopAsync(CancellationToken ct)
        {
            using var scope = _harness.Provider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<AgentSessionService>()
                .KillGenerationAsync(SessionId, Generation, SessionTerminationSource.SystemRequest, ct);
        }

        public Task Launch()
        {
            _scope = _harness.Provider.CreateScope();
            return _scope.ServiceProvider.GetRequiredService<AgentSessionService>().LaunchInteractiveAsync(
                SessionId, _harness.AgentId,
                new AgentLaunchSpec("fake", Kind, "fake", [], new Dictionary<string, string>(), _harness.TempRoot, 120, 30),
                remoteControlName: null, resume: false, notes: null, CancellationToken.None);
        }

        public AppDbContext OpenDb() => new(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));

        public async Task FailTaskAsync(AppDbContext db)
        {
            await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteUpdateAsync(
                u => u.SetProperty(s => s.Status, SessionStatus.Failed));
            await db.AgentTasks.Where(t => t.Id == TaskId).ExecuteUpdateAsync(u => u
                .SetProperty(t => t.Status, AgentTaskStatus.Failed).SetProperty(t => t.RunnerId, RunnerId)
                .SetProperty(t => t.RemoteWorkspaceSlotId, "ws-01").SetProperty(t => t.RemoteWorkspaceSlotGeneration, 1)
                .SetProperty(t => t.RemoteWorktreePath, "/work/worktrees/ws-01"));
            await db.Agents.Where(a => a.Id == _harness.AgentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.Status, AgentStatus.Idle).SetProperty(a => a.PoolIdleSince, DateTime.UtcNow));
        }

        public async Task<int> ReapAsync()
        {
            await using var db = OpenDb();
            return await new RunnerSlotReconcileJob(Directory, new RunnerSlotStore(db), new EfUnitOfWork(db),
                NullLogger<RunnerSlotReconcileJob>.Instance, clock: Clock).ExecuteAsync(default);
        }

        public async Task WaitForRequestOrEndAsync(PhoneHomeScriptedPeer peer, PhoneHomeOperation operation, Task launch)
        {
            var seen = peer.WaitForAsync(operation, TimeSpan.FromSeconds(10));
            if (await Task.WhenAny(seen, launch) == launch)
                throw new InvalidOperationException(
                    $"The launch ended before its {operation} request: {launch.Exception?.GetBaseException()}");
            await seen;
        }

        /// <summary>The launch recorded its transport loss (task event) or has already ended.</summary>
        public async Task WaitForLossRecordedOrEndAsync(Task launch)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!launch.IsCompleted && (await ReadTaskWarningsAsync()).Count == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(20);
        }

        public async Task<PhoneHomeScriptedPeer> ReconnectAsync(Action<PhoneHomeScriptedPeer>? script = null)
        {
            var liveA = _host.Directory.SnapshotLive();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (liveA is { SocketOpen: true } && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            var peer = await _host.ConnectPeerAsync();
            script?.Invoke(peer);
            deadline = DateTime.UtcNow.AddSeconds(30);
            while (ReferenceEquals(_host.Directory.SnapshotLive(), liveA) && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            var liveB = _host.Directory.SnapshotLive();
            liveB.ShouldNotBeNull();
            liveB.ShouldNotBeSameAs(liveA);
            peer.Epoch = liveB.Epoch;
            _host.Directory.MarkRecovered(liveB);
            return peer;
        }

        /// <summary>Moves the service's clock in eligibility-poll steps until <paramref name="peer"/> sees <paramref name="operation"/>.</summary>
        public async Task AdvanceUntilRequestOrEndAsync(PhoneHomeScriptedPeer peer, PhoneHomeOperation operation, Task launch)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (peer.RequestCount(operation) == 0 && !launch.IsCompleted && DateTime.UtcNow < deadline)
            {
                Clock.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(20);
            }

            if (peer.RequestCount(operation) == 0)
                throw new InvalidOperationException(
                    $"The launch ended before its {operation} request: {launch.Exception?.GetBaseException()}");
        }

        /// <summary>
        /// Moves the service's clock in eligibility-poll steps until the launch ends; returns the
        /// launch's exception, if any. The real-time bound is the only wall-clock wait.
        /// </summary>
        public async Task<Exception?> AdvanceUntilEndedAsync(Task launch)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!launch.IsCompleted && DateTime.UtcNow < deadline)
            {
                Clock.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(20);
            }

            launch.IsCompleted.ShouldBeTrue("the launch ended within the real-time bound");
            try
            {
                await launch;
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        // CARD-2618 fixture: requests that hold phone-home admission slots until the test answers them.
        private int _exitWatchGets;

        /// <summary>Leaves only the first Get (the exit watch's, issued inside Start) in flight.</summary>
        public void HoldExitWatch() =>
            PeerA.SilentWhen(f => f.Operation == PhoneHomeOperation.Get && Interlocked.Increment(ref _exitWatchGets) == 1);

        /// <summary>One admitted Health request the peer leaves unanswered (the launch never issues Health).</summary>
        public Task<PhoneHomeFrame> HoldAsync()
        {
            PeerA.SilentFor(PhoneHomeOperation.Health);
            return _host.Directory.SnapshotLive()!.RequestAsync(PhoneHomeOperation.Health, null, CancellationToken.None);
        }

        /// <summary>Answers every held Health request and awaits them, so the slots are free before the clock moves.</summary>
        public async Task ReleaseHeldAsync(params Task<PhoneHomeFrame>[] held)
        {
            foreach (var frame in PeerA.Incoming.ToArray()
                .Where(f => f.Kind == PhoneHomeFrameKind.Request && f.Operation == PhoneHomeOperation.Health))
                await PeerA.EmitAsync(Result(frame, new { status = "Healthy" }));
            await Task.WhenAll(held).WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task<List<(DateTime At, string Detail)>> ReadAdmissionRetryWarningsAsync()
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));
            var rows = await db.AgentTaskEvents.AsNoTracking()
                .Where(e => e.AgentTaskId == TaskId && e.Type == AgentTaskEventType.Warning
                    && e.Detail != null && e.Detail.Contains("refused by the phone-home in-flight limit"))
                .OrderBy(e => e.At)
                .Select(e => new { e.At, e.Detail })
                .ToListAsync();
            return rows.Select(r => (r.At, r.Detail ?? "")).ToList();
        }

        /// <summary>Real-time wait (no clock movement) for <paramref name="count"/> admission retry warnings or the launch's end.</summary>
        public async Task WaitForAdmissionRetriesOrEndAsync(Task launch, int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!launch.IsCompleted && (await ReadAdmissionRetryWarningsAsync()).Count < count && DateTime.UtcNow < deadline)
                await Task.Delay(20);
        }

        /// <summary>
        /// Steps the service clock 100 ms at a time until <paramref name="count"/> admission retry
        /// warnings exist, failing if that takes more than <paramref name="cap"/> of service time.
        /// </summary>
        public async Task AdvanceUntilAdmissionRetriesAsync(Task launch, int count, TimeSpan cap)
        {
            var started = Clock.GetUtcNow();
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while ((await ReadAdmissionRetryWarningsAsync()).Count < count && !launch.IsCompleted
                && Clock.GetUtcNow() - started <= cap && DateTime.UtcNow < deadline)
            {
                Clock.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Delay(20);
            }

            (await ReadAdmissionRetryWarningsAsync()).Count.ShouldBe(count,
                $"admission retry {count} within {cap.TotalSeconds} s of service time; launch ended: {launch.Exception?.GetBaseException()}");
        }

        /// <summary>Steps the service clock to exactly <paramref name="target"/>, never past it.</summary>
        public async Task AdvanceClockToAsync(DateTime target)
        {
            while (Clock.GetUtcNow().UtcDateTime < target)
            {
                var remaining = target - Clock.GetUtcNow().UtcDateTime;
                Clock.Advance(remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100));
                await Task.Delay(20);
            }
        }

        public async Task<AgentSession> ReadSessionAsync()
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));
            return await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == SessionId);
        }

        public async Task<List<string>> ReadTaskWarningsAsync()
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));
            return await db.AgentTaskEvents.AsNoTracking()
                .Where(e => e.AgentTaskId == TaskId && e.Type == AgentTaskEventType.Warning)
                .OrderBy(e => e.At)
                .Select(e => e.Detail ?? "")
                .ToListAsync();
        }

        public async Task<List<string>> ReadKillIntentsAsync()
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));
            return await db.AgentIncidents.AsNoTracking()
                .Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent && i.SessionId == SessionId)
                .Select(i => i.FailureReason ?? "")
                .ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _scope?.Dispose();
            if (_harness is not null)
                await _harness.DisposeAsync();
            if (PeerA is not null)
                await PeerA.DisposeAsync();
            if (_host is not null)
                await _host.DisposeAsync();
            if (_schema is not null)
                await _schema.DisposeAsync();
        }
    }

    /// <summary>
    /// A local runner whose Start fails with the transport-loss error a phone-home launch retries
    /// on. A local session must not be retried or wait for any runner: the failure is today's.
    /// </summary>
    private sealed class TransportLosingLocalClient : ISessionRunnerClient
    {
        public const string Message = "local runner transport lost during launch";
        private int _starts;

        public int Starts => Volatile.Read(ref _starts);

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
        {
            Interlocked.Increment(ref _starts);
            throw new PhoneHomeTransportException(PhoneHomeProblemTypes.ConnectionClosedInFlight, Message);
        }

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerTranscriptDto(sessionId, [], 0));
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }
}
