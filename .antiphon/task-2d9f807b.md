# Review 2d9f807b: lost stop when a desktop launch turns Running (CARD-2853)

Reviewed tip 9d5aafcc34ad5cdc02b45792b9b34d481c475c1e. Results of the probe `P6` below:

| Service file | Session after cancel | Live processes |
|---|---|---|
| reviewed tip | Running, no stop recorded | 1, also after three pool-janitor passes 3 h apart |
| master d8b2cb9418 | Stopped | 0 |
| tip plus the change below | Stopped | 0 |

Change tested in `StopDesktopLaunchAsync` (first lock):

```csharp
if (!await LockStopGenerationAsync(store, session, generation, ct)
    || session.Status is SessionStatus.Stopped or SessionStatus.Failed) return;
if (session.Status != SessionStatus.Stopping)
```

The probes use two hooks in the fixture `Recipient`:
`public Func<Guid, Task>? BeforeStart { get; set; }`, awaited at the top of `StartAsync` after the `RefuseLaunch` check, and
`public Exception? CapabilityFault { get; set; }`, which `LocalRecipientClient.GetCapabilitiesAsync` throws when set. P6 needs only the first.

```csharp
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.CodexCliRemoteDeliveryFixture;

namespace Antiphon.Tests.Application.Codex;

[NotInParallel("MessageQueue")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class R2853Probe
{
    private static void Say(string s) => Console.WriteLine("R2853 " + s);

    private static async Task<AgentTask> TaskOf(World w, Guid id)
    {
        await using var db = w.Context();
        return await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id);
    }

    private static async Task<AgentSession> SessionOf(World w, Guid id)
    {
        await using var db = w.Context();
        return await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id);
    }

    private static async Task Cancel(World w, Guid id)
    {
        using var scope = w.Harness.Provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(id, default);
    }

    private static async Task Retry(World w, Guid id)
    {
        using (var scope = w.Harness.Provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(id, default);
        try { await w.DispatchAsync(); }
        catch (Exception ex) { Say($"dispatch threw {ex.GetType().Name}: {ex.GetBaseException().Message}"); }
    }

    private static int Live(World w) => w.Recipient.Terminals.Values.Count(t => !t.Killed);

    // The worker stands immediately before the process creation when the person cancels and retries.
    [Test]
    public async Task P1_worker_about_to_create_the_process()
    {
        await using var w = await World.CreateAsync(remote: false);
        var id = await w.CreateTaskAsync("P1 body");
        await w.DispatchAsync();
        var first = await TaskOf(w, id);
        var session = first.AgentSessionId!.Value;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously),
            release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        w.Recipient.BeforeStart = async s => { if (s != session) return; entered.TrySetResult(); await release.Task; };
        w.Launch();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Cancel(w, id);
        var held = await SessionOf(w, session);
        Say($"P1 after cancel: session={held.Status} live={Live(w)}");
        held.Status.ShouldBe(SessionStatus.Stopping);
        await Retry(w, id);
        var early = await TaskOf(w, id);
        Say($"P1 retry while owned: task={early.Status} session={(await SessionOf(w, session)).Status} reason={early.FailureReason}");
        (await SessionOf(w, session)).Status.ShouldBe(SessionStatus.Stopping);
        release.TrySetResult();
        await w.Harness.Provider.GetRequiredService<AgentSessionLaunchQueue>().WaitForIdleAsync(TimeSpan.FromSeconds(30), default);
        var ended = await SessionOf(w, session);
        Say($"P1 worker done: session={ended.Status} reason={ended.FailureReason} live={Live(w)} started={w.Recipient.Terminals.ContainsKey(session)}");
        w.Recipient.Terminals[session].Killed.ShouldBeTrue();
        Live(w).ShouldBe(0);
        if (early.Status != AgentTaskStatus.Dispatched)
        {
            if (early.Status == AgentTaskStatus.Queued) await w.DispatchAsync(); else await Retry(w, id);
        }
        var late = await TaskOf(w, id);
        Say($"P1 retry after worker: task={late.Status} reason={late.FailureReason}");
        late.Status.ShouldBe(AgentTaskStatus.Dispatched, late.FailureReason);
        w.Launch(); await w.JoinLaunchAsync();
        Live(w).ShouldBe(1);
        (await SessionOf(w, late.AgentSessionId!.Value)).Status.ShouldBe(SessionStatus.Running);
    }

    // Ownership begins while the runner answers Missing.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task P2_ownership_begins_during_the_request(bool finishInside)
    {
        await using var w = await World.CreateAsync(remote: false);
        var id = await w.CreateTaskAsync("P2 body");
        await w.DispatchAsync();
        var session = (await TaskOf(w, id)).AgentSessionId!.Value;
        w.Recipient.OnMissingStop = _ =>
        {
            w.Recipient.OnMissingStop = null;
            w.Launch();
            if (finishInside) w.JoinLaunchAsync().GetAwaiter().GetResult();
        };
        await Cancel(w, id);
        await w.JoinLaunchAsync();
        var stopped = await SessionOf(w, session);
        Say($"P2 inside={finishInside}: session={stopped.Status} reason={stopped.FailureReason} started={w.Recipient.Terminals.ContainsKey(session)}");
        w.Recipient.Terminals.ContainsKey(session).ShouldBeFalse();
        stopped.Status.ShouldBe(SessionStatus.Failed);
        await Retry(w, id);
        (await TaskOf(w, id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        w.Launch(); await w.JoinLaunchAsync();
        Live(w).ShouldBe(1);
    }

    // The capability read fails at the moment of the stop.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task P3_capability_read_fails(bool running)
    {
        await using var w = await World.CreateAsync(remote: false);
        var id = await w.CreateTaskAsync("P3 body");
        await w.DispatchAsync();
        var session = (await TaskOf(w, id)).AgentSessionId!.Value;
        if (running) { w.Launch(); await w.JoinLaunchAsync(); Live(w).ShouldBe(1); }
        w.Recipient.CapabilityFault = new RunnerLaunchDeferredException("capabilities", "limiter");
        await Cancel(w, id);
        var held = await SessionOf(w, session);
        Say($"P3 running={running}: task={(await TaskOf(w, id)).Status} session={held.Status} reason={held.FailureReason} live={Live(w)}");
        held.Status.ShouldBe(SessionStatus.Stopping);
        using (var scope = w.Harness.Provider.CreateScope())
            try
            {
                await scope.ServiceProvider.GetRequiredService<AgentSessionService>().KillAsync(session, SessionTerminationSource.OperatorRequest, default);
                Say("P3 operator stop: no error");
            }
            catch (Exception ex) { Say($"P3 operator stop throws {ex.GetType().Name}: {ex.Message}"); }
        await using (var db = w.Context())
        {
            var now = DateTime.UtcNow;
            await db.AgentSessions.Where(s => s.Id == session).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastSeenAt, now.AddMinutes(-3)));
        }
        await using (var db = w.Context())
        {
            var row = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session);
            var fake = new SessionReconciliationFixture.FakeRunnerClient { Sessions = running
                ? [new SessionRunnerSessionDto(session, 1234, row.StartedAt, "Running", null, AgentExitReason.Unknown, 1, AcceptedStartedAt: row.StartedAt)] : [] };
            var n = await SessionReconciliationFixture.BuildService(db, fake, new MockEventBus(), launchResumeEnabled: false).ScanAsync(default);
            Say($"P3 running={running} reconciler corrections={n} session={(await SessionOf(w, session)).Status}");
            n.ShouldBeGreaterThan(0);
        }
        w.Recipient.CapabilityFault = null;
        w.Launches.Discard();
        await Retry(w, id);
        var retried = await TaskOf(w, id);
        Say($"P3 running={running} retry: task={retried.Status} reason={retried.FailureReason} old={(await SessionOf(w, session)).Status} live={Live(w)}");
    }

    // A remote queued launch whose row the reconciler already failed: dropped, and the task does not hang.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task P4_failed_before_launch(bool remote)
    {
        await using var w = await World.CreateAsync(remote: remote);
        var id = await w.CreateTaskAsync("P4 body");
        await w.DispatchAsync();
        var session = (await TaskOf(w, id)).AgentSessionId!.Value;
        await using (var db = w.Context())
        {
            var at = w.Clock.GetUtcNow().UtcDateTime;
            await db.AgentSessions.Where(s => s.Id == session).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Failed).SetProperty(s => s.EndedAt, at).SetProperty(s => s.FailureReason, "reconciled"));
        }
        w.Launch(); await w.JoinLaunchAsync();
        w.Recipient.Terminals.ContainsKey(session).ShouldBeFalse();
        (await SessionOf(w, session)).FailureReason.ShouldBe("reconciled");
        using (var scope = w.Harness.Provider.CreateScope())
        {
            var dispatcher = ActivatorUtilities.CreateInstance<AgentTaskDispatcher>(scope.ServiceProvider, new DeadSessionFirstSeenState());
            await dispatcher.FailDeadSessionTasksAsync(default);
            w.Clock.Advance(TimeSpan.FromMinutes(w.Harness.Delegation.DeadSessionFailGraceMinutes + 1));
            await dispatcher.FailDeadSessionTasksAsync(default);
        }
        var failed = await TaskOf(w, id);
        Say($"P4 remote={remote}: task={failed.Status} reason={failed.FailureReason}");
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        await Retry(w, id);
        var retried = await TaskOf(w, id);
        Say($"P4 remote={remote}: retried={retried.Status} reason={retried.FailureReason}");
        retried.Status.ShouldBe(AgentTaskStatus.Dispatched);
        w.Launch(); await w.JoinLaunchAsync();
        Live(w).ShouldBe(1);
    }

    // Cancel and immediate retry at many points of a real launch: never two live processes.
    [Test]
    public async Task P5_cancel_and_retry_at_many_points()
    {
        await using var w = await World.CreateAsync(remote: false);
        w.Recipient.BeforeStart = _ => Task.Delay(40);
        var outcomes = new Dictionary<string, int>();
        for (var i = 0; i < 14; i++)
        {
            var id = await w.CreateTaskAsync($"P5 body {i}");
            await w.DispatchAsync();
            var session = (await TaskOf(w, id)).AgentSessionId!.Value;
            w.Launch();
            await Task.Delay(i * 12);
            await Cancel(w, id);
            var afterCancel = (await SessionOf(w, session)).Status;
            await Retry(w, id);
            var retried = await TaskOf(w, id);
            var launched = retried.Status == AgentTaskStatus.Dispatched && retried.AgentSessionId != session;
            if (launched) w.Launch();
            await w.JoinLaunchAsync();
            var old = await SessionOf(w, session);
            var key = $"cancel={afterCancel} retry={retried.Status} old={old.Status}";
            outcomes[key] = outcomes.GetValueOrDefault(key) + 1;
            Say($"P5 i={i} {key} live={Live(w)} reason={retried.FailureReason}");
            if (w.Recipient.Terminals.TryGetValue(session, out var process)) process.Killed.ShouldBeTrue($"i={i}");
            Live(w).ShouldBe(launched ? 1 : 0, $"i={i}");
            if ((await TaskOf(w, id)).Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working or AgentTaskStatus.Queued) await Cancel(w, id);
            foreach (var t in w.Recipient.Terminals.Values.Where(t => !t.Killed)) await t.KillAsync(TimeSpan.FromSeconds(1), default);
        }
        Say("P5 " + string.Join(" | ", outcomes.Select(o => $"{o.Key} x{o.Value}")));
    }

    // The launch becomes Running between the stop's first read and its row lock. Product code only:
    // a row lock held here lines the worker's Starting->Running update up before the stop.
    [Test]
    public async Task P6_launch_turns_running_while_the_stop_waits_for_the_row()
    {
        await using var w = await World.CreateAsync(remote: false);
        var id = await w.CreateTaskAsync("P6 body");
        await w.DispatchAsync();
        var session = (await TaskOf(w, id)).AgentSessionId!.Value;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously),
            release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        w.Recipient.BeforeStart = async _ => { entered.TrySetResult(); await release.Task; };
        w.Launch();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Task cancel;
        await using (var db = w.Context())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"AgentSessions\" WHERE \"Id\" = {session} FOR UPDATE");
            release.TrySetResult();
            await WaitersAsync(w, session, 1);
            cancel = Task.Run(() => Cancel(w, id));
            await WaitersAsync(w, session, 2);
            await tx.CommitAsync();
        }
        await cancel;
        await w.JoinLaunchAsync();
        var after = await SessionOf(w, session);
        var process = w.Recipient.Terminals[session];
        await using var read = w.Context();
        var agent = await read.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.PersistentSessionId == session.ToString("D"));
        Say($"P6 task={(await TaskOf(w, id)).Status} session={after.Status} source={after.TerminationSource} live={Live(w)} bodies={process.SubmittedBodies.Count} agent={agent?.Status} idleSince={agent?.PoolIdleSince}");
        for (var i = 0; i < 3; i++)
        {
            w.Clock.Advance(TimeSpan.FromHours(3));
            using var scope = w.Harness.Provider.CreateScope();
            var d = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
            var retired = await d.RetireIdleWarmAgentsAsync(default);
            var unowned = await d.ReleaseUnownedPoolDelegatesAsync(default);
            Say($"P6 janitor pass {i} (+3h): retired={retired} unowned={unowned} session={(await SessionOf(w, session)).Status} live={Live(w)}");
        }
        process.Killed.ShouldBeTrue("the cancelled task's process must end");
        after.Status.ShouldNotBe(SessionStatus.Running);
    }

    private static async Task WaitersAsync(World w, Guid session, int count)
    {
        await using var db = w.Context();
        for (var i = 0; i < 200; i++)
        {
            var n = await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%AgentSessions%' AND pid <> pg_backend_pid()").SingleAsync();
            if (n >= count) { Say($"P6 waiters={n}"); return; }
            await Task.Delay(100);
        }
        throw new TimeoutException($"no {count} waiters");
    }
}
```
