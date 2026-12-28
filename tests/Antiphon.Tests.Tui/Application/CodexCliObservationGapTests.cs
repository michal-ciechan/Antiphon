using System.Text;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.CodexCliRemoteDeliveryFixture;

// Its own namespace, so the nightly planner (which packs by namespace) gives the Codex CLI tests their own
// launch group rather than sharing one with unrelated Application classes.
namespace Antiphon.Tests.Application.Codex;

[Category("Integration")]
[Category("Slow")]
[NotInParallel("MessageQueue")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class CodexCliObservationGapTests
{
    private const string Body = "C959 delivery α\nsecond line\nEND-C959";

    private sealed record RulesCut(FakeAgentProtocolAdapter Terminal, RunnerTranscriptEvent Prompt,
        bool Owned, AgentSession Session, SessionQueuedMessage Row);

    [Test]
    public async Task C1038_Grok_pending_recovery_waits_for_rules_ack()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        var clock = new ControlledTimeProvider(DateTimeOffset.UtcNow);
        await using var w = await World.CreateAsync(kind: AgentKind.Grok, remote: false, control: clock);
        w.Recipient.Ack = false;
        var taskId = await w.CreateTaskAsync(Body);
        await TestTrace.SpanAsync("grok dispatch", w.DispatchAsync);
        var task = w.Freeze.Tasks[taskId];
        task.Status.ShouldBe(AgentTaskStatus.Dispatched);
        var session = task.AgentSessionId.ShouldNotBeNull();
        DateTime generation;
        await using (var db = w.Context())
            generation = SessionGeneration.Normalize(await db.AgentSessions.Where(s => s.Id == session)
                .Select(s => s.StartedAt).SingleAsync(ct));

        var owner = w.Harness.Provider.GetRequiredService<AgentSessionLaunchQueue>();
        var cuts = new List<RulesCut>();
        w.Recipient.AfterRulesAckHeld = async prompt =>
        {
            if (prompt.SessionId != session) return;
            w.Recipient.AfterRulesAckHeld = null;
            var terminal = w.Recipient.Terminals[session];
            var owned = owner.OwnsGeneration(session, generation);
            var (running, row) = await ReadLaunchAsync();
            cuts.Add(new(terminal, prompt, owned, running, row));
            throw new OperationCanceledException("CARD-1892 lost Input reply after rules Enter");
        };

        var after = clock.Events.Count;
        try
        {
            w.Launch();
            await DriveAsync(w.JoinLaunchAsync());
        }
        finally
        {
            w.Recipient.AfterRulesAckHeld = null;
            if (owner.Owns(session))
            {
                w.Recipient.ReleaseAcks();
                await DriveAsync(w.JoinLaunchAsync(), teardown: true);
            }
        }

        // A faulted launch also joins. Check the committed state on both sides of the lost reply.
        var cut = cuts.ShouldHaveSingleItem("lost the reply to the original rules submission");
        cut.Owned.ShouldBeTrue();
        owner.Owns(session).ShouldBeFalse();
        AssertRecipient();
        cut.Prompt.Kind.ShouldBe(TranscriptKinds.UserPrompt);
        cut.Prompt.Uuid.ShouldNotBeNullOrWhiteSpace();
        cut.Terminal.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(cut.Row.Body);
        cut.Prompt.Text.ShouldBe(cut.Row.Body);
        var receipt = (await w.Recipient.GetAsync(session, ct)).GrokRulesReceipt.ShouldNotBeNull();
        cut.Session.GrokRulesGeneration.ShouldBe(receipt.Generation);
        cut.Session.GrokRulesExpectedSha256.ShouldBe(receipt.Sha256);
        cut.Session.GrokRulesExpectedByteCount.ShouldBe(receipt.ByteCount);
        GrokRulesRefreshService.ParseReceipt(cut.Row.RulesReceiptJson).ShouldBe(receipt);
        cut.Row.LastDeliveryStartedAt.ShouldNotBeNull();
        var floor = cut.Row.LastDeliveryBaselineSequence ?? cut.Session.GrokRulesLaunchTranscriptFloor ?? 0;
        AssertPending(cut.Session, cut.Row);
        cut.Row.RulesPromptSequence.ShouldBeNull();
        cut.Row.DeliveryVerdict.ShouldBeNull();

        var (joined, sent) = await ReadOriginalAsync();
        AssertPending(joined, sent);
        sent.RulesPromptSequence.ShouldBeNull();
        sent.DeliveryVerdict.ShouldBeNull();
        await AssertNoHandoffAsync("no task handoff on uncertain launch");

        await TestTrace.SpanAsync("grok reattach", () => w.RecreateAsync(session));
        var fresh = w.Harness.Provider.GetRequiredService<AgentSessionLaunchQueue>();
        fresh.ShouldNotBeSameAs(owner);
        fresh.Owns(session).ShouldBeFalse();
        AssertRecipient();
        await using (var db = w.Context())
        {
            var before = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(q => q.Id == cut.Row.Id, ct);
            before.RulesPromptSequence.ShouldBeNull();
            before.DeliveryVerdict.ShouldBeNull();
            var prompt = await db.TranscriptEntries.AsNoTracking().SingleAsync(e => e.AgentSessionId == session
                && e.Kind == TranscriptKinds.UserPrompt && e.Sequence > floor, ct);
            prompt.Uuid.ShouldBe(cut.Prompt.Uuid);
            prompt.Text.ShouldBe(cut.Prompt.Text);
        }

        var recovery = w.Harness.Provider.GetRequiredService<GrokRulesRefreshService>();
        await TestTrace.SpanAsync("grok recover pending", () => DriveAsync(recovery.RecoverSessionAsync(session, ct)));
        var (pending, confirmed) = await ReadOriginalAsync();
        AssertPending(pending, confirmed);
        confirmed.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        await using (var db = w.Context())
        {
            var prompt = await db.TranscriptEntries.AsNoTracking().SingleAsync(e => e.AgentSessionId == session
                && e.Sequence > floor, ct);
            prompt.Kind.ShouldBe(TranscriptKinds.UserPrompt);
            prompt.Uuid.ShouldBe(cut.Prompt.Uuid);
            prompt.Text.ShouldBe(confirmed.Body);
            confirmed.RulesPromptSequence.ShouldBe(prompt.Sequence);
        }
        await AssertNoHandoffAsync("C1029-pc-274 no task row after recovery before rules ACK");
        TaskBodies(w, session).ShouldBeEmpty();

        var observed = ObserveFile(w, task);
        w.Recipient.ReleaseAcks();
        await TestTrace.SpanAsync("grok recover acknowledged", () => DriveAsync(recovery.RecoverSessionAsync(session, ct)));
        var (ready, acknowledged) = await ReadOriginalAsync();
        ready.StartedAt.ShouldBe(generation);
        ready.GrokRulesState.ShouldBe(GrokRulesState.Ready);
        ready.GrokRulesReadyAt.ShouldNotBeNull();
        acknowledged.RulesPromptSequence.ShouldBe(confirmed.RulesPromptSequence);
        acknowledged.RulesAcknowledgedAt.ShouldNotBeNull();
        var turn = w.Recipient.GetTranscript(session).Entries;
        turn[1].Kind.ShouldBe(TranscriptKinds.AssistantText);
        turn[1].Text.ShouldBe($"ANTIPHON_RULES_ACK id={cut.Row.Id:N} generation={receipt.Generation:N} sha256={receipt.Sha256}");
        TranscriptKinds.IsReportBoundary(turn[2].Kind, turn[2].StopReason).ShouldBeTrue();
        acknowledged.RulesTurnEndSequence.ShouldBe(turn[2].Sequence);
        var brief = await QueueAsync(w, taskId);
        brief.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
        brief.SourceTaskId.ShouldBe(taskId);
        brief.AgentSessionId.ShouldBe(session);
        var delivered = await TaskAsync(w, taskId);
        delivered.Attempt.ShouldBe(task.Attempt);
        delivered.AgentSessionId.ShouldBe(session);
        cut.Terminal.SubmittedBodies.Count.ShouldBe(2, "one rules submission and one task before draining actions");
        TaskBodies(w, session).ShouldHaveSingleItem();
        await DriveAsync(AssertReceiptAsync(w, task, observed, "Grok recovery after owner loss"));
        AssertRecipient();

        void AssertRecipient()
        {
            w.Recipient.Terminals.ShouldHaveSingleItem();
            w.Recipient.Terminals[session].ShouldBeSameAs(cut.Terminal);
            cut.Terminal.Killed.ShouldBeFalse();
            SessionGeneration.Equal(cut.Terminal.StartedAcceptedGeneration, generation).ShouldBeTrue();
        }

        async Task<(AgentSession, SessionQueuedMessage)> ReadLaunchAsync()
        {
            await using var db = w.Context();
            return (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session, ct),
                await db.SessionQueuedMessages.AsNoTracking().SingleAsync(q => q.AgentSessionId == session
                    && q.RulesRefreshKey != null, ct));
        }

        async Task<(AgentSession, SessionQueuedMessage)> ReadOriginalAsync()
        {
            var (running, row) = await ReadLaunchAsync();
            row.Id.ShouldBe(cut.Row.Id);
            row.LastDeliveryStartedAt.ShouldBe(cut.Row.LastDeliveryStartedAt);
            row.LastDeliveryBaselineSequence.ShouldBe(cut.Row.LastDeliveryBaselineSequence);
            running.GrokRulesLaunchTranscriptFloor.ShouldBe(cut.Session.GrokRulesLaunchTranscriptFloor);
            return (running, row);
        }

        void AssertPending(AgentSession running, SessionQueuedMessage row)
        {
            running.StartedAt.ShouldBe(generation);
            running.Status.ShouldBe(SessionStatus.Running);
            running.InteractiveLaunchCompletedAt.ShouldBeNull();
            running.EndedAt.ShouldBeNull();
            running.FailureReason.ShouldBeNull();
            running.GrokRulesState.ShouldBe(GrokRulesState.Pending);
            running.GrokRulesReadyAt.ShouldBeNull();
            running.GrokRulesFailure.ShouldBeNull();
            GrokRulesRefreshService.Receipt(running).ShouldBe(receipt);
            row.RulesRefreshKey.ShouldBe($"launch:{receipt.Generation:N}");
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            row.DeliveryAttempts.ShouldBe(1);
            row.LastDeliveryGeneration.ShouldBe(generation);
            row.RulesAcknowledgedAt.ShouldBeNull();
            row.RulesTurnEndSequence.ShouldBeNull();
            row.RulesFailure.ShouldBeNull();
        }

        async Task AssertNoHandoffAsync(string reason)
        {
            await using var db = w.Context();
            var active = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);
            active.Status.ShouldBe(AgentTaskStatus.Dispatched);
            active.Attempt.ShouldBe(task.Attempt);
            active.AgentSessionId.ShouldBe(session);
            (await db.SessionQueuedMessages.CountAsync(
                q => q.SourceTaskId == taskId || q.ExecutionTaskId == taskId, ct)).ShouldBe(0, reason);
        }

        // Observe just the live poll and Enter delays. Only an interrupted launch may
        // need InitializeAsync's next 250 ms poll to see the teardown ACK.
        async Task DriveAsync(Task operation, bool teardown = false)
        {
            using var wait = new CancellationTokenSource();
            while (!operation.IsCompleted)
            {
                var timer = clock.WaitForTimerAsync(e => e.Action == "create"
                    && (e.DueTime.TotalMilliseconds is 20 or 50 || (teardown && e.DueTime.TotalMilliseconds == 250))
                    && clock.TimerStates[e.TimerId] == "create", after, wait.Token);
                if (await Task.WhenAny(operation, timer) == operation)
                {
                    await wait.CancelAsync();
                    try { await timer; } catch (OperationCanceledException) { }
                    break;
                }
                var registered = await timer;
                after = registered.Sequence;
                clock.AdvanceTo(registered.Deadline);
            }
            await operation;
        }
    }

    [Test]
    public async Task C1029_Per_kind_receipts()
    {
        // Each case owns its world, so the cases run side by side (Worlds.InParallelAsync reports every failure).
        var cases = new List<(string Name, Func<Task> Body)>();
        void Case(string name, Func<Task> body) => cases.Add((name, body));
        foreach (var remote in new[] { false, true })
        foreach (var busy in new[] { false, true })
        Case($"grok/remote={remote}/busy={busy}", async () =>
        {
            await using var w = await World.CreateAsync(busy: busy, kind: AgentKind.Grok, remote: remote);
            w.Recipient.Ready = false;
            w.Recipient.Ack = false;
            var id = await w.CreateTaskAsync(Body);
            await w.DispatchAsync();
            var task = await TaskAsync(w, id);
            var session = task.AgentSessionId!.Value;
            var observed = ObserveFile(w, task);
            w.Launch();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try
            {
                try { await UntilAsync(() => w.Recipient.SnapshotReads >= 2, deadline.Token); }
                catch
                {
                    await using var diagnostic = w.Context();
                    var failed = await diagnostic.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session);
                    Console.WriteLine($"C1029 GROK launch status={failed.Status} failure={failed.FailureReason} rules={failed.GrokRulesFailure}");
                    throw;
                }
                w.Recipient.Terminals[session].Inputs.ShouldBeEmpty("C1029-pc-262 no input before provider readiness");
                await w.FlushAsync(session);
                w.Recipient.Terminals[session].Inputs.ShouldBeEmpty("C1029-pc-262 queue also respects readiness");
                w.Recipient.Ready = true;
                await UntilAsync(() => w.Recipient.Terminals[session].SubmittedBodies.Count == 1, deadline.Token);
                w.Recipient.Terminals[session].SubmittedBodies[0].ShouldStartWith("[antiphon-grok-rules:");
                await using (var db = w.Context())
                {
                    (await db.SessionQueuedMessages.CountAsync(q => q.SourceTaskId == id || q.ExecutionTaskId == id))
                        .ShouldBe(0, "C1029-pc-263 no task handoff before rules ACK");
                    (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session)).GrokRulesState.ShouldBe(GrokRulesState.Pending);
                }
                w.Recipient.ReleaseAcks();
                await w.JoinLaunchAsync();
                var row = await QueueAsync(w, id);
                if (busy)
                {
                    TaskBodies(w, session).ShouldBeEmpty("C1029 busy Grok holds the task separately from rules");
                    row.Status.ShouldBe(QueuedMessageStatus.Pending);
                    await w.EligibleAsync(session);
                    await w.FlushAsync(session);
                }
                await AssertReceiptAsync(w, task, observed, "grok/remote=" + remote + "/busy=" + busy);
                for (var recovery = 0; recovery < 2; recovery++)
                {
                    await w.EligibleAsync(session);
                    using var scope = w.Harness.Provider.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<GrokRulesRefreshService>().RecoverSessionAsync(session, CancellationToken.None);
                    await using var db = w.Context();
                    (await db.SessionQueuedMessages.CountAsync(q => q.SourceTaskId == id))
                        .ShouldBe(1, "C1029-pc-273 recovery must not insert a second durable task handoff");
                    (await QueueAsync(w, id)).Id.ShouldBe(row.Id, "C1029-pc-273 recovery keeps original durable task handoff");
                    TaskBodies(w, session).Count.ShouldBe(1, "C1029-pc-273 no duplicate task submission");
                }
            }
            finally { w.Recipient.Ready = true; w.Recipient.ReleaseAcks(); await w.JoinLaunchAsync(); }
        });
        foreach (var busy in new[] { false, true })
        foreach (var spill in new[] { false, true })
        Case($"claude/busy={busy}/spill={spill}", async () =>
        {
            await using var w = await World.CreateAsync(busy: busy, kind: AgentKind.ClaudeCode);
            var id = await w.CreateTaskAsync(Body + (spill ? "\n" + new string('x', 4000) : ""));
            await w.DispatchAsync();
            var task = await TaskAsync(w, id);
            var observed = ObserveFile(w, task);
            Console.WriteLine($"C1029 CLAUDE requestedSpill={spill} EBytes={Encoding.UTF8.GetByteCount(w.Freeze.Full[id])} inlineCeiling={Limits(w, task).BriefInlineMaxBytes}");
            w.Launch(); await w.JoinLaunchAsync();
            if (busy)
            {
                TaskBodies(w, task.AgentSessionId!.Value).ShouldBeEmpty("C1029 busy Claude has no task submit");
                await w.EligibleAsync(task.AgentSessionId.Value); await w.FlushAsync(task.AgentSessionId.Value);
            }
            await AssertReceiptAsync(w, task, observed, "claude/busy=" + busy + "/spill=" + spill);
            // Even the shortest remote Worktree contract exceeds the unchanged 900-byte
            // brief ceiling. Keep its complete spill witness, then exercise inline delivery
            // with a real short follow-up instead of raising that ceiling or trimming E.
            (await QueueAsync(w, id)).RemoteSpillRelativePath.ShouldBe(TypedBodySpill.InboxRelativePath((await QueueAsync(w, id)).Id.ToString("D")));
            if (!spill) await AssertClaudeInlineFollowupAsync(w, task, busy);
        });
        foreach (var remote in new[] { false, true })
        foreach (var busy in new[] { false, true })
        foreach (var after in new[] { false, true })
            Case($"grok-fault/remote={remote}/busy={busy}/after={after}", () => GrokFaultAsync(remote, busy, after));
        await Worlds.InParallelAsync(cases);
    }

    private static async Task GrokFaultAsync(bool remote, bool busy, bool after)
    {
        // For the postcommit arm complete startup while the recipient is busy. The
        // durable handoff survives server-graph loss after startup, outside P-1's
        // interrupted InitializeAsync catch/kill path (PC-274 remains pending).
        await using var w = await World.CreateAsync(busy: after || busy, kind: AgentKind.Grok, remote: remote);
        var id = await w.CreateTaskAsync(Body);
        w.Fault.TaskId = id; w.Fault.AfterSave = after;
        w.Fault.ObserveCommitOnly = after;
        await w.DispatchAsync();
        var original = await TaskAsync(w, id);
        var session = original.AgentSessionId!.Value;
        w.Launch(); await w.JoinLaunchAsync();
        w.Fault.Hits.ShouldBe(1, "C1029 Grok queue-save cut follows actual provider readiness and rules ACK");
        TaskBodies(w, session).ShouldBeEmpty("C1029 Grok failed enqueue is not a task receipt");
        await using (var db = w.Context())
        {
            var rules = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session);
            rules.GrokRulesReadyAt.ShouldNotBeNull("C1029 real rules ACK precedes the fault");
            (await db.SessionQueuedMessages.CountAsync(q => q.SourceTaskId == id)).ShouldBe(after ? 1 : 0);
        }
        if (after)
        {
            var durable = await QueueAsync(w, id);
            var observed = ObserveFile(w, original);
            Console.WriteLine($"C1029 GROK POSTCOMMIT queue={durable.Id} recipientKilled={w.Recipient.Terminals[session].Killed}");
            if (!busy) await w.EligibleAsync(session);
            await w.RecreateAsync(session);
            using (var scope = w.Harness.Provider.CreateScope())
                await scope.ServiceProvider.GetRequiredService<GrokRulesRefreshService>().RecoverSessionAsync(session, CancellationToken.None);
            (await QueueAsync(w, id)).Id.ShouldBe(durable.Id, "C1029-pc-273 postcommit recovery retains the original handoff");
            await w.EligibleAsync(session); await w.FlushAsync(session);
            await AssertReceiptAsync(w, original, observed, $"grok-postcommit/remote={remote}/busy={busy}");
            return;
        }
        (await TaskAsync(w, id)).Status.ShouldNotBe(AgentTaskStatus.Working);
        w.Clock.Advance(TimeSpan.FromMinutes(w.Harness.Delegation.DeliveryFailTimeoutMinutes + 1));
        using (var scope = w.Harness.Provider.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().FailNeverStartedAsync(CancellationToken.None)).ShouldBe(1);
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(id, CancellationToken.None);
        }
        await w.DispatchAsync();
        var retry = await TaskAsync(w, id);
        retry.Status.ShouldBe(AgentTaskStatus.Dispatched);
        retry.Id.ShouldBe(original.Id); retry.Attempt.ShouldBe(original.Attempt + 1);
        retry.AgentSessionId.ShouldNotBeNull(); retry.AgentSessionId.ShouldNotBe(session);
        retry.RunnerId.ShouldBe(original.RunnerId); retry.Workspace.ShouldBe(WorkspaceMode.Worktree);
        var retryObservation = ObserveFile(w, retry);
        w.Launch(); await w.JoinLaunchAsync();
        await using (var db = w.Context())
            if (!await db.SessionQueuedMessages.AnyAsync(q => q.ExecutionTaskId == id || q.SourceTaskId == id))
            {
                // CARD-2737: the settled retry launch wrote no handoff; name what the launch recorded.
                var launched = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == retry.AgentSessionId.Value);
                Console.WriteLine($"C1029 GROK RETRY no handoff status={launched.Status} failure={launched.FailureReason} "
                    + $"rules={launched.GrokRulesState} rulesFailure={launched.GrokRulesFailure}");
            }
        if (busy) { await w.EligibleAsync(retry.AgentSessionId.Value); await w.FlushAsync(retry.AgentSessionId.Value); }
        await AssertReceiptAsync(w, retry, retryObservation, $"grok-preinsert-retry/remote={remote}/busy={busy}");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2269_checkpoint_policy_reaches_the_recipient(bool busy)
    {
        await using var w = await World.CreateAsync(busy: busy);
        w.Disk.HoldFreeGiB = 23;
        w.Disk.Runners[w.Host.AllowedRunnerId] = w.Root;
        var id = await w.CreateTaskAsync(Body, AgentTaskRole.Custom);
        if (busy) w.Launches.LoseAcknowledgement = true;
        else w.Fault.TaskId = id;
        await w.DispatchAsync();
        var task = await TaskAsync(w, id);
        task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
        var first = task.AgentSessionId.ShouldNotBeNull();
        await using var db = w.Context();
        if (busy)
        {
            (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == id && e.Type == AgentTaskEventType.Warning
                && e.Detail!.Contains("C2269 launch acknowledgement lost"))).ShouldBeTrue();
        }
        else
        {
            // Brief insertion failed before commit. No process took this launch.
            w.Fault.Hits.ShouldBe(1);
            (await db.SessionQueuedMessages.AnyAsync(q => q.ExecutionTaskId == id)).ShouldBeFalse();
            w.Launches.Discard();
            w.Clock.Advance(TimeSpan.FromMinutes(w.Harness.Delegation.DeliveryFailTimeoutMinutes + 1));
            using var scope = w.Harness.Provider.CreateScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
            (await dispatcher.FailNeverStartedAsync(CancellationToken.None)).ShouldBe(1);
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(id, CancellationToken.None);
            await w.DispatchAsync();
            var retry = await TaskAsync(w, id);
            retry.Attempt.ShouldBe(task.Attempt + 1);
            retry.AgentSessionId.ShouldNotBe(first);
            retry.Status.ShouldBe(AgentTaskStatus.Dispatched, retry.FailureReason);
            task = retry;
        }

        var session = task.AgentSessionId.ShouldNotBeNull();
        var mirror = task.RemoteWorktreePath.ShouldNotBeNull();
        var brief = await QueueAsync(w, id);
        brief.ExecutionTaskId.ShouldBe(id);
        brief.AgentSessionId.ShouldBe(session);
        brief.Status.ShouldBe(QueuedMessageStatus.Pending);
        brief.RemoteSpillBody.ShouldBe(w.Freeze.Full[id]);
        var observed = ObserveFile(w, task);
        w.Launch();
        await w.JoinLaunchAsync();
        var terminal = w.Recipient.Terminals[session];
        var env = terminal.StartedEnv;
        terminal.StartedCwd.ShouldBe(mirror);
        env["ANTIPHON_TASK_ID"].ShouldBe(id.ToString());
        env["ANTIPHON_SESSION_ID"].ShouldBe(session.ToString());
        // The runner root is this host's temp directory, so the mirror is a POSIX path everywhere but Windows.
        if (!OperatingSystem.IsWindows())
        {
            mirror.ShouldStartWith("/");
            env["ANTIPHON_CHECKPOINT_WORKTREE"].ShouldBe(mirror);
            env["ANTIPHON_CHECKPOINT_HOLD_GIB"].ShouldBe("23");
            brief.RemoteSpillBody!.ShouldContain("Assigned checkout: runner mirror " + mirror);
            brief.RemoteSpillBody.ShouldContain("files only");
            brief.RemoteSpillBody.ShouldContain("separate verification task");
            var runtime = new Antiphon.Checkpoints.CheckpointApp.Runtime
            {
                EnvironmentLookup = key => env.GetValueOrDefault(key),
                AvailableBytes = path => { path.ShouldBe(mirror); return (23L << 30) - 1; },
            };
            Antiphon.Checkpoints.TaskStorageAdmission.Refusal(runtime, mirror, [],
                Path.Combine(mirror, ".antiphon/checkpoints"), env["ANTIPHON_TASK_ID"])!
                .ShouldStartWith("checkpoint_disk_low ");
        }
        else
        {
            mirror.ShouldNotStartWith("/");
            env.ContainsKey("ANTIPHON_CHECKPOINT_WORKTREE").ShouldBeFalse();
            env.ContainsKey("ANTIPHON_CHECKPOINT_HOLD_GIB").ShouldBeFalse();
        }
        if (busy)
        {
            terminal.SubmittedBodies.ShouldBeEmpty();
            await w.RecreateAsync(session);
            var retained = await QueueAsync(w, id);
            retained.Id.ShouldBe(brief.Id);
            retained.RemoteSpillBody.ShouldBe(brief.RemoteSpillBody);
            retained.DeliveryAttempts.ShouldBe(0);
            await w.EligibleAsync(session);
            await w.FlushAsync(session);
        }
        await AssertReceiptAsync(w, task, observed, $"C2269 busy={busy}");
        var generation = await db.AgentSessions.Where(s => s.Id == session).Select(s => s.StartedAt).SingleAsync();
        var request = new DispatchBriefEnsureRequest(id, task.Attempt, session, task.DispatchedAt!.Value, generation);
        var receipt = await w.Harness.Queue.EnsureDispatchBriefAsync(request, CancellationToken.None);
        receipt.Kind.ShouldBe(DispatchBriefKind.Received);
        receipt.MessageId.ShouldBe(brief.Id);
        (await w.Harness.Queue.EnsureDispatchBriefAsync(request with { Attempt = task.Attempt + 1 }, CancellationToken.None))
            .Kind.ShouldBe(DispatchBriefKind.Superseded);
        terminal.SubmittedBodies.Count.ShouldBe(1);
        if (session != first)
            (await db.TranscriptEntries.AnyAsync(e => e.AgentSessionId == first && e.Kind == TranscriptKinds.UserPrompt))
                .ShouldBeFalse();
    }

    [Test]
    public async Task C1029_Enqueue_fault_and_retry_keep_identity()
    {
        // Each case owns its world, so the cases run side by side.
        var cases = from remote in new[] { false, true } from after in new[] { false, true } select (remote, after);
        await Worlds.InParallelAsync(cases, c => $"remote={c.remote}/after={c.after}", async c =>
        {
            var (remote, after) = c;
            await using var w = await World.CreateAsync(busy: true, remote: remote);
            var id = await w.CreateTaskAsync(Body);
            w.Fault.TaskId = id; w.Fault.AfterSave = after;
            // SavedChanges can still be inside the enqueue transaction. For the postcommit
            // arm observe the save, then cut the graph below, as the Grok recovery arm does.
            w.Fault.ObserveCommitOnly = after;
            await w.DispatchAsync();
            w.Fault.Hits.ShouldBe(1, "C1029 exact queue-save seam reached");
            var original = await TaskAsync(w, id);
            var oldSession = original.AgentSessionId!.Value;
            original.Status.ShouldNotBe(AgentTaskStatus.Working, "C959-pc-191 enqueue is not receipt");
            if (after)
            {
                var row = await QueueAsync(w, id); // independent context proves commit before lost return
                var observed = ObserveFile(w, original);
                w.Launch(); await w.JoinLaunchAsync();
                await w.RecreateAsync(oldSession);
                (await QueueAsync(w, id)).Id.ShouldBe(row.Id, "C959-pc-192 original committed queue identity");
                await w.EligibleAsync(oldSession); await w.FlushAsync(oldSession);
                await AssertReceiptAsync(w, original, observed, "postinsert/remote=" + remote);
            }
            else
            {
                await using (var db = w.Context())
                {
                    (await db.SessionQueuedMessages.CountAsync(q => q.ExecutionTaskId == id)).ShouldBe(0, "C959-pc-191 no inserted queue");
                    (await db.TranscriptEntries.CountAsync(e => e.AgentSessionId == oldSession && e.Kind == TranscriptKinds.UserPrompt)).ShouldBe(0);
                }
                w.Launches.Discard(); // accepted but unlaunched process is demonstrably absent
                w.Clock.Advance(TimeSpan.FromMinutes(w.Harness.Delegation.DeliveryFailTimeoutMinutes + 1));
                using (var scope = w.Harness.Provider.CreateScope())
                {
                    (await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().FailNeverStartedAsync(CancellationToken.None)).ShouldBe(1);
                }
                w.Recipient.MissingStop.ShouldBe(oldSession);
                var retried = await RetryUnlaunchedAsync(w, original);
                retried.Id.ShouldBe(original.Id);
                retried.Workspace.ShouldBe(WorkspaceMode.Worktree);
                retried.RunnerId.ShouldBe(original.RunnerId);
                retried.Attempt.ShouldBe(original.Attempt + 1);
                retried.AgentSessionId.ShouldNotBeNull();
                retried.AgentSessionId.ShouldNotBe(oldSession, "C959-pc-192 retry targets a new session");
                var observed = ObserveFile(w, retried);
                w.Launch(); await w.JoinLaunchAsync();
                await w.EligibleAsync(retried.AgentSessionId!.Value); await w.FlushAsync(retried.AgentSessionId.Value);
                await AssertReceiptAsync(w, retried, observed, "preinsert-retry/remote=" + remote);
                await using var finalDb = w.Context();
                var lost = await finalDb.AgentSessions.SingleAsync(s => s.Id == oldSession);
                lost.Status.ShouldBe(remote ? SessionStatus.Stopped : SessionStatus.Failed);
                lost.FailureReason.ShouldBe(remote ? SessionEndProof.Runner : AgentSessionService.MissingRuntimeReason);
                lost.ExitCode.ShouldBeNull();
                (await finalDb.WorkspaceUseReservations.AnyAsync(r => r.SessionId == oldSession)).ShouldBeFalse();
                (await finalDb.AgentTaskEvents.CountAsync(e => e.AgentTaskId == id && e.Type == AgentTaskEventType.Retried)).ShouldBe(1);
                (await finalDb.TranscriptEntries.CountAsync(e => e.AgentSessionId == oldSession && e.Kind == TranscriptKinds.UserPrompt)).ShouldBe(0);
            }
        });
    }

    [Test]
    public async Task C2853_Cancel_stops_a_launch_that_turns_running_while_the_stop_waits_for_the_row()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var w = await World.CreateAsync(remote: false);
        var id = await w.CreateTaskAsync(Body);
        await w.DispatchAsync();
        var session = (await TaskAsync(w, id)).AgentSessionId.ShouldNotBeNull();

        // Hold this session after workspace admission. Queue the worker's Running update
        // first, then the stop's row lock while its initial read still sees Starting.
        var connection = w.Schema.ConnectionString;
        await using var holder = await CapacityLockProbe.OpenAsync(connection, ct);
        await using var tx = await holder.BeginTransactionAsync(ct);
        w.Recipient.BeforeStart = sid => CapacityLockProbe.HoldRowAsync(holder, tx, "AgentSessions", sid, ct);
        using var scope = w.Harness.Provider.CreateScope();
        w.Launch();
        var launch = w.JoinLaunchAsync();
        Task cancel = Task.CompletedTask;
        try
        {
            var limit = TimeSpan.FromSeconds(20);
            var worker = await CapacityLockProbe.PollBlockedByAsync(connection, holder.ProcessID, launch, limit, ct);
            cancel = scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(id, ct);
            await CapacityLockProbe.PollBlockedByAsync(connection, worker, cancel, limit, ct);
        }
        finally
        {
            await tx.RollbackAsync(CancellationToken.None);
            await Task.WhenAll(launch, cancel);
        }

        (await TaskAsync(w, id)).Status.ShouldBe(AgentTaskStatus.Canceled);
        w.Recipient.Terminals[session].Killed.ShouldBeTrue("the canceled task's process must end");
        await using var db = w.Context();
        var stopped = await db.AgentSessions.SingleAsync(s => s.Id == session, ct);
        stopped.Status.ShouldBe(SessionStatus.Stopped);
        stopped.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
    }

    [Test]
    public async Task C2853_Retry_after_cancel_of_an_owned_launch_reuses_the_name_before_reconciliation()
    {
        await using var w = await World.CreateAsync(remote: false);
        var id = await w.CreateTaskAsync(Body);
        await w.DispatchAsync();
        var original = await TaskAsync(w, id);
        var session = original.AgentSessionId.ShouldNotBeNull();
        await using var db = w.Context();
        var generation = await db.AgentSessions.Where(s => s.Id == session).Select(s => s.StartedAt).SingleAsync();
        var launches = w.Harness.Provider.GetRequiredService<AgentSessionLaunchQueue>();
        launches.TryRegister(session, generation).ShouldBeTrue();
        try
        {
            using var cancel = w.Harness.Provider.CreateScope();
            await cancel.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(id, default);
            w.Recipient.MissingStop.ShouldBe(session);
            (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session)).Status.ShouldBe(SessionStatus.Stopping);
            (await db.Agents.AnyAsync(a => a.Id == original.AgentId)).ShouldBeTrue();

            using var early = w.Harness.Provider.CreateScope();
            var conflict = await Should.ThrowAsync<ConflictException>(() =>
                early.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(id, default));
            conflict.Message.ShouldContain("still ending");
            conflict.Message.ShouldContain("try again in a moment");
            (await TaskAsync(w, id)).Attempt.ShouldBe(original.Attempt);
        }
        finally { launches.Unregister(session); }
        w.Launches.Discard();
        (await TaskAsync(w, id)).Status.ShouldBe(AgentTaskStatus.Canceled);

        using (var retry = w.Harness.Provider.CreateScope())
            await retry.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(id, default);
        await w.DispatchAsync();
        var retried = await TaskAsync(w, id);
        retried.Status.ShouldBe(AgentTaskStatus.Dispatched, retried.FailureReason);
        retried.AgentSessionId.ShouldNotBeNull().ShouldNotBe(session);
        retried.AgentId.ShouldNotBe(original.AgentId);
        var slug = $"task-{DelegationReportFormatter.Short(id)}";
        (await db.Agents.SingleAsync(a => a.Slug == slug)).Id.ShouldBe(retried.AgentId.ShouldNotBeNull());
        var old = await db.AgentSessions.SingleAsync(s => s.Id == session);
        old.Status.ShouldBe(SessionStatus.Failed);
        old.FailureReason.ShouldBe(AgentSessionService.MissingRuntimeReason);
        (await db.WorkspaceUseReservations.AnyAsync(r => r.Active && r.SessionId == session)).ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2853_Cancel_before_enqueue_preserves_the_stop_without_a_launch_alert(bool remote)
    {
        await using var w = await World.CreateAsync(remote: remote);
        var id = await w.CreateTaskAsync(Body);
        await w.DispatchAsync();
        var original = await TaskAsync(w, id);
        var session = original.AgentSessionId.ShouldNotBeNull();
        using (var cancel = w.Harness.Provider.CreateScope())
            await cancel.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(id, default);
        await using var db = w.Context();
        var stopped = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session);
        stopped.Status.ShouldBe(remote ? SessionStatus.Stopped : SessionStatus.Failed);
        (await db.Agents.AnyAsync(a => a.Id == original.AgentId)).ShouldBeFalse();

        w.Launch();
        await w.JoinLaunchAsync();
        (await TaskAsync(w, id)).Status.ShouldBe(AgentTaskStatus.Canceled);
        w.Recipient.Terminals.ContainsKey(session).ShouldBeFalse();
        var after = await db.AgentSessions.SingleAsync(s => s.Id == session);
        after.FailureReason.ShouldBe(stopped.FailureReason);
        after.Status.ShouldBe(stopped.Status);
        (await db.Alerts.AnyAsync(a => a.SessionId == session && a.Title.StartsWith("Interactive launch failed"))).ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2847_Missing_during_owned_desktop_launch_does_not_prove_exit(bool releaseDuringStop)
    {
        await using var w = await World.CreateAsync(remote: false);
        var id = await w.CreateTaskAsync(Body);
        await w.DispatchAsync();
        var session = (await TaskAsync(w, id)).AgentSessionId.ShouldNotBeNull();
        await using var db = w.Context();
        var generation = await db.AgentSessions.Where(s => s.Id == session).Select(s => s.StartedAt).SingleAsync();
        var launches = w.Harness.Provider.GetRequiredService<AgentSessionLaunchQueue>();
        launches.TryRegister(session, generation).ShouldBeTrue();
        try
        {
            if (releaseDuringStop) w.Recipient.OnMissingStop = launches.Unregister;
            using var scope = w.Harness.Provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AgentSessionService>().KillAsync(session, CancellationToken.None);
            w.Recipient.MissingStop.ShouldBe(session);
            launches.Owns(session).ShouldBe(!releaseDuringStop);
            var held = await db.AgentSessions.SingleAsync(s => s.Id == session);
            held.Status.ShouldBe(SessionStatus.Stopping);
            held.EndedAt.ShouldBeNull();
        }
        finally { launches.Unregister(session); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2847_Refused_launch_releases_the_session_reservation_and_slug(bool remote)
    {
        await using var w = await World.CreateAsync(remote: remote);
        var id = await w.CreateTaskAsync(Body);
        await w.DispatchAsync();
        var original = await TaskAsync(w, id);
        var session = original.AgentSessionId.ShouldNotBeNull();
        w.Recipient.RefuseLaunch = session;
        w.Launch();
        await w.JoinLaunchAsync();
        await using var db = w.Context();
        var refused = await db.AgentSessions.SingleAsync(s => s.Id == session);
        refused.Status.ShouldBe(SessionStatus.Failed);
        refused.FailureReason.ShouldNotBeNull().ShouldContain("C2847 launch refused before start");
        (await db.WorkspaceUseReservations.SingleAsync(r => r.SessionId == session)).Active.ShouldBeFalse();

        using var scope = w.Harness.Provider.CreateScope();
        // Only this case exercises the dead-session sweep. Other worlds drive the delivery watchdog.
        var dispatcher = ActivatorUtilities.CreateInstance<AgentTaskDispatcher>(
            scope.ServiceProvider, new DeadSessionFirstSeenState());
        (await dispatcher.FailDeadSessionTasksAsync(CancellationToken.None)).ShouldBe(0);
        w.Clock.Advance(TimeSpan.FromMinutes(w.Harness.Delegation.DeadSessionFailGraceMinutes + 1));
        (await dispatcher.FailDeadSessionTasksAsync(CancellationToken.None)).ShouldBe(1);
        await RetryUnlaunchedAsync(w, original);
    }

    private static async Task<AgentTask> RetryUnlaunchedAsync(World w, AgentTask original)
    {
        var id = original.Id;
        var session = original.AgentSessionId.ShouldNotBeNull();
        var slug = $"task-{DelegationReportFormatter.Short(id)}";
        (await TaskAsync(w, id)).Status.ShouldBe(AgentTaskStatus.Failed);
        w.Recipient.Terminals.ContainsKey(session).ShouldBeFalse();
        await using var db = w.Context();
        var settled = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session);
        var retained = await db.Agents.AnyAsync(a => a.Id == original.AgentId || a.Slug == slug);
        (await db.WorkspaceUseReservations.AnyAsync(r => r.Active && (r.TaskId == id || r.SessionId == session))).ShouldBeFalse();

        using (var retry = w.Harness.Provider.CreateScope())
            await retry.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(id, CancellationToken.None);
        await w.DispatchAsync();
        var retried = await TaskAsync(w, id);
        retried.Status.ShouldBe(AgentTaskStatus.Dispatched,
            $"C959-pc-192 retry after session={settled.Status} retained={retained}: {retried.FailureReason}");
        (settled.Status is SessionStatus.Stopped or SessionStatus.Failed).ShouldBeTrue();
        settled.EndedAt.ShouldNotBeNull();
        retained.ShouldBeFalse();
        (await db.Agents.SingleAsync(a => a.Slug == slug)).Id.ShouldBe(retried.AgentId!.Value);
        retried.AgentId.ShouldNotBe(original.AgentId);
        (await db.WorkspaceUseReservations.AnyAsync(r => r.Active && r.TaskId == id)).ShouldBeTrue();
        return retried;
    }

    [Test]
    public async Task C1029_Old_generation_does_not_confirm()
    {
        // Each case owns its world, so the cases run side by side.
        await Worlds.InParallelAsync(new[] { false, true }, r => $"remote={r}", async remote =>
        {
            // A separately owned, actually launched prior generation supplies the negative.
            // Its current task is irrelevant; only its actual captured UserPrompt is copied.
            await using var prior = await World.CreateAsync(remote: remote);
            var priorTaskId = await prior.CreateTaskAsync("C1029 prior recipient generation");
            await prior.DispatchAsync();
            var priorTask = await TaskAsync(prior, priorTaskId);
            var priorSession = priorTask.AgentSessionId!.Value;
            prior.Launch(); await prior.JoinLaunchAsync();
            await using var w = await World.CreateAsync(busy: true, remote: remote, after: prior);
            var id = await w.CreateTaskAsync(Body);
            await w.DispatchAsync();
            var task = await TaskAsync(w, id);
            var observed = ObserveFile(w, task);
            var expected = ExpectedWire(w, task, await QueueAsync(w, id));
            await prior.EligibleAsync(priorSession);
            await prior.Harness.Queue.EnqueueAsync(priorSession, expected, MessageSendMode.WhenIdle, CancellationToken.None);
            await prior.Harness.Runtime.CatchUpTranscriptAsync(priorSession, CancellationToken.None);
            prior.Recipient.Terminals[priorSession].SubmittedBodies.Last().ShouldBe(expected);
            TranscriptEntry priorRecord;
            await using (var priorDb = prior.Context())
                priorRecord = await priorDb.TranscriptEntries.AsNoTracking().SingleAsync(e =>
                    e.AgentSessionId == priorSession && e.Kind == TranscriptKinds.UserPrompt && e.Text == expected);
            priorRecord.Timestamp.ShouldNotBeNull();
            var priorGeneration = prior.Recipient.Terminals[priorSession].StartedAcceptedGeneration.ShouldNotBeNull();
            await using (var currentDb = w.Context())
            {
                var selected = await currentDb.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == task.AgentSessionId);
                priorGeneration.ShouldBeLessThan(selected.StartedAt);
                selected.Id.ShouldNotBe(priorSession);
            }
            var held = HoldPrompts(w);
            var record = w.Recipient.RecordPrompt!;
            w.Recipient.RecordPrompt = async (sessionId, text) =>
            {
                await record(sessionId, text);
                var attempt = await QueueAsync(w, id);
                await using var db = w.Context();
                var old = await db.TranscriptEntries.SingleAsync(e => e.AgentSessionId == sessionId && e.Sequence == attempt.LastDeliveryBaselineSequence);
                // Synthetic stale arrival is allowed. Its complete text and source timestamp
                // come from the real prior generation above, never from this current submit.
                old.Kind = priorRecord.Kind; old.Text = priorRecord.Text;
                old.Timestamp = priorRecord.Timestamp;
                await db.SaveChangesAsync();
            };
            w.Launch(); await w.JoinLaunchAsync();
            var session = task.AgentSessionId!.Value;
            await w.EligibleAsync(session); await w.FlushAsync(session);
            var attempted = await QueueAsync(w, id);
            var floor = attempted.LastDeliveryBaselineSequence.ShouldNotBeNull();
            held.ShouldHaveSingleItem();
            await w.RecreateAsync(session);
            var retained = await QueueAsync(w, id);
            retained.LastDeliveryBaselineSequence.ShouldBe(floor, "C959-pc-223 original floor survives recreation");
            retained.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.LateConfirmed, "C959-pc-223 old floor is not a current receipt");
            await AssertRetainedAsync(w, task);
            await ReleaseAsync(w, session, held);
            await AssertReceiptAsync(w, task, observed, "prior-generation-floor/remote=" + remote);
        });
    }

    [Test]
    public async Task C1029_Unobservable_screen_retains_spill()
    {
        // Each case owns its world, so the cases run side by side.
        await Worlds.InParallelAsync(new[] { AgentKind.ClaudeCode, AgentKind.Codex }, k => $"kind={k}", async kind =>
        {
            await using var w = await World.CreateAsync(kind: kind);
            var id = await w.CreateTaskAsync(Body);
            await w.DispatchAsync();
            var task = await TaskAsync(w, id);
            var observed = ObserveFile(w, task, requireNullFloor: true);
            var held = HoldPrompts(w);
            w.Launch(); await w.JoinLaunchAsync();
            var row = await QueueAsync(w, id);
            row.LastDeliveryBaselineSequence.ShouldBeNull("C959-pc-218 actually unobservable baseline");
            if (kind == AgentKind.ClaudeCode)
            {
                row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered, "C959-pc-218 actual screen fallback verdict");
                await using (var db = w.Context())
                    (await db.AgentIncidents.CountAsync(i => i.SessionId == task.AgentSessionId && i.Kind == AgentIncidentKind.DeliveryUnverified))
                        .ShouldBe(1, "C959-pc-218 persisted degraded delivery evidence");
            }
            else
            {
                // Codex pointer consumption requires a complete receipt, even after a redraw.
                row.Status.ShouldBe(QueuedMessageStatus.Pending);
                row.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoComposerEvidence);
                TaskBodies(w, task.AgentSessionId!.Value).ShouldHaveSingleItem();
            }
            await AssertRetainedAsync(w, task);
            await ReleaseAsync(w, task.AgentSessionId!.Value, held);
            await AssertReceiptAsync(w, task, observed, "unobservable-screen");
        });
    }

    [Test]
    public async Task C1029_Unobservable_timestamp_floor_is_original()
    {
        var cases = from kind in new[] { AgentKind.ClaudeCode, AgentKind.Codex }
                    from variant in new[] { "older", "null", "equal", "newer" } select (kind, variant);
        // Each case owns its world (schema, repository, origin, recipient root), so the cases run side by side.
        await Worlds.InParallelAsync(cases, c => $"kind={c.kind}/variant={c.variant}", async c =>
        {
            var (kind, variant) = c;
            await using var w = await World.CreateAsync(kind: kind);
            var id = await w.CreateTaskAsync(Body);
            await w.DispatchAsync();
            var task = await TaskAsync(w, id);
            var observed = ObserveFile(w, task, requireNullFloor: true);
            var held = HoldPrompts(w, loseInputReply: true);
            w.Launch(); await w.JoinLaunchAsync();
            var row = await QueueAsync(w, id);
            if (kind == AgentKind.ClaudeCode)
            {
                // CARD-1892: a lost guarded (ConditionalInput) reply is delivery-unknown, not a
                // refusal. The claimed attempt stays Sent with no verdict, awaiting evidence.
                row.Status.ShouldBe(QueuedMessageStatus.Sent, "CARD-1892 unknown guarded Input retains the attempt");
                row.DeliveryVerdict.ShouldBeNull("CARD-1892 no verdict without transcript evidence");
                row.DeliveryAttempts.ShouldBe(1);
            }
            // Codex body writes use plain Input; a lost reply is a definitive failure and reverts.
            else row.Status.ShouldBe(QueuedMessageStatus.Pending);
            row.LastDeliveryBaselineSequence.ShouldBeNull();
            var started = row.LastDeliveryStartedAt.ShouldNotBeNull();
            var floor = started.AddSeconds(-30);
            // Codex additionally fences receipts by the selected accepted generation.
            if (kind == AgentKind.Codex && row.LastDeliveryGeneration is { } generation && generation > floor)
                floor = generation;
            held.ShouldHaveSingleItem();
            // Retained recipient source timestamp differs from ingestion time. PostgreSQL's
            // microsecond precision makes one microsecond the representable boundary step.
            var stamp = variant switch { "older" => floor.AddTicks(-10), "newer" => floor.AddTicks(10), _ => floor };
            w.Recipient.Append(task.AgentSessionId!.Value, TranscriptKinds.UserPrompt, held[0].Text,
                timestamp: new DateTimeOffset(stamp, TimeSpan.Zero), nullTimestamp: variant == "null", sequence: 10000);
            w.Recipient.Append(task.AgentSessionId.Value, TranscriptKinds.TurnEnd, stopReason: "end_turn");
            w.Clock.Advance(TimeSpan.FromMinutes(2));
            await w.RecreateAsync(task.AgentSessionId.Value);
            (await QueueAsync(w, id)).LastDeliveryStartedAt.ShouldBe(started, "C959-pc-246 recreation cannot move attempt start");
            if (variant is "older" or "null")
            {
                // Late confirmation runs before the next attempt save. This fault stops that
                // later claim, so a correct negative cannot retype or overwrite the original floor.
                if (kind == AgentKind.ClaudeCode)
                {
                    w.Fault.QueueId = row.Id; w.Fault.RejectRetry = true;
                    await Should.ThrowAsync<InvalidOperationException>(() => w.FlushAsync(task.AgentSessionId.Value));
                    w.Fault.Hits.ShouldBe(1, "C959-pc-246 stale timestamp did not falsely settle");
                }
                else
                {
                    await w.FlushAsync(task.AgentSessionId.Value);
                    var heldAttempt = await QueueAsync(w, id);
                    heldAttempt.DeliveryAttempts.ShouldBe(row.DeliveryAttempts, "Codex cannot retype an unconfirmed pointer");
                    heldAttempt.Status.ShouldBe(QueuedMessageStatus.Pending);
                    TaskBodies(w, task.AgentSessionId.Value).ShouldHaveSingleItem();
                }
                await AssertRetainedAsync(w, task);
                (await QueueAsync(w, id)).LastDeliveryStartedAt.ShouldBe(started);
                await ReleaseAsync(w, task.AgentSessionId.Value, held);
            }
            else await w.FlushAsync(task.AgentSessionId.Value);
            await AssertReceiptAsync(w, task, observed, "timestamp/" + variant);
            (await QueueAsync(w, id)).LastDeliveryStartedAt.ShouldBe(started, "C959-pc-246 settled original floor");
        });
    }

    [Test]
    public async Task C1029_Durable_spill_survives_recreated_graph()
    {
        // Each case owns its world, so the cases run side by side.
        await Worlds.InParallelAsync(new[] { false, true }, b => $"busy={b}", async busy =>
        {
            // Hold the boot flush; the recovery recipient may become eligible before or after recreation.
            await using var w = await World.CreateAsync(busy: true);
            var id = await w.CreateTaskAsync(Body);
            await w.DispatchAsync();
            var task = await TaskAsync(w, id);
            var before = await QueueAsync(w, id);
            var observed = ObserveFile(w, task);
            w.Launch(); await w.JoinLaunchAsync();
            TaskBodies(w, task.AgentSessionId!.Value).ShouldBeEmpty();
            if (!busy) await w.EligibleAsync(task.AgentSessionId.Value);
            var path = SpillPath(w, task, before);
            if (File.Exists(path)) File.Delete(path);
            await w.RecreateAsync(task.AgentSessionId.Value);
            var recovered = await QueueAsync(w, id);
            recovered.Id.ShouldBe(before.Id, "C959-pc-219 original queue ID");
            recovered.RemoteSpillRelativePath.ShouldBe(before.RemoteSpillRelativePath);
            recovered.RemoteSpillBody.ShouldBe(w.Freeze.Full[id], "C959-pc-219 durable E after cache loss");
            recovered.LastDeliveryStartedAt.ShouldBe(before.LastDeliveryStartedAt);
            recovered.LastDeliveryGeneration.ShouldBe(before.LastDeliveryGeneration);
            recovered.LastDeliveryBaselineSequence.ShouldBe(before.LastDeliveryBaselineSequence);
            if (busy) await w.EligibleAsync(task.AgentSessionId.Value);
            await w.FlushAsync(task.AgentSessionId.Value);
            await AssertReceiptAsync(w, task, observed, "recreated/busy=" + busy);
        });
    }

    [Test]
    public async Task C1029_Post_input_crash_late_confirms_once()
    {
        // Each case owns its world, so the cases run side by side.
        await Worlds.InParallelAsync(new[] { false, true }, b => $"busyAfterRecreate={b}", async busyAfterRecreate =>
        {
            await using var w = await World.CreateAsync(busy: true);
            var id = await w.CreateTaskAsync(Body);
            await w.DispatchAsync();
            var task = await TaskAsync(w, id);
            var row = await QueueAsync(w, id);
            var observed = ObserveFile(w, task);
            var held = new List<Submitted>();
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            w.Recipient.RecordPrompt = (session, text) =>
            {
                var actual = new Submitted(session, text, w.Clock.GetUtcNow());
                held.Add(actual);
                w.Fault.Submitted = true;
                w.Recipient.Append(session, TranscriptKinds.UserPrompt, actual.Text, timestamp: actual.Timestamp);
                submitted.TrySetResult();
                return Task.CompletedTask;
            };
            w.Launch(); await w.JoinLaunchAsync();
            held.ShouldBeEmpty("C1029 boot is busy before the post-input storage fault is armed");
            w.Fault.QueueId = row.Id; w.Fault.Verdict = true; w.Fault.KeepFailing = true;
            await w.EligibleAsync(task.AgentSessionId!.Value);
            await Should.ThrowAsync<InvalidOperationException>(() => ObserveSubmittedAsync(w,
                task.AgentSessionId.Value, w.FlushAsync(task.AgentSessionId.Value), submitted.Task));
            var firstHits = w.Fault.Hits;
            firstHits.ShouldBe(1, "C1029 first post-input verdict save fails");
            // Keep storage unavailable across another verdict save too; a caught
            // convenience save or reconciliation cannot silently commit the verdict.
            w.Clock.Advance(TimeSpan.FromSeconds(37)); // Existing interrupted-attempt age is 36 seconds.
            await Should.ThrowAsync<InvalidOperationException>(() => w.FlushAsync(task.AgentSessionId.Value));
            w.Fault.Hits.ShouldBe(2, "C1029 storage fault persists across both verdict saves");
            held.ShouldHaveSingleItem("C959-pc-220 actual terminal submitted before save loss");
            var interrupted = await QueueAsync(w, id);
            interrupted.Status.ShouldBe(QueuedMessageStatus.Sent);
            interrupted.DeliveryVerdict.ShouldBeNull("C959-pc-220 interrupted verdict did not persist");
            await AssertRetainedAsync(w, task);
            w.Fault.QueueId = null; w.Fault.KeepFailing = false; // Storage is available for the replacement graph.
            if (busyAfterRecreate) w.Recipient.Append(task.AgentSessionId.Value, TranscriptKinds.AssistantText, "actual recipient still working");
            await w.RecreateAsync(task.AgentSessionId.Value);
            (await QueueAsync(w, id)).LastDeliveryStartedAt.ShouldBe(interrupted.LastDeliveryStartedAt);
            // The actual recipient record survived the lost verdict save. Ingesting it
            // through the replacement graph must settle the original row without typing.
            await w.EligibleAsync(task.AgentSessionId.Value);
            await w.FlushAsync(task.AgentSessionId.Value);
            await AssertReceiptAsync(w, task, observed, "post-input/busy=" + busyAfterRecreate);
            var settled = await QueueAsync(w, id);
            settled.Id.ShouldBe(row.Id);
            settled.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed, "C959-pc-220 settled same interrupted row");
            TaskBodies(w, task.AgentSessionId.Value).Count.ShouldBe(1, "C959-pc-220 no duplicate submit");
        });
    }

    private static async Task AssertClaudeInlineFollowupAsync(World w, AgentTask task, bool busy)
    {
        var sessionId = task.AgentSessionId!.Value;
        var expected = $"C1029 inline {task.Id:D}\n{Body}";
        Encoding.UTF8.GetByteCount(expected).ShouldBeLessThanOrEqualTo(Limits(w, task).BriefInlineMaxBytes);
        var terminal = w.Recipient.Terminals[sessionId];
        var before = terminal.SubmittedBodies.Count;
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        w.Recipient.RecordPrompt = (id, text) =>
        {
            w.Recipient.Append(id, TranscriptKinds.UserPrompt, text);
            submitted.TrySetResult();
            return Task.CompletedTask;
        };
        if (busy)
        {
            w.Recipient.Append(sessionId, TranscriptKinds.AssistantText, "C1029 actual work before inline follow-up");
            await w.Harness.Runtime.CatchUpTranscriptAsync(sessionId, CancellationToken.None);
        }
        else await w.EligibleAsync(sessionId);
        if (busy)
        {
            await w.Harness.Queue.EnqueueAsync(sessionId, expected, MessageSendMode.WhenIdle, CancellationToken.None);
            terminal.SubmittedBodies.Count.ShouldBe(before, "C1029 busy Claude holds inline follow-up");
            await w.EligibleAsync(sessionId);
            await ObserveSubmittedAsync(w, sessionId, w.FlushAsync(sessionId), submitted.Task);
        }
        else await ObserveSubmittedAsync(w, sessionId,
            w.Harness.Queue.EnqueueAsync(sessionId, expected, MessageSendMode.WhenIdle, CancellationToken.None), submitted.Task);
        w.Recipient.RecordPrompt = null;
        await w.Harness.Runtime.CatchUpTranscriptAsync(sessionId, CancellationToken.None);
        terminal.SubmittedBodies.Count.ShouldBe(before + 1);
        terminal.SubmittedBodies.Last().ShouldBe(expected, "C1029 whole independently expected inline body");
        var write = terminal.Inputs.Single(i => i.Contains($"C1029 inline {task.Id:D}", StringComparison.Ordinal));
        var index = terminal.Inputs.ToList().IndexOf(write);
        terminal.Inputs[index + 1].ShouldBe("\r", "C1029 inline separate Enter");
        write.ShouldNotContain("\r");
        write.ShouldBe("\x1b[200~" + expected + "\x1b[201~", "C1029 inline LF bracketed paste");
        await using var db = w.Context();
        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(q => q.AgentSessionId == sessionId && q.Body == expected);
        row.RemoteSpillRelativePath.ShouldBeNull();
        row.RemoteSpillBody.ShouldBeNull();
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        row.LastDeliveryGeneration.ShouldBe(SessionGeneration.Normalize(terminal.StartedAcceptedGeneration!.Value));
        row.LastDeliveryBaselineSequence.ShouldNotBeNull("C1029 inline follows an observed task prompt");
        (await db.TranscriptEntries.AsNoTracking().Where(e => e.AgentSessionId == sessionId
            && e.Kind == TranscriptKinds.UserPrompt && e.Text == expected
            && e.Sequence > row.LastDeliveryBaselineSequence).ToListAsync()).ShouldHaveSingleItem();
        w.Peer.RequestCount(PhoneHomeOperation.Transcript).ShouldBeGreaterThan(0);
        w.Recipient.ProbeRequests.ShouldBeEmpty();
        Console.WriteLine($"C1029 VECTOR claude-inline/busy={busy} task={task.Id} queue={row.Id} session={sessionId} receipt=complete submits=1");
    }

    private static async Task ObserveSubmittedAsync(World w, Guid sessionId, Task delivery, Task submitted)
    {
        try
        {
            await Task.WhenAny(submitted, delivery);
            submitted.IsCompletedSuccessfully.ShouldBeTrue("C1029 actual terminal submission precedes live ingestion");
            // The scripted peer has no live transcript stream. Pull its actual submitted
            // record during confirmation, outside the Input reply callback, so the peer
            // can finish that reply and serve this real framed Transcript request.
            await w.Harness.Runtime.CatchUpTranscriptAsync(sessionId, CancellationToken.None);
        }
        finally { await delivery; }
    }

    private static async Task UntilAsync(Func<bool> check, CancellationToken ct)
    { while (!check()) await Task.Delay(20, ct); }
    private static async Task<AgentTask> TaskAsync(World w, Guid id)
    { await using var db = w.Context(); return await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id); }
    private static async Task<SessionQueuedMessage> QueueAsync(World w, Guid id)
    { await using var db = w.Context(); return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(q => q.ExecutionTaskId == id || q.SourceTaskId == id); }
    private static List<string> TaskBodies(World w, Guid session) => w.Recipient.Terminals[session].SubmittedBodies
        .Where(t => !t.StartsWith("[antiphon-grok-rules:", StringComparison.Ordinal)).ToList();
    private sealed record Submitted(Guid Session, string Text, DateTimeOffset Timestamp);
    private static List<Submitted> HoldPrompts(World w, bool loseInputReply = false)
    {
        var held = new List<Submitted>();
        w.Recipient.RecordPrompt = (id, text) => { held.Add(new(id, text, w.Clock.GetUtcNow())); if (loseInputReply) throw new InvalidOperationException("C1029 lost reply after actual terminal submit"); return Task.CompletedTask; };
        return held;
    }
    private static async Task ReleaseAsync(World w, Guid session, List<Submitted> held)
    {
        held.ShouldHaveSingleItem();
        w.Recipient.RecordPrompt = null;
        foreach (var actual in held) w.Recipient.Append(actual.Session, TranscriptKinds.UserPrompt, actual.Text, timestamp: actual.Timestamp);
        await w.EligibleAsync(session);
        await w.FlushAsync(session);
    }
    private sealed class FileObservation { public bool? Exists; public byte[]? Bytes; }
    private static FileObservation ObserveFile(World w, AgentTask task, bool requireNullFloor = false)
    {
        var observed = new FileObservation();
        w.Recipient.BeforeBody = async (id, input) =>
        {
            if (!input.Contains(DelegationReportFormatter.TaskMarker(task.Id), StringComparison.Ordinal) || observed.Exists is not null) return;
            id.ShouldBe(task.AgentSessionId!.Value);
            var q = await QueueAsync(w, task.Id);
            if (requireNullFloor) q.LastDeliveryBaselineSequence.ShouldBeNull("C1029 null baseline committed before first body input");
            var path = SpillPath(w, task, q);
            if (path is null) return;
            observed.Exists = File.Exists(path);
            if (observed.Exists.Value) observed.Bytes = await File.ReadAllBytesAsync(path);
        };
        return observed;
    }
    private static PtyDeliveryCeilings Limits(World w, AgentTask task) => w.Freeze.Limits[task.Id];
    private static bool MustSpill(World w, AgentTask task) =>
        Encoding.UTF8.GetByteCount(w.Freeze.Full[task.Id]) > Limits(w, task).BriefInlineMaxBytes;
    private static string? SpillPath(World w, AgentTask task, SessionQueuedMessage row) => !MustSpill(w, task) ? null : w.Remote
        ? Path.Combine(task.RemoteWorktreePath!, TypedBodySpill.InboxRelativePath(row.Id.ToString("D")))
        : Path.Combine(task.WorkingDirectory, ".antiphon", $"task-{DelegationReportFormatter.Short(task.Id)}-brief.md");
    private static string ExpectedWire(World w, AgentTask task, SessionQueuedMessage row)
    {
        var full = w.Freeze.Full[task.Id];
        if (!MustSpill(w, task)) return full.TrimEnd();
        var path = w.Remote ? TypedBodySpill.InboxRelativePath(row.Id.ToString("D")) : SpillPath(w, task, row)!;
        return DelegationReportFormatter.BuildBriefPointer(w.Freeze.Tasks[task.Id], w.Freeze.BriefSettings[task.Id],
            path, full.Length, task.AgentKind, maxWireBytes: w.Remote ? Limits(w, task).SingleWriteMaxBytes : null,
            boundSpillPath: w.Remote ? path : null).TrimEnd();
    }
    private static async Task AssertRetainedAsync(World w, AgentTask task)
    {
        var q = await QueueAsync(w, task.Id);
        q.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.LateConfirmed);
        if (w.Remote) q.RemoteSpillBody.ShouldBe(w.Freeze.Full[task.Id], "C1029 no current complete receipt retains E");
        else (await File.ReadAllTextAsync(SpillPath(w, task, q)!)).ShouldBe(w.Freeze.Full[task.Id]);
    }
    private static async Task AssertReceiptAsync(World w, AgentTask task, FileObservation observed, string vector)
    {
        await w.Harness.Runtime.CatchUpTranscriptAsync(task.AgentSessionId!.Value, CancellationToken.None);
        await w.Harness.Provider.GetRequiredService<SessionRuntimeActionCoordinator>()
            .DrainPageAsync(task.AgentSessionId.Value, CancellationToken.None);
        var q = await QueueAsync(w, task.Id);
        var full = w.Freeze.Full[task.Id];
        full.ShouldContain(Body); full.ShouldNotContain("\r");
        var expected = ExpectedWire(w, task, q);
        var spilled = MustSpill(w, task);
        if (w.Remote) q.RemoteSpillRelativePath.ShouldBe(spilled ? TypedBodySpill.InboxRelativePath(q.Id.ToString("D")) : null, "C1029 independently selected spill path");
        Encoding.UTF8.GetByteCount(expected).ShouldBeLessThanOrEqualTo(Limits(w, task).SingleWriteMaxBytes, "C1029 unchanged write ceiling");
        if (spilled)
        {
            observed.Exists.ShouldBe(true, "C1029 file exists before pointer " + vector);
            observed.Bytes.ShouldBe(Encoding.UTF8.GetBytes(full), "C1029 exact E before pointer " + vector);
            if (task.AgentKind != AgentKind.ClaudeCode) { expected.ShouldNotContain("\n"); expected.ShouldNotContain("\r"); }
        }
        q.Body.ShouldBe(expected, "C1029 independent W " + vector);
        var terminal = w.Recipient.Terminals[task.AgentSessionId.Value];
        TaskBodies(w, task.AgentSessionId.Value).ShouldHaveSingleItem("C1029 one actual task submission " + vector).ShouldBe(expected);
        var write = terminal.Inputs.Single(i => i.Contains(DelegationReportFormatter.TaskMarker(task.Id), StringComparison.Ordinal));
        var index = terminal.Inputs.ToList().IndexOf(write);
        terminal.Inputs[index + 1].ShouldBe("\r", "C1029 separate Enter " + vector);
        write.ShouldNotContain("\r");
        if (expected.Contains('\n')) write.ShouldBe("\x1b[200~" + expected + "\x1b[201~", "C1029 LF bracketed paste");
        w.Recipient.ProbeRequests.ShouldBeEmpty();
        if (w.Remote) w.Peer.RequestCount(PhoneHomeOperation.Transcript).ShouldBeGreaterThan(0);
        await using var db = w.Context();
        var session = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == task.AgentSessionId);
        q.LastDeliveryGeneration.ShouldBe(SessionGeneration.Normalize(session.StartedAt));
        var receipts = await db.TranscriptEntries.AsNoTracking().Where(e => e.AgentSessionId == task.AgentSessionId
            && e.Kind == TranscriptKinds.UserPrompt && e.Text == expected
            && e.Sequence > (q.LastDeliveryBaselineSequence ?? 0)).ToListAsync();
        if (q.LastDeliveryBaselineSequence is null)
        {
            var timestampFloor = q.LastDeliveryStartedAt.ShouldNotBeNull().AddSeconds(-30);
            receipts = receipts.Where(e => e.Timestamp >= timestampFloor).ToList();
        }
        if (task.AgentKind == AgentKind.Codex && q.LastDeliveryGeneration is { } accepted)
            receipts = receipts.Where(e => e.Timestamp is null || e.Timestamp >= accepted).ToList();
        receipts.ShouldHaveSingleItem("C1029 complete selected recipient W " + vector);
        q.Status.ShouldBe(QueuedMessageStatus.Sent);
        q.DeliveryVerdict.ShouldBeOneOf(DeliveryVerdict.Delivered, DeliveryVerdict.LateConfirmed);
        if (w.Remote) q.RemoteSpillBody.ShouldBeNull("C1029 receipt releases durable E " + vector);
        Console.WriteLine("C1029 VECTOR " + vector + $" task={task.Id} queue={q.Id} session={session.Id} receipt=complete submits=1");
    }
}
