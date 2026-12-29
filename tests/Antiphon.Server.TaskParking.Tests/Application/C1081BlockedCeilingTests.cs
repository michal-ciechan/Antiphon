using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.TaskSupervisionReceiptTests;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class C1081BlockedCeilingTests
{
    private const string Answer = "Use the published branch";
    private const string PauseTag = "TaskDeadline.BlockedIntervals";
    private static DateTime Now(TaskCeilingHarness h) => h.Clock.GetUtcNow().UtcDateTime;
    private static DelegationSettings Settings(TaskCeilingHarness h) =>
        h.Services.GetRequiredService<IOptions<DelegationSettings>>().Value;

    private static AgentTaskEvent Add(AppDbContext db, AgentTask task, DateTime at, AgentTaskEventType type,
        string detail = "Delegate asked: Proceed?", Guid? id = null)
    {
        var ev = new AgentTaskEvent { Id = id ?? Guid.NewGuid(), AgentTaskId = task.Id, Type = type, At = at, Detail = detail };
        db.AgentTaskEvents.Add(ev);
        return ev;
    }

    private static void Pair(AppDbContext db, AgentTask task, int start, int minutes)
    {
        var at = task.DispatchedAt!.Value.AddMinutes(start);
        Add(db, task, at, AgentTaskEventType.Blocked);
        task.RepliedAt = at.AddMinutes(minutes);
        task.RepliedAtSequence = 1;
        Add(db, task, task.RepliedAt.Value, AgentTaskEventType.Replied, BlockedQuestion.RepliedEventDetail(AnswerOrigin.Web, 1, Answer));
    }

    private static async Task Pause(TaskCeilingHarness h, int minutes)
    {
        await using var db = h.Context();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == h.TaskId);
        Pair(db, task, 20, minutes);
        await db.SaveChangesAsync();
    }

    private static DelegateCheckProbe Probe(AppDbContext db, TaskCeilingHarness h) =>
        new(new DelegateCheckProbeStore(db), new RecordingGitWorkspaceService { OverrideRun = _ => (1, "", "no repo") },
            h.Clock, Options.Create(new SupervisionSettings()), Options.Create(Settings(h)));

    private static async Task<TaskDeadlinePolicy.Verdict?> Evaluate(TaskCeilingHarness h, AgentTask task, DateTime at)
    {
        await using var db = h.Context();
        return await TaskDeadlinePolicy.EvaluateAsync(new TaskDeadlineStore(db), task, at, Settings(h), default);
    }

    private static Task<AgentTaskDetailDto> Detail(TaskCeilingHarness h) =>
        C1081BlockedProjectionTests.Detail(h.ConnectionString, h.TaskId, h.Clock);

    private static async Task<AttentionItemDto> Overdue(TaskCeilingHarness h)
    {
        await using var db = h.Context();
        var feed = await C1081BlockedProjectionTests.Attention(db, h.Clock, Settings(h)).GetAsync(default, false);
        return feed.Items.Where(i => i.TaskId == h.TaskId && i.Kind == AttentionKind.Overdue)
            .ShouldHaveSingleItem(string.Join(", ", feed.Items.Select(i => i.Kind)));
    }

    private sealed class RejectInsert(Guid recipient) : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && data.Context!.ChangeTracker.Entries<SessionQueuedMessage>()
                .Any(e => e.State == EntityState.Added && e.Entity.AgentSessionId == recipient))
            {
                Fired = true;
                throw new InvalidOperationException("C1081 queue insert");
            }
            return ValueTask.FromResult(result);
        }
    }

    private static async Task<AgentTask> Block(TaskCeilingHarness h)
    {
        await using var db = h.Context();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == h.TaskId);
        task.Status = AgentTaskStatus.Blocked;
        task.ConcurrencyToken = Guid.NewGuid();
        task.NextCheckAt = Now(h);
        task.WorkingDirectory = Path.Combine(Path.GetTempPath(), h.TaskId.ToString("N"));
        Add(db, task, Now(h), AgentTaskEventType.Blocked);
        await db.SaveChangesAsync();
        return task;
    }

    [Test]
    public async Task ResumeAfterLongBlock()
    {
        var dispatch = new DateTimeOffset(2026, 10, 4, 13, 45, 0, TimeSpan.Zero);
        await using var h = await TaskCeilingHarness.CreateAsync(ageMinutes: 60, nowUtc: dispatch.AddHours(1));
        await h.AppendAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var blocked = await Block(h);
        h.Clock.SetUtcNow(dispatch.AddDays(1).AddHours(5).AddMinutes(32).AddSeconds(8));
        var replyAt = Now(h);
        var peer = Guid.NewGuid();
        await using (var db = h.Context())
        {
            db.AgentTasks.Add(new AgentTask { Id = peer, RootTaskId = peer, Title = "due", Goal = "work",
                Role = AgentTaskRole.Code, WorkingDirectory = blocked.WorkingDirectory, Status = AgentTaskStatus.Working,
                AgentSessionId = h.ParentId, ParentSessionId = h.ParentId, ReplyTo = AgentTaskReplyTo.Session,
                CreatedAt = replyAt, DispatchedAt = replyAt, NextCheckAt = replyAt });
            await db.SaveChangesAsync();
        }
        await using var scope = h.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAgentTaskDispatcherStore>();
        var due = await store.ListDueScheduledChecksAsync(replyAt, default);
        due.Any(t => t.Id == h.TaskId).ShouldBeFalse("due-list membership");
        due.ShouldContain(t => t.Id == peer);
        (await store.ListOpenClockTasksAsync(default)).Select(t => t.Id).ShouldBe([peer]);
        (await h.SweepAsync()).ShouldBe(0);
        (await h.TaskAsync()).Status.ShouldBe(AgentTaskStatus.Blocked);
        await using var read = h.Context();
        var probe = await Probe(read, h).GatherAsync(blocked, default);
        (await read.AgentTaskParks.AnyAsync()).ShouldBeFalse();
        (await read.RunnerSeatReleases.AnyAsync()).ShouldBeFalse();
        (await read.AgentSessions.SingleAsync(s => s.Id == h.SessionId)).Status.ShouldBe(SessionStatus.Running);
        (await read.AgentTaskEvents.CountAsync()).ShouldBe(1);
        var stale = await Should.ThrowAsync<ConflictException>(() =>
            h.Replies.AnswerAsync(h.TaskId, Answer, AnswerOrigin.Web, 2, default));
        stale.Message.ShouldContain("round 1");
        var fault = new RejectInsert(h.SessionId);
        await using (var failed = OverdueSweepHarness.Create(saveInterceptor: fault, clock: h.Clock, connectionString: h.ConnectionString).Provider)
        {
            await Should.ThrowAsync<InvalidOperationException>(() => failed.GetRequiredService<AgentTaskReplyService>()
                .AnswerAsync(h.TaskId, Answer, AnswerOrigin.Web, 1, default));
            fault.Fired.ShouldBeTrue();
            var rollback = await h.TaskAsync();
            rollback.Status.ShouldBe(AgentTaskStatus.Blocked, "failed insert leaves status");
            rollback.RepliedAtSequence.ShouldBeNull();
            (await read.AgentTaskEvents.CountAsync()).ShouldBe(1);
            (await read.SessionQueuedMessages.AnyAsync()).ShouldBeFalse();
        }
        await h.Replies.AnswerAsync(h.TaskId, Answer, AnswerOrigin.Web, 1, default);
        var resumed = await h.TaskAsync();
        resumed.RepliedAt.ShouldBe(replyAt);
        resumed.RepliedAtSequence.ShouldBe(4);
        resumed.CheckCount.ShouldBe(0);
        var reply = await read.AgentTaskEvents.SingleAsync(e => e.Type == AgentTaskEventType.Replied);
        var queued = await read.SessionQueuedMessages.AsNoTracking().SingleAsync();
        queued.ConversationKey.ShouldBe(AgentTaskInputService.ConversationKey(h.TaskId, reply.Id));
        queued.AgentSessionId.ShouldBe(h.SessionId);
        var expected = $"{DelegationReportFormatter.TaskMarker(h.TaskId)}\n\n{Answer}\n\n"
            + DelegationReportFormatter.BlockedReplyContract(h.TaskId, null);
        queued.Body.ShouldBe(expected);
        await using (var recipient = await OpenAsync(h, h.SessionId))
        {
            await recipient.Queue.OnTurnEndAsync(h.SessionId, default);
            (await PromptsAsync(h, h.SessionId, 4)).ShouldHaveSingleItem().Text.ShouldBe(expected);
        }
        await h.AppendAsync(TranscriptKinds.ToolCall, "running");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        (await h.SweepAsync()).ShouldBe(0);
        (await read.AgentTaskEvents.CountAsync(e => e.Type == AgentTaskEventType.Held)).ShouldBe(0, "94914cdf hold after one second");
        probe.Deadline.ShouldBeNull("blocked detail probe");
        var after = await h.TaskAsync();
        after.Status.ShouldBe(AgentTaskStatus.Working);
        after.AgentSessionId.ShouldBe(h.SessionId);
        after.Attempt.ShouldBe(blocked.Attempt);
        after.DispatchedAt.ShouldBe(dispatch.UtcDateTime);
        after.CeilingHoldEpisodeId.ShouldBeNull();
        h.Stopper.Killed.ShouldBeEmpty();
        // Isolate subsequent ceiling boundaries from the tool phase.
        await h.AppendAsync(TranscriptKinds.CompactBoundary, "(auto)");
        var preview = replyAt.AddMinutes(132);
        (await Evaluate(h, after, preview.AddTicks(-1))).ShouldBeNull();
        (await Evaluate(h, after, preview))!.Elapsed.ShouldBe(TimeSpan.FromMinutes(192));
        var breach = Now(h).AddMinutes(180).AddSeconds(-1);
        (await Evaluate(h, after, breach.AddTicks(-1)))!.Breached.ShouldBeFalse();
        (await Evaluate(h, after, breach))!.Breached.ShouldBeTrue();
        await using var paid = await TaskCeilingHarness.CreateAsync(ageMinutes: 245);
        await Block(paid);
        paid.Clock.Advance(TimeSpan.FromMinutes(30));
        await paid.Replies.AnswerAsync(paid.TaskId, Answer, default);
        (await Evaluate(paid, await paid.TaskAsync(), Now(paid)))!.Breached.ShouldBeTrue("prior genuine breach");
        await using var busy = await OpenAsync(paid, paid.SessionId);
        await busy.Queue.FlushSessionAsync(paid.SessionId, default);
        (await PromptsAsync(paid, paid.SessionId, 3)).ShouldBeEmpty();
        await using var saved = paid.Context();
        var busyReply = await saved.AgentTaskEvents.SingleAsync(e => e.Type == AgentTaskEventType.Replied);
        var busyWire = $"{DelegationReportFormatter.TaskMarker(paid.TaskId)}\n\n{Answer}\n\n"
            + DelegationReportFormatter.BlockedReplyContract(paid.TaskId, null);
        var pending = await saved.SessionQueuedMessages.AsNoTracking().SingleAsync();
        pending.AgentSessionId.ShouldBe(paid.SessionId);
        pending.ConversationKey.ShouldBe(AgentTaskInputService.ConversationKey(paid.TaskId, busyReply.Id));
        pending.Status.ShouldBe(QueuedMessageStatus.Pending);
        pending.Body.ShouldBe(busyWire);
        busyReply.InputBody.ShouldBe(busyWire);
        await busy.MarkIdleAsync();
        await busy.Queue.OnTurnEndAsync(paid.SessionId, default);
        (await PromptsAsync(paid, paid.SessionId, 3)).ShouldHaveSingleItem().Text.ShouldBe(busyWire);
        (await saved.SessionQueuedMessages.SingleAsync(m => m.Id == pending.Id)).Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task MultipleRounds()
    {
        await using var h = await TaskCeilingHarness.CreateAsync(ageMinutes: 272, lastAgeMinutes: 1);
        var d = Now(h).AddMinutes(-272);
        var counter = new QueryBudget(null, PauseTag);
        var built = OverdueSweepHarness.Create(clock: h.Clock, connectionString: h.ConnectionString, counter: counter);
        await using var services = built.Provider;
        async Task Batch(int expected)
        {
            await using var scope = services.CreateAsyncScope();
            var read = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            using (var queries = counter.Begin())
            {
                await C1081BlockedProjectionTests.Attention(read, h.Clock, Settings(h)).GetAsync(default, false);
                queries.Count.ShouldBe(expected, "one attention batch for resumed tasks only");
            }
            using (var queries = counter.Begin())
            {
                var sweep = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
                sweep.CatchUpOverride = (_, _) => Task.CompletedTask;
                await sweep.FailOverdueTasksAsync(default);
                queries.Count.ShouldBe(expected, "one dispatcher batch for resumed tasks only");
            }
        }
        await h.MutateAsync(t => t.NextCeilingMinutes = 500);
        await Batch(0);
        await using var db = h.Context();
        var task = await db.AgentTasks.SingleAsync();
        task.NextCeilingMinutes = 240;
        task.WorkingDirectory = Path.Combine(Path.GetTempPath(), task.Id.ToString("N"));
        task.CheckCount = 1;
        task.NextCheckAt = Now(h).AddMinutes(5);
        var web = BlockedQuestion.RepliedEventDetail(AnswerOrigin.Web, 1, Answer);
        void Entry(int minutes, AgentTaskEventType type, string detail = "Delegate asked: Proceed?") =>
            Add(db, task, d.AddMinutes(minutes), type, detail);
        Pair(db, task, -60, 20);
        Entry(5, AgentTaskEventType.Replied, web);
        Entry(20, AgentTaskEventType.Blocked);
        Entry(25, AgentTaskEventType.Blocked);
        Entry(30, AgentTaskEventType.Replied, BlockedQuestion.OverlayRepliedDetail);
        Entry(50, AgentTaskEventType.Replied, web);
        Entry(70, AgentTaskEventType.Conflicted);
        Entry(75, AgentTaskEventType.Conflicted);
        Entry(90, AgentTaskEventType.Replied, BlockedQuestion.LegacyRepliedDetail);
        Entry(105, AgentTaskEventType.Blocked);
        Entry(110, AgentTaskEventType.Warning, "warning");
        Entry(120, AgentTaskEventType.Check, "check");
        Entry(130, AgentTaskEventType.Refined, "new instructions");
        Entry(135, AgentTaskEventType.Replied, BlockedNote.RepliedContinuePrefix
            + BlockedQuestion.RepliedEventDetail(AnswerOrigin.Authority, 3, Answer));
        Entry(150, AgentTaskEventType.Blocked);
        Entry(321, AgentTaskEventType.Replied, web);
        task.RepliedAt = d.AddMinutes(135);
        await db.SaveChangesAsync();

        (await Evaluate(h, task, Now(h).AddTicks(-1))).ShouldBeNull("just below preview");
        var preview = (await Evaluate(h, task, Now(h))).ShouldNotBeNull("preview verdict at 192");
        preview.Elapsed.ShouldBe(TimeSpan.FromMinutes(192));
        preview.Breached.ShouldBeFalse();
        preview.Summary.ShouldContain("80 min");
        var before = (await Evaluate(h, task, d.AddMinutes(320).AddTicks(-1)))!;
        before.Breached.ShouldBeFalse();
        var due = (await Evaluate(h, task, d.AddMinutes(320)))!;
        due.Elapsed.ShouldBe(TimeSpan.FromMinutes(240));
        due.Breached.ShouldBeTrue();
        var facts = await Probe(db, h).GatherAsync(task, default);
        facts.Task.Age.ShouldBe(TimeSpan.FromMinutes(137));
        facts.Deadline!.Elapsed.ShouldBe(preview.Elapsed);
        (await Overdue(h)).Headline.ShouldContain(preview.Summary);

        var peer = new AgentTask { Id = Guid.NewGuid(), Title = "timestamp only", Goal = "work",
            WorkingDirectory = task.WorkingDirectory, Role = task.Role, Status = task.Status, CreatedAt = d,
            AgentSessionId = h.ParentId, DispatchedAt = d, RepliedAt = d.AddMinutes(100) };
        peer.RootTaskId = peer.Id;
        db.AgentTasks.Add(peer);
        await db.SaveChangesAsync();
        (await Evaluate(h, peer, Now(h)))!.Elapsed.ShouldBe(TimeSpan.FromMinutes(272), "missing history earns no credit");
        // At equal times the open sorts first, so the legacy close at minute 100 is stray.
        Add(db, peer, d.AddMinutes(10), AgentTaskEventType.Replied, web, Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"));
        Add(db, peer, d.AddMinutes(10), AgentTaskEventType.Blocked, id: Guid.Parse("00000000-0000-0000-0000-000000000001"));
        Add(db, peer, d.AddMinutes(100), AgentTaskEventType.Replied, BlockedQuestion.LegacyRepliedDetail);
        Add(db, peer, d.AddMinutes(60), AgentTaskEventType.Blocked);
        await db.SaveChangesAsync();
        (await Evaluate(h, peer, Now(h)))!.Elapsed.ShouldBe(TimeSpan.FromMinutes(232));
        await Batch(1);
        peer.Status = AgentTaskStatus.Blocked;
        peer.ReleasedSeatAnswerAcceptedAt = Now(h);
        peer.ReleasedSeatAnswerTargetAttempt = 2;
        await db.SaveChangesAsync();
        (await Evaluate(h, peer, Now(h))).ShouldBeNull("released seat pending requeue");
        peer.Status = AgentTaskStatus.Working;
        peer.Attempt++;
        peer.DispatchedAt = d.AddMinutes(101);
        await db.SaveChangesAsync();
        (await Evaluate(h, peer, d.AddMinutes(341)))!.Elapsed.ShouldBe(TimeSpan.FromMinutes(240), "new dispatch");
        await CheckDelivery(h, preview.Summary);
        await ReplyBeforeInitialReload();
    }

    private static async Task ReplyBeforeInitialReload()
    {
        // Both rearmed tasks have a due tool phase. Whichever pulls first, the other
        // finishes its turn and takes a 15-second pause before its initial reload.
        await using var h = await TaskCeilingHarness.CreateAsync(ageMinutes: 480, lastAgeMinutes: 91);
        await using var db = h.Context();
        var original = await db.AgentTasks.SingleAsync();
        original.ParentSessionId = null;
        var peerId = Guid.NewGuid();
        var peer = new AgentTask { Id = peerId, RootTaskId = peerId, Title = "peer", Goal = "work",
            AgentSessionId = h.ParentId, WorkingDirectory = original.WorkingDirectory, Role = original.Role,
            Status = AgentTaskStatus.Working, CreatedAt = original.CreatedAt, DispatchedAt = original.DispatchedAt };
        db.AgentTasks.Add(peer);
        db.TranscriptEntries.Add(new TranscriptEntry { AgentSessionId = h.ParentId, Sequence = 1,
            Kind = TranscriptKinds.ToolCall, Text = "running", CreatedAt = Now(h).AddMinutes(-91) });
        foreach (var task in new[] { original, peer })
        {
            Pair(db, task, 20, 1);
            task.CeilingHoldEpisodeId = Guid.NewGuid();
            task.CeilingHeldAt = task.CeilingAcknowledgedAt = task.DispatchedAt!.Value.AddMinutes(241);
            task.CeilingHoldAttempt = task.Attempt;
            task.CeilingHoldSessionId = task.AgentSessionId;
            task.CeilingHoldDispatchedAt = task.DispatchedAt;
            task.ResolvedCeilingMinutes = 240;
            task.NextCeilingMinutes = 480;
        }
        await db.SaveChangesAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(50));
        AgentTask? second = null;
        h.Dispatcher.CatchUpOverride = async (session, ct) =>
        {
            if (second is not null) return;
            second = session == h.SessionId ? peer : original;
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            db.TranscriptEntries.Add(new TranscriptEntry { AgentSessionId = second.AgentSessionId!.Value,
                Sequence = 4, Kind = TranscriptKinds.TurnEnd, StopReason = "end_turn", CreatedAt = Now(h) });
            second.Status = AgentTaskStatus.Blocked;
            second.ConcurrencyToken = Guid.NewGuid();
            Add(db, second, Now(h), AgentTaskEventType.Blocked);
            await db.SaveChangesAsync(ct);
            h.Clock.Advance(TimeSpan.FromSeconds(15));
            await h.Replies.AnswerAsync(second.Id, Answer, AnswerOrigin.Web, 2, ct);
        };
        var failures = await h.SweepAsync();
        var target = second.ShouldNotBeNull();
        var resumed = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == target.Id);
        resumed.RepliedAt.ShouldBe(Now(h));
        resumed.ConcurrencyToken.ShouldNotBe(target.ConcurrencyToken);
        resumed.Status.ShouldBe(AgentTaskStatus.Working, "rearmed second task charged for a new pause before reload");
        failures.ShouldBe(1, "only the first task's tool phase was due");
        (await Evaluate(h, resumed, Now(h)))!.Elapsed.ShouldBe(TimeSpan.FromMinutes(480).Subtract(TimeSpan.FromSeconds(9)));
        h.Clock.Advance(TimeSpan.FromSeconds(9));
        (await h.SweepAsync()).ShouldBe(1, "the rearmed task really is due now");
    }

    private static async Task CheckDelivery(TaskCeilingHarness h, string preview)
    {
        Settings(h).CheckInterpreterEnabled = false;
        Settings(h).PtySingleChunkBytes = 2000;
        var fault = new NoticeInsertFault { BodyFragment = "[check " };
        // The bridge owns the delivering queue. Use the same inline Check profile on both sides.
        await using var parent = await OpenAsync(h, h.ParentId, fault,
            services: services => services.AddSingleton(Options.Create(Settings(h))));
        async Task<AgentTaskCheckService.CheckOutcome> Run()
        {
            await using var scope = parent.Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var check = new AgentTaskCheckService(new AgentTaskCheckStore(db), new EfUnitOfWork(db), Probe(db, h),
                parent.Queue, Options.Create(Settings(h)), parent.EventBus, h.Clock, NullLogger<AgentTaskCheckService>.Instance);
            return await check.RunCheckAsync(h.TaskId, default);
        }
        foreach (var mode in new[] { "idle", "busy", "fault" })
        {
            if (mode != "idle") await h.MutateAsync(t => t.CheckCount++);
            if (mode == "busy") await parent.MarkWorkingAsync();
            else await parent.MarkIdleAsync();
            var floor = await parent.CurrentTranscriptMaxSequenceAsync();
            var task = await h.TaskAsync();
            await using var db = h.Context();
            var checks = db.AgentTaskEvents.Where(e => e.Type == AgentTaskEventType.Check);
            var count = await checks.CountAsync();
            if (mode == "fault")
            {
                fault.Armed = true;
                (await Run()).ShouldBe(AgentTaskCheckService.CheckOutcome.DeliveryFailed);
                fault.Fired.ShouldBeTrue();
                (await checks.CountAsync()).ShouldBe(count);
                (await PromptsAsync(h, h.ParentId, floor)).ShouldBeEmpty();
                h.Clock.Advance(TimeSpan.FromMinutes(2));
            }
            (await Run()).ShouldBe(AgentTaskCheckService.CheckOutcome.Delivered);
            if (mode == "busy")
            {
                (await PromptsAsync(h, h.ParentId, floor)).ShouldBeEmpty();
                (await db.SessionQueuedMessages.CountAsync(m => m.Origin == QueuedMessageOrigin.Check
                    && m.Status == QueuedMessageStatus.Pending)).ShouldBe(1);
                await parent.MarkIdleAsync();
                await parent.Queue.OnTurnEndAsync(h.ParentId, default);
            }
            var saved = JsonSerializer.Deserialize<DelegateCheckProbe.CheckFacts>((await h.TaskAsync()).CheckFactsSnapshotJson!)!;
            saved.Task.Id.ShouldBe(task.Id);
            saved.Task.Attempt.ShouldBe(task.Attempt);
            saved.Task.DispatchedAt.ShouldBe(task.DispatchedAt);
            saved.Task.CheckNumber.ShouldBe(task.CheckCount);
            saved.Deadline!.Summary.ShouldBe(preview, mode);
            (await checks.CountAsync()).ShouldBe(count + 1);
            var header = $"[check {DelegationReportFormatter.Short(h.TaskId)} #{task.CheckCount}]";
            var rows = db.SessionQueuedMessages.AsNoTracking().Where(m => m.Origin == QueuedMessageOrigin.Check);
            var row = await rows.SingleAsync(m => m.SourceTaskId == h.TaskId && m.AgentSessionId == h.ParentId
                && m.Body.StartsWith(header));
            row.Body.ShouldStartWith(header, Case.Sensitive, mode);
            row.ConversationKey.ShouldBe(AgentTaskCheckService.ConversationKey(h.TaskId));
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            (await rows.AnyAsync(m => m.Status == QueuedMessageStatus.Pending)).ShouldBeFalse(mode);
            var prompts = await PromptsAsync(h, h.ParentId, floor);
            prompts.Count(p => p.Text == row.Body && p.Text.Contains(preview)).ShouldBe(1, mode + " complete charged Check");
            prompts.ShouldHaveSingleItem().Text!.ShouldContain("after reply");
        }
    }

    [Test]
    public async Task HoldAndRearm()
    {
        foreach (var mode in new[] { "idle", "busy", "fault", "clipped" })
        {
            await using var h = await TaskCeilingHarness.CreateAsync(ageMinutes: 840, kind: TranscriptKinds.CompactBoundary);
            await Pause(h, 600);
            var start = Now(h);
            var initial = await h.TaskAsync();
            (await h.SweepAsync()).ShouldBe(0);
            var hold = (await Detail(h)).CeilingHold.ShouldNotBeNull();
            hold.CapReached.ShouldBeFalse("240 charged at 840 wall");
            hold.Question.ShouldContain("600 min");
            hold.Question.ShouldContain("Blocked");
            hold.Question.ShouldContain("only deadline");
            var held = await h.TaskAsync();
            held.Status.ShouldBe(AgentTaskStatus.Working);
            held.NextCeilingMinutes.ShouldBe(240);
            held.Attempt.ShouldBe(initial.Attempt);
            held.AgentSessionId.ShouldBe(initial.AgentSessionId);
            held.CeilingHoldEpisodeId.ShouldBe(hold.EpisodeId);
            await using var db = h.Context();
            var ev = await db.AgentTaskEvents.SingleAsync(e => e.Type == AgentTaskEventType.Held);
            ev.Detail.ShouldContain("600 min");
            ev.Detail.ShouldContain("Blocked");
            await Supervision(h, ev, mode, hold);
            if (mode != "idle") continue;

            async Task Decide(double expected, CeilingAction action = CeilingAction.Continue, int? minutes = null)
            {
                var episode = (await h.TaskAsync()).CeilingHoldEpisodeId;
                string? refusal = null;
                try { await h.DecideAsync(action, minutes); }
                catch (ConflictException e) { refusal = e.Code; }
                refusal.ShouldBeNull($"caller {action} to {expected}");
                var decided = await h.TaskAsync();
                decided.NextCeilingMinutes.ShouldBe(expected);
                decided.RepliedAtSequence.ShouldBe(initial.RepliedAtSequence);
                h.Clock.SetUtcNow(start.AddMinutes(expected - 240));
                await h.AppendAsync(TranscriptKinds.CompactBoundary, "(auto)");
                (await h.SweepAsync()).ShouldBe(0);
                var next = (await Detail(h)).CeilingHold.ShouldNotBeNull();
                next.EpisodeId.ShouldNotBe(episode!.Value);
                next.CapReached.ShouldBe(expected >= 720);
            }
            h.Clock.SetUtcNow(start.AddMinutes(5));
            await Decide(485);
            await Decide(545, CeilingAction.Extend, 60);
            (await Should.ThrowAsync<ConflictException>(() => h.DecideAsync(CeilingAction.Extend, 176))).Code.ShouldBe("ceiling_cap_reached");
            await Decide(720);
            (await Should.ThrowAsync<ConflictException>(() => h.DecideAsync())).Code.ShouldBe("ceiling_cap_reached");
            (await Should.ThrowAsync<ConflictException>(() => h.DecideAsync(CeilingAction.Extend, 1))).Code.ShouldBe("ceiling_cap_reached");
            h.Clock.Advance(TimeSpan.FromMinutes(5));
            (await Should.ThrowAsync<ForbiddenException>(() => h.DecideAsync(CeilingAction.Extend, 60, true,
                reason: "finish inspection"))).Code.ShouldBe("operator_token_required");
            var final = await h.TaskAsync();
            await h.DecideAsync(CeilingAction.Extend, 60, true, true, "authorized");
            var extended = await h.TaskAsync();
            extended.NextCeilingMinutes.ShouldBe(785, "operator extension");
            extended.RepliedAtSequence.ShouldBe(initial.RepliedAtSequence);
            (await Should.ThrowAsync<ConflictException>(() => h.DecideAsync(CeilingAction.Extend, 60, true, true,
                "replay", final.CeilingHoldEpisodeId))).Code.ShouldBe("ceiling_episode_stale");
            (await db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == h.SessionId)).ShouldBeFalse();
            h.Stopper.Killed.ShouldBeEmpty();
        }
        foreach (var (kind, age, winner) in new[] { (TranscriptKinds.Thinking, 21, "ModelWait"), (TranscriptKinds.ToolCall, 91, "LocalExecution") })
        {
            await using var h = await TaskCeilingHarness.CreateAsync(ageMinutes: 900, kind: kind, lastAgeMinutes: age);
            await Pause(h, 600);
            var v = (await Evaluate(h, await h.TaskAsync(), Now(h)))!;
            v.Kind.ToString().ShouldBe(winner, "winning deadline");
            v.CeilingDeadline!.Elapsed.ShouldBe(TimeSpan.FromMinutes(300));
            v.Elapsed.ShouldBe(TimeSpan.FromMinutes(age));
        }
        await BootAndPhase();
    }

    private static async Task BootAndPhase()
    {
        await using var h = await TaskCeilingHarness.CreateAsync(AgentTaskRole.Review, 660);
        await Pause(h, 600);
        await using var db = h.Context();
        await db.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId && t.Sequence > 1).ExecuteDeleteAsync();
        var task = await db.AgentTasks.SingleAsync();
        task.Goal = "Review round 2";
        var settings = Settings(h);
        settings.RolePolicy["Review"] = new() { TimeoutMinutes = 240, ShortTimeoutMinutes = 60 };
        CeilingHoldFacts.Resolve(task, settings, new StageOutcome { StageTaskId = Guid.NewGuid(),
            Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Found });
        task.ResolvedCeilingSource.ShouldBe("shortReview");
        var before = (await Evaluate(h, task, Now(h).AddTicks(-1)))!;
        before.CeilingDeadline!.Breached.ShouldBeFalse();
        before.Boot.ShouldNotBeNull();
        CeilingHoldFacts.BindRequested(task, 60, "brief review");
        CeilingHoldFacts.Resolve(task, settings);
        task.ResolvedCeilingSource.ShouldBe("requested");
        await db.SaveChangesAsync();
        const string crossed = "60-minute ceiling for role Review passed";
        var earlier = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now(h).AddTicks(-1));
        var feed = await C1081BlockedProjectionTests.Attention(db, earlier, settings).GetAsync(default, false);
        feed.Items.Single(i => i.Kind == AttentionKind.Overdue).Evidence.ShouldNotContain(crossed, customMessage: "before charged 60");
        (await Overdue(h)).Evidence.ShouldContain($"{crossed} {Now(h):u}");
        (await h.SweepAsync()).ShouldBe(0);
        (await h.TaskAsync()).CeilingHoldEpisodeId.ShouldBeNull();
        h.Stopper.Killed.ShouldBeEmpty();

        var script = new InMemoryTaskDeadlineStore { Working = true };
        var cheap = new AgentTask { AgentSessionId = h.SessionId, Role = AgentTaskRole.Code, DispatchedAt = Now(h).AddMinutes(-1) };
        (await TaskDeadlinePolicy.EvaluateAsync(script, cheap, Now(h), settings, default)).ShouldBeNull();
        script.Reads.ShouldBe(0);
        cheap.DispatchedAt = Now(h).AddMinutes(-30);
        script.LastEntry = new(1, TranscriptKinds.Thinking, Now(h).AddHours(-1));
        script.CodexTokenCountAt = Now(h).AddMinutes(-17);
        (await TaskDeadlinePolicy.EvaluateAsync(script, cheap, Now(h), settings, default))!.Elapsed.ShouldBe(TimeSpan.FromMinutes(17));
        script.CodexTokenCountAt = null;
        (await TaskDeadlinePolicy.EvaluateAsync(script, cheap, Now(h), settings, default))!.Elapsed.ShouldBe(TimeSpan.FromMinutes(30));
    }

    private static async Task Supervision(TaskCeilingHarness h, AgentTaskEvent ev, string mode, CeilingHoldDto? hold)
    {
        var purpose = hold is null ? TaskSupervisionNoticePurpose.FailureDelegate : TaskSupervisionNoticePurpose.CeilingParent;
        var id = hold is null ? h.SessionId : h.ParentId;
        var fault = new NoticeInsertFault { Armed = mode == "fault", BodyFragment = hold is null ? "Your task is Failed." : " held]" };
        var bridge = await OpenAsync(h, id, fault);
        try
        {
            if (mode == "busy") await bridge.MarkWorkingAsync();
            else await bridge.MarkIdleAsync();
            var floor = await bridge.CurrentTranscriptMaxSequenceAsync();
            var persist = bridge.Adapter.OnSubmitted!;
            if (mode == "clipped") bridge.Adapter.OnSubmitted = body => persist(body[..240]);
            await RecoverAsync(bridge, h.Clock);
            await using var db = h.Context();
            var notices = db.TaskSupervisionNotices.AsNoTracking().Where(n => n.TaskId == h.TaskId && n.Purpose == purpose);
            if (mode == "clipped")
            {
                var clipped = (await PromptsAsync(h, id, floor)).ShouldHaveSingleItem();
                var debt = await notices.SingleAsync();
                var attempt = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceTaskSupervisionNoticeId == debt.Id);
                clipped.Sequence.ShouldBeGreaterThan(Math.Max(debt.RecipientFloor, attempt.LastDeliveryBaselineSequence ?? 0));
                clipped.CreatedAt.ShouldBeGreaterThanOrEqualTo(attempt.LastDeliveryStartedAt!.Value);
                PromptSubmissionMatch.IsConfirmedBy(debt.Body, clipped.Text).ShouldBeTrue();
                PromptSubmissionMatch.IsCompleteIn(debt.Body, clipped.Text).ShouldBeFalse();
                h.Clock.Advance(TimeSpan.FromMinutes(2));
                await RecoverAsync(bridge, h.Clock);
                var unpaid = await notices.SingleAsync();
                unpaid.State.ShouldBe(TaskSupervisionNoticeState.Pending, purpose + " truncated prompt");
                unpaid.ConfirmingPromptSequence.ShouldBeNull();
                unpaid.ToldAt.ShouldBeNull();
                // A later complete transcript record can pay the debt without a second queue submission.
                floor = clipped.Sequence;
                await persist(bridge.Adapter.SubmittedBodies.ShouldHaveSingleItem());
                h.Clock.Advance(TimeSpan.FromMinutes(2));
            }
            else if (mode != "idle")
            {
                if (mode == "fault") fault.Fired.ShouldBeTrue("forced supervision insert");
                (await notices.SingleAsync()).State.ShouldBe(TaskSupervisionNoticeState.Pending);
                (await PromptsAsync(h, id, floor)).ShouldBeEmpty();
                if (mode == "fault")
                {
                    await bridge.DisposeAsync();
                    bridge = await OpenAsync(h, id);
                }
                else
                {
                    await bridge.MarkIdleAsync();
                    await bridge.Queue.OnTurnEndAsync(id, default);
                }
                h.Clock.Advance(TimeSpan.FromMinutes(2));
            }
            await RecoverAsync(bridge, h.Clock);
            await RecoverAsync(bridge, h.Clock);
            var task = await h.TaskAsync();
            var notice = await notices.SingleAsync();
            var prompts = await PromptsAsync(h, id, floor);
            var expected = hold?.Question ?? task.FailureReason!;
            prompts.Count(p => p.Text!.Contains(notice.Body) && p.Text.Contains(expected))
                .ShouldBe(1, mode + " complete " + purpose + " prompt including pause and guidance");
            var receipt = prompts.ShouldHaveSingleItem();
            receipt.Text!.ShouldContain(hold is null ? "Your task is Failed. Stop starting further work" : "next=decide");
            receipt.Text!.ShouldContain(h.TaskId.ToString("D"));
            receipt.Text!.ShouldContain((hold?.EpisodeId ?? ev.Id).ToString("D"));
            notice.SourceEventId.ShouldBe(ev.Id);
            notice.EpisodeId.ShouldBe(hold?.EpisodeId);
            notice.Attempt.ShouldBe(task.Attempt);
            notice.RecipientSessionId.ShouldBe(id);
            notice.RecipientStartedAt.ShouldBe((await db.AgentSessions.SingleAsync(s => s.Id == id)).StartedAt);
            notice.Digest.ShouldBe(DelegationNoteDigest.Compute(notice.Body));
            notice.State.ShouldBe(TaskSupervisionNoticeState.Told);
            notice.ConfirmingPromptSequence.ShouldBe(receipt.Sequence);
            var queued = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskSupervisionNoticeId == notice.Id);
            queued.Id.ShouldBe(notice.QueueMessageId!.Value);
            queued.AgentSessionId.ShouldBe(id);
            queued.Origin.ShouldBe(QueuedMessageOrigin.Supervision);
            queued.Body.ShouldBe(notice.Body);
            receipt.Sequence.ShouldBeGreaterThan(Math.Max(notice.RecipientFloor, queued.LastDeliveryBaselineSequence ?? 0));
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            await RecoverAsync(bridge, h.Clock);
            (await PromptsAsync(h, id, floor)).Count.ShouldBe(1);
            (await notices.SingleAsync()).ConfirmingPromptSequence.ShouldBe(receipt.Sequence);
            bridge.Adapter.SubmittedBodies.Count.ShouldBe(1);
        }
        finally { await bridge.DisposeAsync(); }
    }

    [Test]
    public async Task IdleAfterPause()
    {
        foreach (var mode in new[] { "idle", "busy", "fault", "clipped" })
        {
            await using var h = await TaskCeilingHarness.CreateAsync(ageMinutes: 300, kind: TranscriptKinds.TurnEnd);
            await Pause(h, 60);
            var fault = new RejectInsert(h.ParentId);
            var built = OverdueSweepHarness.Create(s => { s.DefaultTimeoutMinutes = 240; s.RolePolicy.Clear(); },
                saveInterceptor: mode == "fault" ? fault : null, clock: h.Clock, connectionString: h.ConnectionString);
            await using var services = built.Provider;
            (await built.Dispatcher.FailOverdueTasksAsync(default)).ShouldBe(1);
            var task = await h.TaskAsync();
            task.Status.ShouldBe(AgentTaskStatus.Failed);
            task.FailureReason!.ShouldStartWith($"Inspect session {h.SessionId} and any kept checkout before retrying.");
            task.FailureReason!.ShouldContain("60 min", customMessage: "one excluded hour");
            task.FailureReason!.ShouldContain("Blocked");
            task.FailureReason!.ShouldContain("4h00m");
            task.FailureReason!.ShouldContain("240-minute ceiling for role Code");
            task.Attempt.ShouldBe(1);
            task.EscalatedFrom.ShouldBeNull();
            built.Stopper.Killed.ShouldBeEmpty();
            await using var db = h.Context();
            var ev = await db.AgentTaskEvents.SingleAsync(e => e.Type == AgentTaskEventType.Failed);
            ev.Detail.ShouldContain("60 min");
            var messages = db.SessionQueuedMessages.AsNoTracking().Where(m =>
                m.AgentSessionId == h.ParentId && m.SourceTaskId == h.TaskId && m.Origin == QueuedMessageOrigin.Delegation);
            if (mode == "fault")
            {
                fault.Fired.ShouldBeTrue("parent queue insert");
                (await messages.AnyAsync()).ShouldBeFalse();
            }
            else
            {
                var row = await messages.SingleAsync();
                row.Status.ShouldBe(QueuedMessageStatus.Pending);
                row.ContentDigest.ShouldBe(DelegationNoteDigest.Compute(task.FailureReason!));
                row.ConversationKey.ShouldBe($"task:{task.RootTaskId:N}");
                await using var parent = await OpenAsync(h, h.ParentId);
                var floor = await parent.CurrentTranscriptMaxSequenceAsync();
                if (mode == "busy")
                {
                    await parent.MarkWorkingAsync();
                    await parent.Queue.FlushSessionAsync(h.ParentId, default);
                    (await PromptsAsync(h, h.ParentId, floor)).ShouldBeEmpty();
                }
                await parent.MarkIdleAsync();
                await parent.Queue.OnTurnEndAsync(h.ParentId, default);
                var prompts = await PromptsAsync(h, h.ParentId, floor);
                prompts.Count(p => p.Text!.Contains(row.Body) && p.Text.Contains(task.FailureReason!))
                    .ShouldBe(1, "matching parent completion prompt with the paused-time reason");
                prompts.Count.ShouldBe(1);
            }
            await Supervision(h, ev, mode, null);
            if (mode == "fault") (await PromptsAsync(h, h.ParentId, 0)).ShouldBeEmpty();
        }
        foreach (var cut in new[] { "generation", "pull", "lock" })
            await Race(cut);
    }

    private static async Task Race(string cut)
    {
        var working = cut == "lock";
        await using var h = await TaskCeilingHarness.CreateAsync(ageMinutes: 300,
            kind: working ? TranscriptKinds.CompactBoundary : TranscriptKinds.TurnEnd);
        await Pause(h, 60);
        var original = await h.TaskAsync();
        var changed = false;
        async Task AnswerDuringObservation()
        {
            if (changed) return;
            await Block(h);
            h.Clock.Advance(TimeSpan.FromMinutes(10));
            await h.Replies.AnswerAsync(h.TaskId, Answer, default);
            changed = true;
        }
        var runner = new FakeSessionRunnerClient
        {
            GetOverride = async (id, _) =>
            {
                if (working) await AnswerDuringObservation();
                var generation = original.DispatchedAt!.Value;
                return new SessionRunnerSessionDto(id, null, generation, "Running", null,
                    AgentExitReason.Unknown, 0, AcceptedStartedAt: cut == "generation" ? generation.AddSeconds(1) : generation);
            },
        };
        var built = OverdueSweepHarness.Create(s => { s.DefaultTimeoutMinutes = 240; s.RolePolicy.Clear(); },
            clock: h.Clock, runner: runner, connectionString: h.ConnectionString);
        await using var services = built.Provider;
        built.Dispatcher.CatchUpOverride = (_, _) => cut == "pull" ? AnswerDuringObservation() : Task.CompletedTask;
        var failures = await built.Dispatcher.FailOverdueTasksAsync(default);
        var after = await h.TaskAsync();
        if (cut == "generation") after.Status.ShouldBe(AgentTaskStatus.Working, "uncertain session task");
        failures.ShouldBe(0, "first race sweep failures");
        await using var db = h.Context();
        (await db.AgentTaskEvents.CountAsync(e => e.Type == AgentTaskEventType.Held)).ShouldBe(0, "first locked race Held count");
        after.CeilingHoldEpisodeId.ShouldBeNull();
        built.Stopper.Killed.ShouldBeEmpty();
        if (cut == "generation") return;
        changed.ShouldBeTrue();
        after.ConcurrencyToken.ShouldNotBe(original.ConcurrencyToken);
        after.Attempt.ShouldBe(original.Attempt);
        after.AgentSessionId.ShouldBe(original.AgentSessionId);
        after.DispatchedAt.ShouldBe(original.DispatchedAt);
        (await Evaluate(h, after, Now(h)))!.Elapsed.ShouldBe(TimeSpan.FromMinutes(240));
        (await h.SweepAsync()).ShouldBe(working ? 0 : 1);
        var next = await h.TaskAsync();
        if (working)
        {
            next.CeilingHoldEpisodeId.ShouldNotBeNull();
            (await Detail(h)).CeilingHold!.Question.ShouldContain("70 min");
        }
        else next.FailureReason!.ShouldContain("70 min");
    }
}
