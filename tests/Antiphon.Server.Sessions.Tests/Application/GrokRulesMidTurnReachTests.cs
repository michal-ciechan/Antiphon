using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Grok compacts in the middle of a turn. The rules read that follows waits for the end of that turn, and until then the
/// session is closed to everybody. Observed on 2026-12-28 for more than 50 minutes.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public sealed class GrokRulesMidTurnReachTests
{
    [Test]
    public async Task Warm_dispatch_waits_for_the_uncommitted_recovery_brief_and_reuses_it()
    {
        var pause = new BeforeRecoveryInsert();
        await using var h = await CreateGrokAsync(pause);
        await using var scope = h.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        var task = LongTask(h);
        task.AgentKind = AgentKind.Grok;
        task.Status = AgentTaskStatus.Dispatched;
        task.DispatchedAt = h.Now;
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        await h.MarkWorkingAsync(); // Keep the witness about the insert, before any delivery.

        // Independent queue gates, as on two servers. Start warm dispatch only once recovery
        // has decided to insert, and let it either finish or reach the actual Postgres lock.
        var other = ActivatorUtilities.CreateInstance<SessionMessageQueueService>(h.Provider, h.Clock);
        using var deadline = new CancellationTokenSource(CapacityLockProbe.Deadline);
        var ct = deadline.Token;
        await db.Database.OpenConnectionAsync(ct);
        var holder = ((Npgsql.NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
        Task<SessionMessageQueueService.DispatchBriefEnsureResult>? warm = null;
        int? waiter = null;
        pause.OnInsert = async () =>
        {
            warm = other.EnsureDispatchBriefAsync(
                new(task.Id, task.Attempt, h.SessionId, task.DispatchedAt.Value, session.StartedAt), ct);
            while (!warm.IsCompleted && (waiter = await CapacityLockProbe.BlockedByAsync(h.ConnectionString, holder, ct)) is null)
                await Task.Delay(10, ct);
        };
        try
        {
            await Rules(h).QueueLaunchBriefAsync(new GrokRulesStore(db), new EfUnitOfWork(db), session, h.Queue, ct);
        }
        finally
        {
            if (warm is not null) await warm;
        }

        var briefs = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == h.SessionId && m.Origin == QueuedMessageOrigin.Delegation).ToListAsync(ct);
        var brief = briefs.ShouldHaveSingleItem();
        brief.SourceTaskId.ShouldBe(task.Id);
        brief.Body.ShouldContain(DelegationReportFormatter.TaskMarker(task.Id));
        waiter.ShouldNotBeNull("the second connection must wait for recovery's transaction");
        var result = await warm.ShouldNotBeNull();
        result.Kind.ShouldBe(DispatchBriefKind.Reuse);
        result.MessageId.ShouldBe(brief.Id);
    }

    private sealed class BeforeRecoveryInsert : SaveChangesInterceptor
    {
        public Func<Task>? OnInsert { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (OnInsert is { } run && eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>()
                .Any(e => e.State == EntityState.Added && e.Entity.SourceTaskId is not null))
                await run();
            return result;
        }
    }

    [Test]
    public async Task Recovery_keeps_the_one_brief_written_by_warm_dispatch()
    {
        await using var h = await CreateGrokAsync();
        await using var db = BridgeQueueHarness.CreateContext();
        var started = await db.AgentSessions.Where(s => s.Id == h.SessionId).Select(s => s.StartedAt).SingleAsync();
        var task = LongTask(h);
        task.AgentKind = AgentKind.Grok;
        task.Status = AgentTaskStatus.Dispatched;
        task.DispatchedAt = h.Now;
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        var warm = await h.Queue.EnsureDispatchBriefAsync(
            new(task.Id, task.Attempt, h.SessionId, task.DispatchedAt.Value, started), CancellationToken.None);
        warm.Inserted.ShouldBeTrue();
        var briefs = db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == h.SessionId && m.Origin == QueuedMessageOrigin.Delegation);
        var original = await briefs.SingleAsync();
        original.ExecutionTaskId.ShouldBe(task.Id);
        original.SourceTaskId.ShouldBeNull();
        task.Status = AgentTaskStatus.Working;
        await db.SaveChangesAsync();

        await Rules(h).RecoverSessionAsync(h.SessionId, CancellationToken.None);

        (await briefs.Select(m => m.Id).ToListAsync()).ShouldBe([original.Id]);
        h.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldContain(DelegationReportFormatter.TaskMarker(task.Id));
    }

    [Test]
    public async Task Recovery_ignores_the_previous_attempt_and_keeps_its_own_current_brief()
    {
        await using var h = await CreateGrokAsync();
        await using var db = BridgeQueueHarness.CreateContext();
        var task = LongTask(h);
        task.AgentKind = AgentKind.Grok;
        task.Status = AgentTaskStatus.Dispatched;
        task.Attempt = 2;
        task.DispatchedAt = h.Now;
        db.AgentTasks.Add(task);
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        db.SessionQueuedMessages.Add(new()
        {
            Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 2, Origin = QueuedMessageOrigin.Delegation,
            SourceTaskId = task.Id, CreatedAt = task.DispatchedAt.Value.AddMinutes(-1),
            Body = marker + " earlier brief", Status = QueuedMessageStatus.Sent, DeliveryVerdict = DeliveryVerdict.Delivered,
        });
        await db.SaveChangesAsync();

        await Rules(h).RecoverSessionAsync(h.SessionId, CancellationToken.None);
        await Rules(h).RecoverSessionAsync(h.SessionId, CancellationToken.None);

        var current = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId
            && m.Origin == QueuedMessageOrigin.Delegation && m.Sequence > 2).ToListAsync();
        var brief = current.ShouldHaveSingleItem();
        brief.Body.ShouldContain(marker);
        var submitted = h.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        PromptSubmissionMatch.IsCompleteIn(brief.Body, submitted).ShouldBeTrue();
        var spill = DispatchBriefEvidence.AbsoluteSpillPath(brief.Body);
        var payload = spill is null ? submitted : await File.ReadAllTextAsync(spill);
        payload.ShouldContain(task.Goal);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_rules_read_that_a_long_turn_holds_back_is_reported_once(bool isTask)
    {
        await using var h = await CreateGrokAsync();
        await using var db = BridgeQueueHarness.CreateContext();
        var task = LongTask(h);
        if (isTask)
        {
            var older = LongTask(h);
            older.DispatchedAt = older.DispatchedAt!.Value.AddMinutes(-1);
            db.AgentTasks.AddRange(older, task);
            await db.SaveChangesAsync();
        }
        await CompactInTurnAsync(h);
        var queued = await h.SeedPendingMessageAsync("stop, the branch is wrong");
        await WaitAsync(9);
        (await IncidentsAsync()).ShouldBeEmpty("a short wait is ordinary");

        await WaitAsync(55);
        await h.Queue.FlushIfIdleAsync(h.SessionId, CancellationToken.None);
        // Another compaction in the same turn joins the read that already waits.
        await h.InsertTranscriptEntryAsync(TranscriptKinds.CompactBoundary, "Context compacted (auto)");
        await WaitAsync(56);

        foreach (var send in new Func<Task>[]
        {
            () => h.Queue.EnqueueAsync(h.SessionId, "stop", MessageSendMode.Now, CancellationToken.None),
            () => h.Queue.SendNowAsync(h.SessionId, queued, CancellationToken.None),
        })
        {
            var refusal = await Should.ThrowAsync<ConflictException>(send);
            refusal.Code.ShouldBe("grok_rules_initialization_pending");
            refusal.Message.ShouldContain("sent to the queue");
            if (isTask)
                refusal.Message.ShouldContain($"delegate refine {DelegationReportFormatter.Short(task.Id)} \"<message>\" --interrupt");
            else
                refusal.Message.ShouldContain($"delegate refine --session {h.SessionId} \"<message>\" --interrupt");
            refusal.Message.ShouldNotContain("retained", customMessage: "a message sent now is not stored");
        }
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        var read = await db.SessionQueuedMessages.AsNoTracking()
            .SingleAsync(m => m.AgentSessionId == h.SessionId && m.RulesBoundarySequence != null && m.RulesCoveredByMessageId == null);
        read.Status.ShouldBe(QueuedMessageStatus.Pending);
        read.RulesDeadlineAt.ShouldBeNull("its time limit starts only when it is typed");

        var report = (await IncidentsAsync()).ShouldHaveSingleItem("one report for one wait");
        report.Id.ShouldBe(read.Id);
        report.Severity.ShouldBe(AlertSeverity.Error, "the attention list shows errors only");
        if (isTask)
            report.Message.ShouldContain($"delegate refine {DelegationReportFormatter.Short(task.Id)} \"<message>\" --interrupt");
        else
            report.Message.ShouldContain($"delegate refine --session {h.SessionId} \"<message>\" --interrupt");

        (await ShownAsync(h)).ShouldBe(1);

        // The read is done, and so is its report. The next compaction starts a wait of its own.
        await db.SessionQueuedMessages.Where(m => m.Id == read.Id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Status, QueuedMessageStatus.Sent)
            .SetProperty(m => m.RulesAcknowledgedAt, DateTime.UtcNow));
        (await ShownAsync(h)).ShouldBe(0, "the attention list keeps other errors for 24 hours");
        await CompactInTurnAsync(h);
        await WaitAsync(11);
        (await IncidentsAsync()).Count.ShouldBe(2);
        (await ShownAsync(h)).ShouldBe(1);

        async Task WaitAsync(int minutes)
        {
            await AgeReadAsync(h, minutes);
            await Rules(h).ReconcileAsync(h.SessionId, CancellationToken.None);
        }

        Task<List<AgentIncident>> IncidentsAsync() =>
            db.AgentIncidents.AsNoTracking().Where(i => i.SessionId == h.SessionId).ToListAsync();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task While_a_question_is_open_the_answer_is_the_way_out(bool isTask)
    {
        await using var h = await CreateGrokAsync();
        await using var db = BridgeQueueHarness.CreateContext();
        var task = LongTask(h);
        if (isTask)
        {
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
        }
        await CompactInTurnAsync(h);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.ToolCall,
            toolName: GrokQuestionTool.AskUserQuestionName, toolUseId: "q-1");
        await AgeReadAsync(h, 11);

        await Rules(h).ReconcileAsync(h.SessionId, CancellationToken.None);

        var report = await db.AgentIncidents.AsNoTracking().SingleAsync(i => i.SessionId == h.SessionId);
        foreach (var text in new[] { report.Message, await RefuseAsync(h) })
        {
            text.ShouldContain("waits for an answer");
            text.ShouldNotContain("--interrupt", customMessage: "an open question refuses the interrupt");
            if (isTask)
                text.ShouldContain($"delegate reply {DelegationReportFormatter.Short(task.Id)} \"<answer>\"");
            else
                text.ShouldNotContain("delegate");
        }
    }

    [Test]
    public async Task A_refusal_while_the_rules_read_runs_says_to_wait()
    {
        await using var h = await CreateGrokAsync();
        await using var db = BridgeQueueHarness.CreateContext();
        db.AgentTasks.Add(LongTask(h));
        await db.SaveChangesAsync();
        await CompactInTurnAsync(h);
        await h.MarkIdleAsync();
        await h.Queue.FlushIfIdleAsync(h.SessionId, CancellationToken.None);
        h.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldStartWith("[antiphon-grok-rules:");
        await h.MarkWorkingAsync();

        var text = await RefuseAsync(h);

        text.ShouldContain("The read runs now and takes at most 8 more minutes.");
        text.ShouldNotContain("--interrupt", customMessage: "the interrupt would cancel the read");
    }

    [Test]
    public async Task Without_a_running_turn_nobody_waits_for_one()
    {
        await using var h = await CreateGrokAsync();
        await CompactInTurnAsync(h);
        await h.MarkIdleAsync();
        await AgeReadAsync(h, 40);

        await Rules(h).ReconcileAsync(h.SessionId, CancellationToken.None);

        await using var db = BridgeQueueHarness.CreateContext();
        (await db.AgentIncidents.CountAsync(i => i.SessionId == h.SessionId)).ShouldBe(0, "the read is typed at once");
        (await RefuseAsync(h)).ShouldNotContain("running turn");
    }

    [Test]
    public async Task A_canceled_rules_read_promises_no_delivery()
    {
        await using var h = await CreateGrokAsync();
        await CompactInTurnAsync(h);
        await using var db = BridgeQueueHarness.CreateContext();
        var read = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId && m.RulesBoundarySequence != null);
        await h.Queue.CancelAsync(h.SessionId, read.Id, CancellationToken.None);

        var text = await RefuseAsync(h);

        text.ShouldContain("Only a new launch of the session helps");
        text.ShouldNotContain("goes out after");
    }

    [Test]
    public async Task An_answer_to_an_open_question_arrives_although_a_rules_read_is_due()
    {
        await using var h = await CreateGrokAsync();
        await CompactInTurnAsync(h);
        // The turn cannot end before the answer, and the rules read cannot start before the end of the turn.
        var question = await h.InsertTranscriptEntryAsync(TranscriptKinds.ToolCall,
            toolName: GrokQuestionTool.AskUserQuestionName, toolUseId: "q-1");

        await h.Queue.EnqueueDeliveringNowAsync(h.SessionId, "Use the second branch", CancellationToken.None,
            QueuedMessageOrigin.Delegation, new ExpectedOpenQuestion(h.SessionId, question, "q-1"));

        h.Adapter.SubmittedBodies.ShouldBe(["Use the second branch"]);
    }

    [Test]
    public async Task A_compaction_in_a_turn_keeps_the_deadlines_of_the_task()
    {
        await using var h = await CreateGrokAsync();
        await using var db = BridgeQueueHarness.CreateContext();
        var task = LongTask(h);
        (await EvaluateAsync()).ShouldBe(true, "300 minutes are above the ceiling of the role");

        await CompactInTurnAsync(h);

        (await EvaluateAsync()).ShouldBe(true, "the compaction does not make the turn shorter");

        async Task<bool?> EvaluateAsync() => (await TaskDeadlinePolicy.EvaluateAsync(
            new TaskDeadlineStore(db), task, DateTime.UtcNow, new DelegationSettings(), CancellationToken.None))?.Breached;
    }

    [Test]
    public async Task Without_the_rules_barrier_a_queued_message_still_waits_for_the_end_of_the_turn()
    {
        await using var h = await CreateGrokAsync();
        await h.MarkWorkingAsync();
        var queued = await h.SeedPendingMessageAsync("stop, the branch is wrong");

        (await Should.ThrowAsync<ConflictException>(() => h.Queue.SendNowAsync(h.SessionId, queued, CancellationToken.None)))
            .Message.ShouldContain("Grok cannot safely take input while working");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    private static GrokRulesRefreshService Rules(BridgeQueueHarness h) => h.Provider.GetRequiredService<GrokRulesRefreshService>();

    /// <summary>A running Grok session that has read its rules at the start.</summary>
    private static async Task<BridgeQueueHarness> CreateGrokAsync(SaveChangesInterceptor? interceptor = null)
    {
        var h = await BridgeQueueHarness.CreateAsync(new()
        {
            ConfigureDbContext = interceptor is null ? null : options => options.AddInterceptors(interceptor),
            ConfigureServices = services =>
            {
                services.AddOptions<GrokRulesSettings>();
                services.AddSingleton<GrokRulesRefreshService>();
            },
        });
        var bytes = Encoding.UTF8.GetBytes("rules");
        var receipt = new GrokRulesReceipt($"/runner/instructions/grok/{h.SessionId:N}/rules.md",
            GrokRulesTransport.Hash(bytes), bytes.Length, 1, Guid.NewGuid());
        await using var db = BridgeQueueHarness.CreateContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.StandingAgentId, h.AgentId)
            .SetProperty(x => x.AgentKind, AgentKind.Grok)
            .SetProperty(x => x.GrokRulesGeneration, receipt.Generation)
            .SetProperty(x => x.GrokRulesExpectedSha256, receipt.Sha256)
            .SetProperty(x => x.GrokRulesExpectedByteCount, receipt.ByteCount)
            .SetProperty(x => x.GrokRulesReceiptJson, JsonSerializer.Serialize(receipt, (JsonSerializerOptions?)null))
            .SetProperty(x => x.GrokRulesState, GrokRulesState.Pending));
        await Rules(h).ReconcileAsync(h.SessionId, CancellationToken.None);
        await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.RulesAcknowledgedAt, DateTime.UtcNow)
            .SetProperty(m => m.Status, QueuedMessageStatus.Sent)
            .SetProperty(m => m.DeliveryVerdict, DeliveryVerdict.Delivered));
        await Rules(h).ReconcileAsync(h.SessionId, CancellationToken.None);
        (await StateAsync(h)).ShouldBe(GrokRulesState.Ready);
        return h;
    }

    private static async Task AgeReadAsync(BridgeQueueHarness h, int minutes)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId && m.RulesBoundarySequence != null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, DateTime.UtcNow.AddMinutes(-minutes)));
    }

    private static async Task<string> RefuseAsync(BridgeQueueHarness h)
    {
        var refusal = await Should.ThrowAsync<ConflictException>(
            () => h.Queue.EnqueueAsync(h.SessionId, "stop", MessageSendMode.Now, CancellationToken.None));
        refusal.Code.ShouldBe("grok_rules_initialization_pending");
        return refusal.Message;
    }

    private static async Task<int> ShownAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return (await new AttentionStore(db).ListRecentCriticalIncidentsAsync(DateTime.UtcNow.AddHours(-24), CancellationToken.None))
            .Count(i => i.SessionId == h.SessionId);
    }

    private static AgentTask LongTask(BridgeQueueHarness h)
    {
        var id = Guid.NewGuid();
        return new AgentTask
        {
            Id = id, RootTaskId = id, Title = "Long turn", Goal = "Do the thing.", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code, ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Shared,
            WorkingDirectory = h.TempRoot, AgentSessionId = h.SessionId, Status = AgentTaskStatus.Working,
            CreatedAt = DateTime.UtcNow.AddMinutes(-300), DispatchedAt = DateTime.UtcNow.AddMinutes(-300),
        };
    }

    private static async Task CompactInTurnAsync(BridgeQueueHarness h)
    {
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "a long task");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.CompactBoundary, "Context compacted (auto)");
        await h.MarkWorkingAsync();
        await Rules(h).ReconcileAsync(h.SessionId, CancellationToken.None);
        (await StateAsync(h)).ShouldBe(GrokRulesState.Pending);
    }

    private static async Task<GrokRulesState> StateAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.AgentSessions.Where(s => s.Id == h.SessionId).Select(s => s.GrokRulesState).SingleAsync();
    }
}
