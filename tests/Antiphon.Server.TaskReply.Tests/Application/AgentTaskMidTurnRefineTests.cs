using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0491 V-3 methods 1-5. The key is one conditional Ctrl+C after the row exists.
/// A refusal keeps today's refinement and names itself. A cancelled boundary flushes the
/// row and stays an open task; a complete UserPrompt confirms it.
/// </summary>
[Category("Integration")]
[NotInParallel("AgentQueue")]
public sealed class AgentTaskMidTurnRefineTests
{
    private const string Message = "Skip the known-red rows and continue the slice.";

    [Test]
    [Arguments("working")]
    [Arguments("dispatched")]
    public async Task C0491_InterruptWritesOneConditionalCtrlCAfterTheMarkedRow(string arm)
    {
        using var workspace = new TempWorkspace();
        var status = arm == "dispatched" ? AgentTaskStatus.Dispatched : AgentTaskStatus.Working;
        var fx = await PrepareAsync(workspace.Path, status, AgentKind.Grok, SessionStatus.Running, openQuestion: false);
        var observed = 0;
        fx.Runner.OnConditional = async ct =>
        {
            await using var countDb = CreateContext();
            observed = await countDb.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == fx.SessionId, ct);
        };
        var requestId = Guid.NewGuid();

        var summary = await CreateService(fx).RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: requestId);

        summary.Status.ShouldBe(status);
        summary.InterruptWritten.ShouldBe("written");
        summary.RefinementDelivered.ShouldBe("pending");
        observed.ShouldBe(1, "the row is committed before the key");
        fx.Runner.ConditionalCalls.Count.ShouldBe(1);
        var call = fx.Runner.ConditionalCalls[0];
        call.SessionId.ShouldBe(fx.SessionId);
        call.Request.Input.ShouldBe("\x03");
        call.Request.ExpectedLastSequence.ShouldBe(41);
        call.Request.ExpectedAcceptedStartedAt.ShouldBe(fx.Started);
        fx.Runner.RawInputs.ShouldBeEmpty();
        AssertNoKillOrBareEscape(fx.Runner);

        await using var verify = CreateContext();
        var row = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(0);
        row.ConversationKey.ShouldBe($"refine:{fx.Task.Id:N}:{requestId:N}");
        row.Body.ShouldContain(DelegationReportFormatter.TaskMarker(fx.Task.Id));
        var refined = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == fx.Task.Id && e.Type == AgentTaskEventType.Refined);
        refined.InputBody.ShouldNotBeNull().ShouldContain(Message);
        refined.Detail.ShouldContain(Message);
        (await verify.AgentTasks.SingleAsync(t => t.Id == fx.Task.Id)).Status.ShouldBe(status);
    }

    /// <summary>After a compaction in the turn, the interrupt is the way in: first the rules read, then the refinement.</summary>
    [Test]
    public async Task C0491_InterruptOpensATurnThatHoldsBackARulesRead()
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, openQuestion: false);
        await using var db = CreateContext();
        var read = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = fx.SessionId, Sequence = 1, Origin = QueuedMessageOrigin.System,
            CreatedAt = DateTime.UtcNow, RulesRefreshKey = "compact:1", Body = "read the rules",
        };
        db.SessionQueuedMessages.Add(read);
        await db.SaveChangesAsync();
        await SetRulesAsync(GrokRulesState.Pending);

        var summary = await CreateService(fx).RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: Guid.NewGuid());
        summary.InterruptWritten.ShouldBe("written");
        await IngestAsync(fx, TurnEnd(fx.SessionId, 42, TranscriptKinds.StopReasons.Cancelled));

        TypedOnce(fx, read.Body);
        var refinement = await db.SessionQueuedMessages.AsNoTracking()
            .SingleAsync(m => m.AgentSessionId == fx.SessionId && m.RulesRefreshKey == null);
        refinement.Status.ShouldBe(QueuedMessageStatus.Pending);

        await db.SessionQueuedMessages.Where(m => m.Id == read.Id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.RulesAcknowledgedAt, DateTime.UtcNow)
            .SetProperty(m => m.DeliveryVerdict, DeliveryVerdict.LateConfirmed));
        await SetRulesAsync(GrokRulesState.Ready);
        await IngestAsync(fx, UserPrompt(fx.SessionId, 43, read.Body, DateTimeOffset.UtcNow),
            TurnEnd(fx.SessionId, 44, TranscriptKinds.StopReasons.EndTurn));
        fx.Runner.RawInputs.Select(raw => raw.Input).ShouldContain(PtyInputEncoding.EncodeBody(refinement.Body));

        Task SetRulesAsync(GrokRulesState state) => db.AgentSessions.Where(s => s.Id == fx.SessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.GrokRulesState, state));
    }

    /// <summary>
    /// The turn that runs is the rules read itself: the key would cancel it and the session would fail with missing_ack.
    /// After its time limit the row says nothing about the running turn any more.
    /// </summary>
    [Test]
    [Arguments(7, "refused:rules-read-running", 0)]
    [Arguments(-1, "written", 1)]
    public async Task C2823_A_running_rules_read_is_not_interrupted(int deadlineMinutes, string expected, int keys)
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, openQuestion: false);
        await using var db = CreateContext();
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = fx.SessionId, Sequence = 1, Origin = QueuedMessageOrigin.System,
            CreatedAt = DateTime.UtcNow, RulesRefreshKey = "compact:1", Body = "read the rules",
            Status = QueuedMessageStatus.Sent, DeliveryAttempts = 1, DeliveryVerdict = DeliveryVerdict.Delivered,
            RulesDeadlineAt = DateTime.UtcNow.AddMinutes(deadlineMinutes),
        });
        await db.SaveChangesAsync();
        await db.AgentSessions.Where(s => s.Id == fx.SessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.GrokRulesState, GrokRulesState.Pending));

        var summary = await CreateService(fx).RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: Guid.NewGuid());

        summary.InterruptWritten.ShouldBe(expected);
        fx.Runner.ConditionalCalls.Count.ShouldBe(keys);
        (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == fx.SessionId && m.RulesRefreshKey == null))
            .Status.ShouldBe(QueuedMessageStatus.Pending, "the message waits in the queue");
    }

    [Test]
    [Arguments("setting-disabled")]
    [Arguments("kind-claude")]
    [Arguments("session-stopping")]
    [Arguments("runner-missing")]
    [Arguments("runner-exited")]
    [Arguments("generation-mismatch")]
    [Arguments("generation-unproven")]
    [Arguments("already-sent-at-boundary")]
    [Arguments("open-question")]
    [Arguments("composer-draft")]
    [Arguments("composer-unreadable")]
    [Arguments("conditional-unsupported")]
    [Arguments("queued-status")]
    [Arguments("blocked-status")]
    public async Task C0491_RefusalKeepsTheRowPendingAndSendsNoKey(string flip)
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, TaskStatus(flip), Kind(flip), SessionStatusOf(flip), flip == "open-question");
        ApplyRunnerFlip(fx, flip);
        if (flip == "setting-disabled")
            fx.Settings.GrokMidTurnInterruptEnabled = false;
        var requestId = Guid.NewGuid();
        var service = CreateService(fx);

        if (flip == "blocked-status")
        {
            var refused = await Should.ThrowAsync<ConflictException>(() => service.RefineAsync(
                fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: requestId));
            refused.Message.ShouldContain("ANSWER");
            fx.Runner.ConditionalCalls.ShouldBeEmpty();
            AssertNoKillOrBareEscape(fx.Runner);
            await using var blocked = CreateContext();
            (await blocked.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == fx.SessionId)).ShouldBe(0);
            (await blocked.AgentTaskEvents.CountAsync(
                e => e.AgentTaskId == fx.Task.Id && e.Type == AgentTaskEventType.Refined)).ShouldBe(0);
            (await blocked.AgentTasks.SingleAsync(t => t.Id == fx.Task.Id)).Status.ShouldBe(AgentTaskStatus.Blocked);
            return;
        }

        var summary = await service.RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: requestId);

        summary.Status.ShouldBe(TaskStatus(flip));
        summary.InterruptWritten.ShouldBe(NamedRefusal(flip), flip);
        fx.Runner.ConditionalCalls.ShouldBeEmpty();
        AssertNoKillOrBareEscape(fx.Runner);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == fx.Task.Id)).Status.ShouldBe(TaskStatus(flip));
        if (flip == "queued-status")
        {
            summary.RefinementDelivered.ShouldBeNull();
            (await verify.AgentTasks.SingleAsync(t => t.Id == fx.Task.Id)).Goal.ShouldContain(Message);
            (await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == fx.SessionId)).ShouldBe(0);
            (await verify.AgentTaskEvents.CountAsync(
                e => e.AgentTaskId == fx.Task.Id && e.Type == AgentTaskEventType.Refined)).ShouldBe(1);
            return;
        }

        var row = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
        if (flip == "already-sent-at-boundary")
        {
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            summary.InterruptWritten.ShouldBe("already-sent");
            // The queue types the body, then a separate CR. A multiline body is bracketed paste.
            // Neither write is the interrupt key or a bare Esc.
            fx.Runner.RawInputs.Select(raw => raw.Input).ShouldBe(new[]
            {
                PtyInputEncoding.EncodeBody(row.Body),
                "\r",
            });
            return;
        }

        row.Status.ShouldBe(QueuedMessageStatus.Pending, flip);
        row.Body.ShouldContain(DelegationReportFormatter.TaskMarker(fx.Task.Id));
        fx.Runner.RawInputs.ShouldBeEmpty();
        if (flip == "conditional-unsupported")
            fx.Runner.RawInputs.ShouldBeEmpty("a missing capability has no raw fallback");
    }

    /// <summary>
    /// server2 runs Grok on Linux, where every composer read as unreadable. The end of a turn can be missing in the
    /// transcript, so the screen has to show the running turn too: an idle Grok gets no key.
    /// </summary>
    [Test]
    [Arguments("", "written", 1)]
    [Arguments("without-tasks", "written", 1)]
    [Arguments("draft", "refused:composer-not-empty", 0)]
    [Arguments("ended", "refused:turn-not-shown", 0)]
    public Task C2824_AShellCommandIsInterrupted(string variant, string expected, int writes) =>
        InterruptAsync(expected, writes, fx => fx.Runner.RenderedScreen = GrokScreens.LinuxShellCommand(variant));

    /// <summary>
    /// A working Grok repaints every 50 ms, so the output is often newer than the reading. The runner then writes
    /// nothing, and the server reads everything again.
    /// </summary>
    [Test]
    [Arguments(4, "written", 5)]
    [Arguments(1000, "not-confirmed:stale-observation", 10)]
    public Task C2824_ARepaintIsReadAgain(int staleWrites, string expected, int writes) =>
        InterruptAsync(expected, writes, fx => fx.Runner.StaleWrites = staleWrites);

    [Test]
    public Task C2824_AnUnreadableScreenGetsASecondLook() => InterruptAsync("written", 1, fx => fx.Runner.FailSnapshots = 1);

    /// <summary>Two Ctrl+C can end Grok. Another request sends no second one until the transcript shows the end of the turn.</summary>
    [Test]
    [Arguments("written", TranscriptKinds.TurnEnd)]
    [Arguments("unknown", TranscriptKinds.TurnEnd)]
    [Arguments("written", TranscriptKinds.SessionRestartBoundary)]
    public async Task C2824_ASecondRequestSendsNoSecondKeyIntoTheSameTurn(string firstOutcome, string end)
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, false);
        fx.Runner.ConditionalOutcomeOverride = firstOutcome;

        await AskAsync();
        (await AskAsync()).ShouldBe("refused:interrupt-unanswered");
        fx.Runner.ConditionalCalls.Count.ShouldBe(1);

        await fx.Scope.Runtime.PersistTranscriptAsync(fx.SessionId,
        [
            TurnEnd(fx.SessionId, 42, TranscriptKinds.StopReasons.Cancelled) with { Kind = end },
            UserPrompt(fx.SessionId, 43, "the next turn", DateTimeOffset.UtcNow),
        ]);
        fx.Runner.ConditionalOutcomeOverride = null;
        (await AskAsync()).ShouldBe("written", "the turn of the first key has ended");
        fx.Runner.ConditionalCalls.Count.ShouldBe(2);

        Task<string?> AskAsync() => InterruptAgainAsync(fx);
    }

    /// <summary>A turn that ended between the request and the key is not the answer to the key.</summary>
    [Test]
    public async Task C2824_ATurnThatEndedBeforeTheKeyDoesNotAnswerIt()
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, false);
        fx.Runner.NextEntries[fx.SessionId] =
        [
            TurnEnd(fx.SessionId, 42, TranscriptKinds.StopReasons.EndTurn),
            UserPrompt(fx.SessionId, 43, "the next turn", DateTimeOffset.UtcNow),
        ];

        (await InterruptAgainAsync(fx)).ShouldBe("written");
        (await InterruptAgainAsync(fx)).ShouldBe("refused:interrupt-unanswered");
        fx.Runner.ConditionalCalls.Count.ShouldBe(1);
    }

    /// <summary>
    /// The caller can go away, or the server can stop, while the key is on its way. The mark is stored before, so the
    /// next request knows of the key.
    /// </summary>
    [Test]
    [Arguments("caller-goes-away", "written")]
    [Arguments("write-is-canceled", "not-confirmed:unknown")]
    public async Task C2824_AKeyWhoseRequestBrokeOffIsRemembered(string arm, string stored)
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, false);
        using var caller = new CancellationTokenSource();
        var atTheKey = "";
        fx.Runner.OnConditional = async _ =>
        {
            atTheKey = await DetailAsync();
            await caller.CancelAsync();
            if (arm == "write-is-canceled")
                throw new OperationCanceledException();
        };

        try { await CreateService(fx).RefineAsync(fx.Task.Id, Message, caller.Token, interruptCurrentTurn: true, requestId: Guid.NewGuid()); }
        catch (OperationCanceledException) { }

        atTheKey.ShouldStartWith("[card-0491 interruptWritten=not-confirmed:unknown ");
        (await DetailAsync()).ShouldStartWith($"[card-0491 interruptWritten={stored} ");
        fx.Runner.OnConditional = null;
        (await InterruptAgainAsync(fx)).ShouldBe("refused:interrupt-unanswered");
        fx.Runner.ConditionalCalls.Count.ShouldBe(1);

        async Task<string> DetailAsync()
        {
            await using var db = CreateContext();
            return await db.AgentTaskEvents.Where(e => e.AgentTaskId == fx.Task.Id && e.Type == AgentTaskEventType.Refined)
                .Select(e => e.Detail).SingleAsync();
        }
    }

    /// <summary>The tries hold the session's queue lock, so they end together after a short time.</summary>
    [Test]
    [Arguments("the-write-hangs", "not-confirmed:unknown")]
    [Arguments("every-reading-is-stale", "not-confirmed:stale-observation")]
    public async Task C2824_TheTriesEndAfterTheirTimeLimit(string arm, string expected)
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, false);
        fx.Runner.StaleWrites = arm == "the-write-hangs" ? 0 : 1000;
        fx.Runner.OnConditional = ct => arm == "the-write-hangs"
            ? Task.Delay(Timeout.Infinite, ct) : Task.Delay(300, CancellationToken.None);

        (await InterruptAgainAsync(fx, TimeSpan.FromMilliseconds(200))).ShouldBe(expected);
        fx.Runner.ConditionalCalls.Count.ShouldBe(1);
    }

    /// <summary>The time ends while the screen is read again: no key left, so the next request may send one.</summary>
    [Test]
    public async Task C2824_ATimeLimitThatEndsBetweenTwoTriesLeavesNoKeyBehind()
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, false);
        fx.Runner.StaleWrites = 1;
        fx.Runner.OnTranscript = () => fx.Runner.ConditionalCalls.Count == 1 ? Task.Delay(600) : Task.CompletedTask;

        (await InterruptAgainAsync(fx, TimeSpan.FromMilliseconds(200))).ShouldBe("not-confirmed:stale-observation");
        fx.Runner.ConditionalCalls.Count.ShouldBe(1);
        fx.Runner.OnTranscript = null;
        (await InterruptAgainAsync(fx)).ShouldBe("written");
    }

    /// <summary>
    /// Without the runner's records the end of the running turn may be unknown here. It would be stored after the key
    /// and count as the answer to it.
    /// </summary>
    [Test]
    [Arguments("pull-fails")]
    [Arguments("runner-lost-its-records")]
    public async Task C2824_NoKeyWithoutTheRunnersTranscript(string arm)
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, false);
        var records = fx.Runner.NextEntries[fx.SessionId];
        if (arm == "pull-fails")
            fx.Runner.OnTranscript = () => throw new HttpRequestException("runner unreachable");
        else
            fx.Runner.NextEntries.Remove(fx.SessionId);

        (await InterruptAgainAsync(fx)).ShouldBe("refused:transcript-unread");
        fx.Runner.ConditionalCalls.ShouldBeEmpty();
        fx.Runner.OnTranscript = null;
        fx.Runner.NextEntries[fx.SessionId] = records;
        (await InterruptAgainAsync(fx)).ShouldBe("written");
    }

    private static async Task<string?> InterruptAgainAsync(Prepared fx, TimeSpan? limit = null) => (await CreateService(fx, limit).RefineAsync(
        fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: Guid.NewGuid())).InterruptWritten;

    private static Task InterruptAsync(string expected, int writes, Action<Prepared> arrange) =>
        InterruptAsync(expected, writes, fx => { arrange(fx); return Task.CompletedTask; });

    private static async Task InterruptAsync(string expected, int writes, Func<Prepared, Task> arrange)
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, false);
        await arrange(fx);

        var summary = await CreateService(fx).RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: Guid.NewGuid());

        summary.InterruptWritten.ShouldBe(expected);
        fx.Runner.ConditionalCalls.Count.ShouldBe(writes);
        fx.Runner.ConditionalCalls.ShouldAllBe(call => call.Request.Input == "\x03");
        await using var verify = CreateContext();
        (await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId)).Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    [Arguments("generation-mismatch")]
    [Arguments("missing")]
    [Arguments("exited")]
    [Arguments("unsupported")]
    [Arguments("unknown")]
    [Arguments("throws")]
    public async Task C0491_UncertainWriteLeavesTheRowPendingAndNeverRetries(string outcome)
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, false);
        if (outcome == "throws")
            fx.Runner.ThrowOnConditional = new HttpRequestException("conditional write failed");
        else
            fx.Runner.ConditionalOutcomeOverride = outcome;
        var requestId = Guid.NewGuid();

        var summary = await CreateService(fx).RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: requestId);

        var named = outcome == "throws" ? "unknown" : outcome;
        summary.InterruptWritten.ShouldBe($"not-confirmed:{named}", outcome);
        summary.Status.ShouldBe(AgentTaskStatus.Working);
        fx.Runner.ConditionalCalls.Count.ShouldBe(1);
        fx.Runner.KillCalls.ShouldBe(0);
        fx.Runner.GenerationStopCalls.ShouldBe(0);
        AssertNoKillOrBareEscape(fx.Runner);

        await using var verify = CreateContext();
        var row = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(0);
        (await verify.AgentTasks.SingleAsync(t => t.Id == fx.Task.Id)).Status.ShouldBe(AgentTaskStatus.Working);
    }

    [Test]
    [Arguments("after-written")]
    [Arguments("after-not-confirmed")]
    [Arguments("after-refused")]
    [Arguments("different-request-id")]
    public async Task C0491_ReplayOfTheSameRequestIsIdempotent(string arm)
    {
        using var workspace = new TempWorkspace();
        var kind = arm == "after-refused" ? AgentKind.ClaudeCode : AgentKind.Grok;
        var fx = await PrepareAsync(workspace.Path, AgentTaskStatus.Working, kind, SessionStatus.Running, false);
        if (arm == "after-not-confirmed")
            fx.Runner.ConditionalOutcomeOverride = "unknown";
        var service = CreateService(fx);
        var requestId = Guid.NewGuid();

        var first = await service.RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: requestId);
        var callsAfterFirst = fx.Runner.ConditionalCalls.Count;
        var secondId = arm == "different-request-id" ? Guid.NewGuid() : requestId;
        var second = await service.RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: secondId);

        AssertNoKillOrBareEscape(fx.Runner);
        await using var verify = CreateContext();
        var rows = await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == fx.SessionId);
        var events = await verify.AgentTaskEvents.CountAsync(
            e => e.AgentTaskId == fx.Task.Id && e.Type == AgentTaskEventType.Refined);
        if (arm == "different-request-id")
        {
            rows.ShouldBe(2);
            events.ShouldBe(2);
            second.InterruptWritten.ShouldBe("refused:interrupt-unanswered");
            fx.Runner.ConditionalCalls.Count.ShouldBe(1);
            return;
        }

        rows.ShouldBe(1);
        events.ShouldBe(1);
        fx.Runner.ConditionalCalls.Count.ShouldBe(callsAfterFirst);
        callsAfterFirst.ShouldBe(arm == "after-refused" ? 0 : 1);
        second.ShouldBe(first);
    }

    [Test]
    [Arguments("cancelled-then-prompt")]
    [Arguments("cancelled-then-head-only-prompt")]
    [Arguments("cancelled-then-no-prompt")]
    [Arguments("flush-definitive-refusal-then-retry")]
    [Arguments("flush-transport-failure-then-retry")]
    [Arguments("flush-definitive-refusal-then-report")]
    [Arguments("flush-transport-failure-then-report")]
    public async Task C0491_CancelledBoundaryKeepsWorkingFlushesTheRowAndConfirmsFromTheUserPrompt(string arm)
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(
            workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, openQuestion: false);
        var requestId = Guid.NewGuid();
        var summary = await CreateService(fx).RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: requestId);
        summary.InterruptWritten.ShouldBe("written");
        summary.RefinementDelivered.ShouldBe("pending");

        // This fixture refuses before recording any input. A lost transport reply
        // cannot establish that boundary and retains its attempt under CARD-1892.
        var refusal = arm.StartsWith("flush-definitive-refusal-", StringComparison.Ordinal);
        var transportFailure = arm.StartsWith("flush-transport-failure-", StringComparison.Ordinal);
        var report = arm.EndsWith("-then-report", StringComparison.Ordinal);
        if (refusal)
            fx.Runner.ThrowOnInputOnce = new RunnerProblemException(
                409, "Input refused before write.", "fixture_input_refused");
        else if (transportFailure)
            fx.Runner.ThrowOnInputOnce = new HttpRequestException("Input transport reply lost.");

        await IngestAsync(fx, TurnEnd(fx.SessionId, 42, TranscriptKinds.StopReasons.Cancelled));

        await using (var afterBoundary = CreateContext())
        {
            var task = await afterBoundary.AgentTasks.SingleAsync(t => t.Id == fx.Task.Id);
            task.Status.ShouldBe(AgentTaskStatus.Working, arm);
            var row = await afterBoundary.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
            (await afterBoundary.AgentTaskEvents.CountAsync(e => e.AgentTaskId == fx.Task.Id
                && (e.Type == AgentTaskEventType.Completed || e.Type == AgentTaskEventType.Failed)))
                .ShouldBe(0, arm);
            if (refusal)
            {
                row.Status.ShouldBe(QueuedMessageStatus.Pending);
                row.DeliveryAttempts.ShouldBe(1);
                fx.Runner.RawInputs.ShouldBeEmpty();
            }
            else
            {
                row.Status.ShouldBe(QueuedMessageStatus.Sent);
                row.DeliveryVerdict.ShouldBeNull();
                row.DeliveryAttempts.ShouldBe(1);
                if (transportFailure)
                    fx.Runner.RawInputs.ShouldBeEmpty();
                else
                    TypedOnce(fx, row.Body);
                fx.Runner.KillCalls.ShouldBe(0);
                fx.Runner.GenerationStopCalls.ShouldBe(0);
            }
        }

        await using var midway = CreateContext();
        var stored = await midway.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
        var now = DateTimeOffset.UtcNow;
        if (arm == "cancelled-then-prompt")
        {
            await IngestAsync(fx,
                UserPrompt(fx.SessionId, 43, stored.Body, now),
                ToolCall(fx.SessionId, 44, now));
        }
        else if (arm == "cancelled-then-head-only-prompt")
        {
            stored.Body.Length.ShouldBeGreaterThan(300);
            await IngestAsync(fx, UserPrompt(fx.SessionId, 43, stored.Body[..300], now));
        }
        else if (arm == "cancelled-then-no-prompt")
        {
            await IngestAsync(fx, ToolCall(fx.SessionId, 43, now));
        }
        else
        {
            // Sequence 41 already carries a marked report. Only a cancelled boundary
            // leaves the task open for retry. A real end must retire the input instead.
            // CARD-2825: the screen ends the turn too, because nothing is typed again while it shows a running one.
            fx.Runner.RenderedScreen = GrokScreens.LinuxEmpty();
            await IngestAsync(fx, TurnEnd(fx.SessionId, 43, report
                ? TranscriptKinds.StopReasons.EndTurn : TranscriptKinds.StopReasons.Cancelled));
        }

        await using var verify = CreateContext();
        var after = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
        if (report)
        {
            var settled = await verify.AgentTasks.SingleAsync(t => t.Id == fx.Task.Id);
            settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
            after.Status.ShouldBe(QueuedMessageStatus.Canceled);
            after.DeliveryAttempts.ShouldBe(1);
            fx.Runner.RawInputs.ShouldBeEmpty();
            return;
        }
        (await verify.AgentTasks.SingleAsync(t => t.Id == fx.Task.Id)).Status.ShouldBe(AgentTaskStatus.Working);
        if (arm == "cancelled-then-prompt")
        {
            after.Status.ShouldBe(QueuedMessageStatus.Sent);
            after.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
            MidTurnInterruptPolicy.ReadRefinementDelivered(after.DeliveryVerdict).ShouldBe("delivered");
            TypedOnce(fx, after.Body);
            fx.Runner.KillCalls.ShouldBe(0);
            fx.Runner.GenerationStopCalls.ShouldBe(0);
            (await verify.AgentTasks.SingleAsync(t => t.Id == fx.Task.Id)).Status.ShouldBe(AgentTaskStatus.Working);
            (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == fx.Task.Id
                && (e.Type == AgentTaskEventType.Completed || e.Type == AgentTaskEventType.Failed)))
                .ShouldBe(0);
        }
        else if (arm == "flush-definitive-refusal-then-retry")
        {
            after.Status.ShouldBe(QueuedMessageStatus.Sent);
            after.DeliveryVerdict.ShouldBeNull();
            TypedOnce(fx, after.Body);
        }
        else
        {
            after.Status.ShouldBe(QueuedMessageStatus.Sent);
            after.DeliveryAttempts.ShouldBe(1);
            after.DeliveryVerdict.ShouldBeNull();
            MidTurnInterruptPolicy.ReadRefinementDelivered(after.DeliveryVerdict).ShouldBe("pending");
            if (arm == "flush-transport-failure-then-retry")
            {
                // CARD-1892: an ambiguous reply is no authority to resend to composer-less Grok.
                fx.Runner.RawInputs.ShouldBeEmpty();
                await IngestAsync(fx, UserPrompt(fx.SessionId, 44, after.Body, DateTimeOffset.UtcNow));
                await using var confirmed = CreateContext();
                var delivered = await confirmed.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
                delivered.Status.ShouldBe(QueuedMessageStatus.Sent);
                delivered.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
                delivered.DeliveryAttempts.ShouldBe(1);
                MidTurnInterruptPolicy.ReadRefinementDelivered(delivered.DeliveryVerdict).ShouldBe("delivered");
                fx.Runner.RawInputs.ShouldBeEmpty();
            }
            else
                TypedOnce(fx, after.Body);
            fx.Runner.KillCalls.ShouldBe(0);
            fx.Runner.GenerationStopCalls.ShouldBe(0);
        }

        foreach (var raw in fx.Runner.RawInputs)
        {
            raw.Input.ShouldNotBe("\x03");
            raw.Input.ShouldNotBe("\x1b");
        }
    }

    /// <summary>
    /// CARD-1170. A complete UserPrompt stored by the live observe path confirms a Sent
    /// refinement. The confirm does not wait for <see cref="AgentSessionRuntime.SyncTranscriptAsync"/>.
    /// A head-only prompt stays pending.
    /// </summary>
    [Test]
    public async Task C1170_LiveUserPromptConfirmsSentRefinementWithoutASyncPump()
    {
        using var completeWorkspace = new TempWorkspace();
        var complete = await PrepareSentRefinementAsync(completeWorkspace.Path);
        await complete.Fx.Scope.Runtime.ObserveTranscriptAsync(
            UserPrompt(complete.Fx.SessionId, 43, complete.Body, DateTimeOffset.UtcNow), CancellationToken.None);
        await complete.Fx.Scope.Actions.DrainPageAsync(complete.Fx.SessionId, default);

        await using (var verify = CreateContext())
        {
            var after = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == complete.Fx.SessionId);
            after.Status.ShouldBe(QueuedMessageStatus.Sent);
            after.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
            MidTurnInterruptPolicy.ReadRefinementDelivered(after.DeliveryVerdict).ShouldBe("delivered");
            TypedOnce(complete.Fx, after.Body);
            complete.Fx.Runner.KillCalls.ShouldBe(0);
            complete.Fx.Runner.GenerationStopCalls.ShouldBe(0);
            (await verify.AgentTasks.SingleAsync(t => t.Id == complete.Fx.Task.Id)).Status.ShouldBe(AgentTaskStatus.Working);
            (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == complete.Fx.Task.Id
                && (e.Type == AgentTaskEventType.Completed || e.Type == AgentTaskEventType.Failed)))
                .ShouldBe(0);
        }

        using var headWorkspace = new TempWorkspace();
        var head = await PrepareSentRefinementAsync(headWorkspace.Path);
        head.Body.Length.ShouldBeGreaterThan(300);
        await head.Fx.Scope.Runtime.ObserveTranscriptAsync(
            UserPrompt(head.Fx.SessionId, 43, head.Body[..300], DateTimeOffset.UtcNow), CancellationToken.None);
        await head.Fx.Scope.Actions.DrainPageAsync(head.Fx.SessionId, default);

        await using var headDb = CreateContext();
        var headRow = await headDb.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == head.Fx.SessionId);
        headRow.Status.ShouldBe(QueuedMessageStatus.Sent);
        headRow.DeliveryVerdict.ShouldBeNull();
        MidTurnInterruptPolicy.ReadRefinementDelivered(headRow.DeliveryVerdict).ShouldBe("pending");
        TypedOnce(head.Fx, headRow.Body);
        head.Fx.Runner.KillCalls.ShouldBe(0);
        head.Fx.Runner.GenerationStopCalls.ShouldBe(0);
    }

    /// <summary>
    /// CARD-1188. A stored UserPrompt does not take the per-session queue lock when no Sent
    /// <c>refine:</c> row is outstanding. An ordinary Sent row with a null verdict is not one.
    /// </summary>
    [Test]
    public async Task C1188_UserPromptDoesNotWaitOnTheQueueLockWithoutASentRefinement()
    {
        using var workspace = new TempWorkspace();
        var fx = await PrepareAsync(
            workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, openQuestion: false);
        await using (var seed = CreateContext())
        {
            seed.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(),
                AgentSessionId = fx.SessionId,
                Body = "ordinary delivery still in confirm",
                Status = QueuedMessageStatus.Sent,
                Sequence = 1,
                Origin = QueuedMessageOrigin.Ui,
                ConversationKey = "channel:not-a-refinement",
                CreatedAt = DateTime.UtcNow,
                SentAt = DateTime.UtcNow,
                DeliveryAttempts = 1,
                DeliveryVerdict = null,
            });
            await seed.SaveChangesAsync();
        }

        var queue = fx.Scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>();
        var gate = queue.GetLock(fx.SessionId);
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            var observe = fx.Scope.Runtime.ObserveTranscriptAsync(
                UserPrompt(fx.SessionId, 42, "ordinary prompt", DateTimeOffset.UtcNow),
                CancellationToken.None);
            var finished = await Task.WhenAny(observe, Task.Delay(TimeSpan.FromSeconds(5)));
            finished.ShouldBe(observe, "no Sent refinement is outstanding, so the observe path must not wait on the queue lock");
            await observe;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// CARD-1188. A Sent refinement still confirms from the live UserPrompt, and that confirm
    /// waits for the queue lock instead of writing the verdict beside another holder.
    /// </summary>
    [Test]
    public async Task C1188_SentRefinementStillWaitsOnTheQueueLockBeforeConfirming()
    {
        using var workspace = new TempWorkspace();
        var prepared = await PrepareSentRefinementAsync(workspace.Path);
        var queue = prepared.Fx.Scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>();
        var gate = queue.GetLock(prepared.Fx.SessionId);
        await gate.WaitAsync(CancellationToken.None);
        var observe = prepared.Fx.Scope.Runtime.ObserveTranscriptAsync(
            UserPrompt(prepared.Fx.SessionId, 43, prepared.Body, DateTimeOffset.UtcNow),
            CancellationToken.None);
        Task? deferred = null;
        try
        {
            var finished = await Task.WhenAny(observe, Task.Delay(TimeSpan.FromSeconds(5)));
            finished.ShouldBe(observe, "durable ingestion must finish while confirmation waits on the queue lock");
            await observe;
            deferred = prepared.Fx.Scope.Actions.DrainPageAsync(prepared.Fx.SessionId, default);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                await using var pending = CreateContext();
                if (await pending.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId == prepared.Fx.SessionId && a.Phase == 2, deadline.Token))
                {
                    (await pending.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == prepared.Fx.SessionId))
                        .DeliveryVerdict.ShouldBeNull();
                    deferred.IsCompleted.ShouldBeFalse("the deferred verdict still requires the held queue lock");
                    break;
                }
                await Task.Delay(20, deadline.Token);
            }
        }
        finally
        {
            gate.Release();
            if (deferred is not null) await deferred.WaitAsync(TimeSpan.FromSeconds(15));
        }

        await observe.WaitAsync(TimeSpan.FromSeconds(15));
        await using var verify = CreateContext();
        var after = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == prepared.Fx.SessionId);
        after.Status.ShouldBe(QueuedMessageStatus.Sent);
        after.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        MidTurnInterruptPolicy.ReadRefinementDelivered(after.DeliveryVerdict).ShouldBe("delivered");
    }

    /// <summary>
    /// CARD-1169. A screen-only interrupt refinement stays Sent with a null verdict. Once the
    /// queue clock passes the interrupted-attempt age, the next boundary uses the existing
    /// recovery: a complete prompt late-confirms and a head-only prompt parks at the attempts cap
    /// with a truncation verdict. CARD-1892 holds composer-less Grok without Enter or retyping
    /// when no prompt confirms delivery, regardless of screen contents, until a complete prompt arrives.
    /// </summary>
    [Test]
    [Arguments("complete-prompt")]
    [Arguments("head-only")]
    [Arguments("no-prompt-retype")]
    [Arguments("no-prompt-enter-only")]
    public async Task C1169_AgedScreenOnlyRefinementFollowsInterruptedSentRecovery(string arm)
    {
        using var workspace = new TempWorkspace();
        var clock = new MonotonicClock();
        var supervision = RecoverySupervision();
        var fx = await PrepareAsync(
            workspace.Path, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, openQuestion: false,
            clock, supervision);
        var summary = await CreateService(fx).RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: Guid.NewGuid());
        summary.InterruptWritten.ShouldBe("written");
        summary.RefinementDelivered.ShouldBe("pending");
        await IngestAsync(fx, TurnEnd(fx.SessionId, 42, TranscriptKinds.StopReasons.Cancelled));

        string body;
        await using (var sent = CreateContext())
        {
            var row = await sent.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
            row.Status.ShouldBe(QueuedMessageStatus.Sent, arm);
            row.DeliveryVerdict.ShouldBeNull(arm);
            row.DeliveryAttempts.ShouldBe(1, arm);
            row.ConversationKey.ShouldNotBeNull().ShouldStartWith(
                MidTurnInterruptPolicy.ConversationKeyPrefix, Case.Sensitive, arm);
            row.LastDeliveryStartedAt.ShouldNotBeNull(arm);
            row.LastDeliveryBaselineSequence.ShouldNotBeNull(arm);
            body = row.Body;
            TypedOnce(fx, body);
        }

        body.Length.ShouldBeGreaterThan(300, arm);
        var age = InterruptedAttemptAge(supervision.DeliveryVerification);
        clock.Advance(age + TimeSpan.FromSeconds(1));
        await using (var aged = CreateContext())
        {
            var started = await aged.SessionQueuedMessages
                .Where(m => m.AgentSessionId == fx.SessionId)
                .Select(m => m.LastDeliveryStartedAt)
                .SingleAsync();
            started.ShouldNotBeNull(arm);
            started.Value.ShouldBeLessThanOrEqualTo(clock.GetUtcNow().UtcDateTime - age, arm);
        }

        var headOnScreen = arm == "no-prompt-enter-only";
        if (headOnScreen)
            fx.Runner.RenderedScreen = body;
        else if (arm == "no-prompt-retype") // CARD-2825: nothing is typed again while the screen shows a running turn.
            fx.Runner.RenderedScreen = GrokScreens.LinuxEmpty();
        ComposerDeliveryEvidence.HeadFragmentIsVisibleWhole(fx.Runner.RenderedScreen!, body)
            .ShouldBe(headOnScreen, arm);

        var now = clock.GetUtcNow();
        if (arm == "complete-prompt")
        {
            await IngestAsync(fx,
                UserPrompt(fx.SessionId, 43, body, now),
                TurnEnd(fx.SessionId, 44, TranscriptKinds.StopReasons.Cancelled, now));
        }
        else if (arm == "head-only")
        {
            await IngestAsync(fx,
                UserPrompt(fx.SessionId, 43, body[..300], now),
                TurnEnd(fx.SessionId, 44, TranscriptKinds.StopReasons.Cancelled, now));
        }
        else
        {
            await IngestAsync(fx, TurnEnd(fx.SessionId, 43, TranscriptKinds.StopReasons.Cancelled, now));
        }

        await using var verify = CreateContext();
        var after = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
        var task = await verify.AgentTasks.SingleAsync(t => t.Id == fx.Task.Id);
        task.Status.ShouldBe(AgentTaskStatus.Working, arm);
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == fx.Task.Id
            && (e.Type == AgentTaskEventType.Completed || e.Type == AgentTaskEventType.Failed)))
            .ShouldBe(0, arm);
        fx.Runner.KillCalls.ShouldBe(0, arm);
        fx.Runner.GenerationStopCalls.ShouldBe(0, arm);
        AssertNoKillOrBareEscape(fx.Runner);

        if (arm == "complete-prompt")
        {
            after.Status.ShouldBe(QueuedMessageStatus.Sent, arm);
            after.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed, arm);
            after.DeliveryAttempts.ShouldBe(1, arm);
            MidTurnInterruptPolicy.ReadRefinementDelivered(after.DeliveryVerdict).ShouldBe("delivered", arm);
            TypedOnce(fx, body);
            return;
        }

        if (arm == "head-only")
        {
            after.Status.ShouldBe(QueuedMessageStatus.Pending, arm);
            after.DeliveryVerdict.ShouldBe(DeliveryVerdict.Truncated, arm);
            after.DeliveryAttempts.ShouldBe(supervision.DeliveryVerification.MaxDeliveryAttempts, arm);
            MidTurnInterruptPolicy.ReadRefinementDelivered(after.DeliveryVerdict).ShouldBe("pending", arm);
            TypedOnce(fx, body);
            return;
        }

        // CARD-1892: aging and screen redraws cannot prove delivery or authorize another Input.
        after.Status.ShouldBe(QueuedMessageStatus.Sent, arm);
        after.DeliveryVerdict.ShouldBeNull(arm);
        after.DeliveryAttempts.ShouldBe(1, arm);
        MidTurnInterruptPolicy.ReadRefinementDelivered(after.DeliveryVerdict).ShouldBe("pending", arm);
        TypedOnce(fx, body); // Exactly the original body and Enter: zero further input sends.

        await IngestAsync(fx, UserPrompt(fx.SessionId, 44, body, clock.GetUtcNow()));
        await using var confirmed = CreateContext();
        var delivered = await confirmed.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
        delivered.Status.ShouldBe(QueuedMessageStatus.Sent, arm);
        delivered.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed, arm);
        delivered.DeliveryAttempts.ShouldBe(1, arm);
        MidTurnInterruptPolicy.ReadRefinementDelivered(delivered.DeliveryVerdict).ShouldBe("delivered", arm);
        TypedOnce(fx, body);
        fx.Runner.KillCalls.ShouldBe(0, arm);
        fx.Runner.GenerationStopCalls.ShouldBe(0, arm);
        AssertNoKillOrBareEscape(fx.Runner);
    }

    private static SupervisionSettings RecoverySupervision()
    {
        var supervision = new SupervisionSettings();
        var verification = supervision.DeliveryVerification;
        // The production sum of these three fields is the 80s floor. This fixture shortens the
        // confirm wait; the test still advances the queue clock past the same sum.
        verification.TranscriptConfirmTimeoutSeconds = 1;
        verification.PostFailureConfirmGraceSeconds = 0;
        verification.UnobservableBaselineConfirmClockToleranceSeconds = 1;
        verification.PollIntervalMs = 50;
        verification.ReEnterIntervalSeconds = 30;
        verification.PostEvidenceSettleMs = 0;
        return supervision;
    }

    private static TimeSpan InterruptedAttemptAge(DeliveryVerificationSettings verification) =>
        TimeSpan.FromSeconds(
            Math.Max(0, verification.TranscriptConfirmTimeoutSeconds)
            + Math.Max(0, verification.PostFailureConfirmGraceSeconds)
            + Math.Max(0, verification.UnobservableBaselineConfirmClockToleranceSeconds));

    private static async Task<(Prepared Fx, string Body)> PrepareSentRefinementAsync(string workingDirectory)
    {
        var fx = await PrepareAsync(
            workingDirectory, AgentTaskStatus.Working, AgentKind.Grok, SessionStatus.Running, openQuestion: false);
        var summary = await CreateService(fx).RefineAsync(
            fx.Task.Id, Message, CancellationToken.None, interruptCurrentTurn: true, requestId: Guid.NewGuid());
        summary.InterruptWritten.ShouldBe("written");
        summary.RefinementDelivered.ShouldBe("pending");
        await IngestAsync(fx, TurnEnd(fx.SessionId, 42, TranscriptKinds.StopReasons.Cancelled));
        await fx.Scope.Actions.DrainPageAsync(fx.SessionId, CancellationToken.None);
        await using var db = CreateContext();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fx.SessionId);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBeNull();
        return (fx, row.Body);
    }

    private static void TypedOnce(Prepared fx, string body) =>
        fx.Runner.RawInputs.Select(raw => raw.Input).ShouldBe(new[]
        {
            PtyInputEncoding.EncodeBody(body),
            "\r",
        });

    private static async Task IngestAsync(Prepared fx, params SessionRunnerTranscriptEvent[] entries)
    {
        fx.Runner.NextEntries[fx.SessionId] = entries;
        fx.Runner.LastSequence = entries.Max(e => e.Sequence);
        await fx.Scope.Runtime.SyncTranscriptAsync(fx.SessionId, CancellationToken.None);
        await fx.Scope.Actions.DrainPageAsync(fx.SessionId, CancellationToken.None);
    }

    private static void AssertNoKillOrBareEscape(RecordingInterruptRunner runner)
    {
        runner.KillCalls.ShouldBe(0);
        runner.GenerationStopCalls.ShouldBe(0);
        foreach (var raw in runner.RawInputs)
        {
            raw.Input.ShouldNotBe("\x03");
            raw.Input.ShouldNotBe("\x1b");
        }
    }

    private static AgentTaskStatus TaskStatus(string flip) => flip switch
    {
        "queued-status" => AgentTaskStatus.Queued,
        "blocked-status" => AgentTaskStatus.Blocked,
        _ => AgentTaskStatus.Working,
    };

    private static AgentKind Kind(string flip) =>
        flip == "kind-claude" ? AgentKind.ClaudeCode : AgentKind.Grok;

    private static SessionStatus SessionStatusOf(string flip) =>
        flip == "session-stopping" ? SessionStatus.Stopping : SessionStatus.Running;

    private static string NamedRefusal(string flip) => flip switch
    {
        "setting-disabled" => "refused:disabled",
        "kind-claude" => "refused:kind-not-grok",
        "session-stopping" => "refused:session-not-running",
        "runner-missing" => "refused:runner-missing",
        "runner-exited" => "refused:runner-exited",
        "generation-mismatch" => "refused:generation-mismatch",
        "generation-unproven" => "refused:generation-unproven",
        "already-sent-at-boundary" => "already-sent",
        "open-question" => "refused:question-open",
        "composer-draft" => "refused:composer-not-empty",
        "composer-unreadable" => "refused:composer-unreadable",
        "conditional-unsupported" => "refused:conditional-input-unsupported",
        "queued-status" => "refused:task-status",
        _ => throw new ArgumentOutOfRangeException(nameof(flip), flip, "unmapped refusal"),
    };

    private static void ApplyRunnerFlip(Prepared fx, string flip)
    {
        switch (flip)
        {
            case "runner-missing":
                fx.Runner.ThrowOnGet = new NotFoundException(nameof(AgentSession), fx.SessionId);
                break;
            case "runner-exited":
                fx.Runner.SessionStatusText = "Exited";
                break;
            case "generation-mismatch":
                fx.Runner.AcceptedStartedAt = fx.Started.AddHours(-1);
                fx.Runner.SnapshotAcceptedStartedAt = fx.Started.AddHours(-1);
                break;
            case "generation-unproven":
                fx.Runner.AcceptedStartedAt = null;
                fx.Runner.SnapshotAcceptedStartedAt = null;
                break;
            case "already-sent-at-boundary":
                fx.Runner.NextEntries[fx.SessionId] = [TurnEnd(fx.SessionId)];
                break;
            case "composer-draft":
                fx.Runner.RenderedScreen = Draft(fx.Runner.RenderedScreen!);
                break;
            case "composer-unreadable":
                fx.Runner.ThrowOnSnapshot = true;
                break;
            case "conditional-unsupported":
                fx.Runner.AdvertiseConditional = false;
                break;
        }
    }

    private static string Draft(string screen)
    {
        const string needle = "\u2502 >";
        var index = screen.IndexOf(needle, StringComparison.Ordinal);
        index.ShouldBeGreaterThanOrEqualTo(0, "the fixture has a composer box row");
        return screen[..index] + needle + " GK-DRAFT" + screen[(index + needle.Length)..];
    }

    private static SessionRunnerTranscriptEvent TurnEnd(Guid sessionId) =>
        TurnEnd(sessionId, 42, TranscriptKinds.StopReasons.EndTurn);

    private static SessionRunnerTranscriptEvent TurnEnd(Guid sessionId, long sequence, string stopReason) =>
        TurnEnd(sessionId, sequence, stopReason, DateTimeOffset.UtcNow);

    private static SessionRunnerTranscriptEvent TurnEnd(
        Guid sessionId, long sequence, string stopReason, DateTimeOffset now) =>
        new(sessionId, sequence, TranscriptKinds.TurnEnd, Guid.NewGuid().ToString("D"),
            null, now, "system", null, null, null, null, null, stopReason);

    private static SessionRunnerTranscriptEvent UserPrompt(
        Guid sessionId, long sequence, string text, DateTimeOffset now) =>
        new(sessionId, sequence, TranscriptKinds.UserPrompt, Guid.NewGuid().ToString("D"),
            null, now, "user", text, null, null, null, null, null);

    private static SessionRunnerTranscriptEvent ToolCall(Guid sessionId, long sequence, DateTimeOffset now) =>
        new(sessionId, sequence, TranscriptKinds.ToolCall, Guid.NewGuid().ToString("D"),
            null, now, "assistant", null, "run_terminal_command", "{}", "tool-2", false, null);

    private static async Task<Prepared> PrepareAsync(
        string workingDirectory, AgentTaskStatus status, AgentKind kind, SessionStatus sessionStatus, bool openQuestion,
        TimeProvider? clock = null, SupervisionSettings? supervision = null)
    {
        var runner = new RecordingInterruptRunner();
        var settings = new DelegationSettings();
        clock ??= TimeProvider.System;
        var scope = new ScopeFactory(runner, clock, supervision);
        var (task, sessionId, started) = await SeedTaskAsync(workingDirectory, status, kind, sessionStatus);
        if (status != AgentTaskStatus.Queued)
            await SeedWorkingAsync(scope.Runtime, runner, sessionId, task.Id, openQuestion);
        runner.SessionId = sessionId;
        runner.AcceptedStartedAt = started;
        runner.SnapshotAcceptedStartedAt = started;
        runner.LastSequence = 41;
        runner.RenderedScreen = GrokScreens.Working();
        return new Prepared(scope, runner, settings, task, sessionId, started, clock);
    }

    private static AgentTaskReplyService CreateService(Prepared fx, TimeSpan? interruptLimit = null) =>
        new AgentTaskReplyService(
            fx.Scope,
            Options.Create(fx.Settings),
            new MockEventBus(),
            TimeProvider.System,
            NullLogger<AgentTaskReplyService>.Instance)
        { InterruptLimit = interruptLimit ?? TimeSpan.FromSeconds(10) };

    private static async Task<(AgentTask Task, Guid SessionId, DateTime Started)> SeedTaskAsync(
        string workingDirectory, AgentTaskStatus status, AgentKind kind, SessionStatus sessionStatus)
    {
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "Seeded delegate",
            Goal = "Do the thing.",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Docs,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = workingDirectory,
            AgentSessionId = status == AgentTaskStatus.Queued ? null : sessionId,
            Status = status,
            CreatedAt = now,
            DispatchedAt = status == AgentTaskStatus.Queued ? null : now,
        };

        await using var db = CreateContext();
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            CardId = null,
            DefinitionName = "fake",
            AgentKind = kind,
            Status = sessionStatus,
            Cwd = workingDirectory,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        var started = await db.AgentSessions.Where(s => s.Id == sessionId).Select(s => s.StartedAt).SingleAsync();
        return (task, sessionId, started);
    }

    private static async Task SeedWorkingAsync(
        AgentSessionRuntime runtime, RecordingInterruptRunner runner, Guid sessionId, Guid taskId, bool openQuestion)
    {
        var now = DateTimeOffset.UtcNow;
        if (openQuestion)
        {
            await StoreAsync(
            [
                new SessionRunnerTranscriptEvent(
                    sessionId, 40, TranscriptKinds.UserPrompt, Guid.NewGuid().ToString("D"),
                    null, now, "user", "Do the thing.", null, null, null, null, null),
                new SessionRunnerTranscriptEvent(
                    sessionId, 41, TranscriptKinds.ToolCall, Guid.NewGuid().ToString("D"),
                    null, now, "assistant", null, GrokQuestionTool.AskUserQuestionName, "{}", "q-1", false, null),
            ]);
            return;
        }

        // Marked prompt plus a settleable assistant line, still sequence 41, so a cancelled
        // boundary that was wrongly treated as a report would finish the task.
        await StoreAsync(
        [
            new SessionRunnerTranscriptEvent(
                sessionId, 40, TranscriptKinds.UserPrompt, Guid.NewGuid().ToString("D"),
                null, now, "user", DelegationReportFormatter.TaskMarker(taskId) + "\n\nDo the thing.",
                null, null, null, null, null),
            new SessionRunnerTranscriptEvent(
                sessionId, 41, TranscriptKinds.AssistantText, Guid.NewGuid().ToString("D"),
                null, now, "assistant", "Working.\n" + DelegationReportFormatter.ReportToken(taskId, "done"),
                null, null, null, null, null),
        ]);

        async Task StoreAsync(IReadOnlyList<SessionRunnerTranscriptEvent> entries)
        {
            await runtime.PersistTranscriptAsync(sessionId, entries);
            runner.NextEntries[sessionId] = entries;
        }
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private sealed record Prepared(
        ScopeFactory Scope,
        RecordingInterruptRunner Runner,
        DelegationSettings Settings,
        AgentTask Task,
        Guid SessionId,
        DateTime Started,
        TimeProvider Clock);

    /// <summary>Real timers, with <see cref="GetUtcNow"/> moved only by <see cref="Advance"/>.</summary>
    private sealed class MonotonicClock : TimeProvider
    {
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delta));
            _offset += delta;
        }
    }

    private sealed class ScopeFactory : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        private readonly ServiceProvider _provider;
        public AgentSessionRuntime Runtime => _provider.GetRequiredService<AgentSessionRuntime>();
        public SessionRuntimeActionCoordinator Actions => _provider.GetRequiredService<SessionRuntimeActionCoordinator>();

        public ScopeFactory(RecordingInterruptRunner runner, TimeProvider clock, SupervisionSettings? supervision = null)
        {
            supervision ??= new SupervisionSettings();
            supervision.DeliveryVerification.Enabled = false;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseNpgsql(TestDbFixture.ConnectionString));
            services.AddSingleton<IEventBus, MockEventBus>();
            services.AddSingleton(Options.Create(supervision));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(new DelegationSettings { FinalMessageGraceSeconds = 0 }));
            services.AddSingleton(clock);
            services.AddSingleton(Options.Create(new SessionStateSettings()));
            services.AddSingleton<SessionStateCommandMetrics>();
            services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
            services.AddSingleton<SessionStateStore>();
            services.TryAddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddSingleton<SessionRuntimeActionCoordinator>();
            services.AddSingleton<ISessionRunnerClient>(runner);
            services.AddSingleton<AgentSessionRuntime>();
            services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.AddSingleton<SessionMessageQueueService>();
            services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
            services.AddSingleton<AgentTaskReplyService>();
            services.AddSingleton<IDelegateSessionStopper>(new RecordingSessionStopper());
            services.AddSingleton<DelegationWorkspaceResolver>();
            services.AddDelegationWorktreeGraph(new GitSettings
            {
                WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-c0491-wt"),
            });
            services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
            services.TryAddScoped<IGrokRulesStore, GrokRulesStore>();
            services.AddScoped<AgentTaskService>();
            _provider = services.BuildServiceProvider();
        }

        public IServiceScope CreateScope() => this;
        public IServiceProvider ServiceProvider => _provider;
        public object? GetService(Type serviceType) => _provider.GetService(serviceType);
        public void Dispose() { }
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-c0491-").FullName;
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}
