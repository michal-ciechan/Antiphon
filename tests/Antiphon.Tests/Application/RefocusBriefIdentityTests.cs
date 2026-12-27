using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class RefocusBriefIdentityTests
{
    [Test]
    [Arguments("pending")]
    [Arguments("completed")]
    [Arguments("post-persist-fault")]
    public async Task C1529_Producer_keeps_compact_and_admits_exactly_one_brief(string shape)
    {
        await using var f = await Fixture.CreateAsync(shape == "post-persist-fault");
        if (shape != "completed") await f.Harness.MarkWorkingAsync();
        await using (var scope = f.Harness.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>()
                .DeliverReuseMessagesAsync(f.Task, CancellationToken.None);

        await using var db = f.Harness.CreateObserverContext();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == f.Task.Id);
        task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
        task.FailureReason.ShouldBeNull();
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(2);
        var compact = rows[0];
        compact.Body.ShouldBe(f.CompactBody);
        compact.ConversationKey.ShouldBe(f.Key);
        compact.ExecutionTaskId.ShouldBe(f.Task.Id);
        compact.ExecutionDeadlineAt.ShouldBe(f.Task.ExecutionDeadlineAt);
        compact.Status.ShouldBe(shape == "completed" ? QueuedMessageStatus.Sent : QueuedMessageStatus.Pending);
        f.Cut.Throws.ShouldBe(shape == "post-persist-fault" ? 1 : 0);
        rows[1].Body.ShouldContain(f.Marker);
        rows[1].Sequence.ShouldBeGreaterThan(compact.Sequence);
        if (shape != "completed")
        {
            f.Harness.Adapter.SubmittedBodies.ShouldBeEmpty();
            await f.Harness.MarkIdleAsync();
        }
        await f.Harness.Queue.FlushIfIdleAsync(f.Harness.SessionId, CancellationToken.None);
        await f.Harness.Queue.FlushIfIdleAsync(f.Harness.SessionId, CancellationToken.None);
        await f.AssertReceiptAsync();
        var again = await f.Harness.Queue.EnsureDispatchBriefAsync(f.Request, CancellationToken.None);
        again.Kind.ShouldBe(DispatchBriefKind.Received);
        again.Inserted.ShouldBeFalse();
        again.MessageId.ShouldBe(rows[1].Id, "the receipt belongs to the brief, not the compact");
        (await f.RowsAsync()).Count.ShouldBe(2);
        await f.AssertReceiptAsync();
    }

    [Test]
    [Arguments("pending")]
    [Arguments("sent")]
    [Arguments("starting")]
    public async Task C1529_Recovery_backfills_after_a_persisted_refocus(string shape)
    {
        await using var f = await Fixture.CreateAsync();
        f.Harness.Runner.SetTranscript(new(f.Harness.SessionId, [], 0, AcceptedStartedAt: f.Started));
        await using (var db = f.Harness.CreateObserverContext())
        {
            var compact = f.Compact();
            if (shape != "pending")
            {
                compact.Status = QueuedMessageStatus.Sent;
                compact.SentAt = f.Task.DispatchedAt;
                compact.DeliveryAttempts = 1;
            }
            db.SessionQueuedMessages.Add(compact);
            if (shape == "starting")
                await db.AgentSessions.Where(s => s.Id == f.Harness.SessionId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SessionStatus.Starting));
            await db.SaveChangesAsync();
        }
        await f.ResumeAsync();
        await f.Harness.Queue.FlushIfIdleAsync(f.Harness.SessionId, CancellationToken.None);
        (await f.RowsAsync()).Count.ShouldBe(2, "recovery must not count the compact as an existing brief");
        await f.AssertReceiptAsync();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C1529_Current_Claude_confirms_the_compact_without_an_echo(bool observable)
    {
        await using var f = await Fixture.CreateAsync(echo: false);
        if (observable) await f.Harness.MarkIdleAsync();
        await using var db = f.Harness.CreateObserverContext();
        db.SessionQueuedMessages.Add(f.Compact());
        await db.SaveChangesAsync();

        await f.Harness.Queue.FlushIfIdleAsync(f.Harness.SessionId, CancellationToken.None);
        var row = (await f.RowsAsync()).ShouldHaveSingleItem();
        row.Status.ShouldBe(QueuedMessageStatus.Sent, $"verdict {row.DeliveryVerdict}");
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        (await db.AgentIncidents.AnyAsync(i => i.SessionId == f.Harness.SessionId
            && i.Kind == AgentIncidentKind.DeliveryUnverified)).ShouldBeFalse();
        await f.Harness.Queue.FlushIfIdleAsync(f.Harness.SessionId, CancellationToken.None);
        f.Harness.Adapter.SubmittedBodies.ShouldBe([f.CompactBody]);
    }

    [Test]
    [Arguments("manual")]
    [Arguments("automatic")]
    [Arguments("before-write")]
    [Arguments("backfill")]
    [Arguments("old-generation")]
    [Arguments("other-body")]
    [Arguments("grok")]
    [Arguments("codex")]
    public async Task C1529_Late_receipt_belongs_only_to_a_Claude_compact_after_its_floor(string shape)
    {
        await using var f = await Fixture.CreateAsync();
        await using var db = f.Harness.CreateObserverContext();
        var compact = f.Compact();
        compact.DeliveryAttempts = 3; // Parked rows still take late receipts, without a new write.
        compact.LastDeliveryGeneration = shape == "old-generation" ? f.Started.AddHours(-1) : f.Started;
        compact.LastDeliveryStartedAt = f.Task.DispatchedAt;
        compact.LastDeliveryBaselineSequence = shape == "before-write" ? 1 : 0;
        if (shape == "other-body") compact.Body = "/compactly This is an ordinary prompt.";
        if (shape is "grok" or "codex")
            await db.AgentSessions.Where(s => s.Id == f.Harness.SessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.AgentKind, shape == "grok" ? AgentKind.Grok : AgentKind.Codex));
        db.SessionQueuedMessages.Add(compact);
        await db.SaveChangesAsync();
        await f.Harness.InsertTranscriptEntryAsync(TranscriptKinds.CompactBoundary,
            shape == "automatic" ? "Context compacted (auto)" : "Context compacted (manual)",
            timestamp: shape == "backfill" ? f.Task.DispatchedAt!.Value.AddMinutes(-1) : DateTime.UtcNow);

        await f.Harness.Queue.FlushIfIdleAsync(f.Harness.SessionId, CancellationToken.None);
        var row = (await f.RowsAsync()).ShouldHaveSingleItem();
        row.Status.ShouldBe(shape == "manual" ? QueuedMessageStatus.Sent : QueuedMessageStatus.Pending);
        if (shape == "manual") row.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        f.Harness.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    [Arguments("compact-only")]
    [Arguments("2.1.327")]
    [Arguments("2.1.354")]
    [Arguments("extra-output")]
    [Arguments("concurrent")]
    [Arguments("restart")]
    [Arguments("brief")]
    [Arguments("other-prompt")]
    [Arguments("queued")]
    [Arguments("no-wrapper")]
    [Arguments("no-wrapper-no-echo")]
    [Arguments("automatic")]
    [Arguments("second-compact")]
    [Arguments("other-echo")]
    [Arguments("wrong-key")]
    [Arguments("missing-generation")]
    [Arguments("wrong-generation")]
    public async Task C1529_Running_recovery_after_manual_compaction(string shape)
    {
        var expectHold = shape is "no-wrapper" or "no-wrapper-no-echo" or "other-prompt" or "queued";
        await using var f = await Fixture.CreateAsync(overdue: expectHold);
        await using var db = f.Harness.CreateObserverContext();
        var compact = f.Compact();
        compact.Status = QueuedMessageStatus.Sent;
        compact.SentAt = f.Task.DispatchedAt;
        compact.DeliveryAttempts = 1;
        if (shape == "wrong-key") compact.ConversationKey += ":stale";
        db.SessionQueuedMessages.Add(compact);
        await db.SaveChangesAsync();

        // The runner finished /compact while the server was down, before the brief was queued.
        var entries = new List<SessionRunnerTranscriptEvent>();
        void Add(string kind, string text) => entries.Add(new(f.Harness.SessionId, entries.Count + 1,
            kind, Guid.NewGuid().ToString(), null, f.Task.DispatchedAt!.Value.AddMilliseconds(entries.Count + 1),
            null, text, null, null, null, null, null));
        // Claude 2.1.327 and 2.1.354 write four normalized records. Only older versions echo the input.
        if (shape is "compact-only" or "no-wrapper" or "other-echo")
            Add(TranscriptKinds.UserPrompt, shape == "other-echo" ? "/compact a different task" : compact.Body);
        Add(TranscriptKinds.CompactBoundary, shape == "automatic" ? "Context compacted (auto)" : "Context compacted (manual)");
        Add(TranscriptKinds.UserPrompt, (shape == "2.1.354" ? "<system-reminder>\n" : "")
            + TranscriptKinds.CompactionContinuationPromptPrefix + " Summary.");
        if (shape is not ("no-wrapper" or "no-wrapper-no-echo"))
            Add(TranscriptKinds.UserPrompt, "<command-name>/compact</command-name>");
        Add(TranscriptKinds.UserPrompt, "<local-command-stdout>Compacted</local-command-stdout>");
        if (shape == "extra-output")
            Add(TranscriptKinds.UserPrompt, "<local-command-stdout>More output</local-command-stdout>");
        if (shape == "second-compact")
            Add(TranscriptKinds.CompactBoundary, "Context compacted (manual)");
        if (shape is "brief" or "other-prompt" or "queued")
        {
            Add(shape == "queued" ? TranscriptKinds.QueuedUserPrompt : TranscriptKinds.UserPrompt,
                shape == "brief" ? f.Marker + " " + f.Task.Goal : "Other work");
            Add(TranscriptKinds.AssistantText, "Answer to that prompt");
            Add(TranscriptKinds.TurnEnd, "Done");
        }
        var generation = shape switch
        {
            "missing-generation" => (DateTime?)null,
            "wrong-generation" => f.Started.AddSeconds(1),
            _ => f.Started,
        };
        f.Harness.Runner.SetTranscript(new(f.Harness.SessionId, entries, entries.Count,
            AcceptedStartedAt: generation, Readiness: new("Ready", "file", 100, 100)));

        if (shape == "restart")
        {
            // A fresh recovery scope sees the committed brief before the queue got to type it.
            var body = AgentTaskDispatcher.FitBriefForTyping(f.Task, f.Harness.Delegation);
            await f.Harness.Queue.EnqueueAsync(f.Harness.SessionId, body, MessageSendMode.WhenIdle,
                CancellationToken.None, QueuedMessageOrigin.Delegation, deliverIfIdle: false,
                executionTaskId: f.Task.Id);
        }
        if (shape == "concurrent")
        {
            await f.Harness.Runtime.CatchUpTranscriptAsync(f.Harness.SessionId, CancellationToken.None);
            await Task.WhenAll(f.ResumeAsync(), f.ResumeAsync(), f.ResumeAsync());
        }
        else
            await f.ResumeAsync();
        await f.ResumeAsync();
        if (shape == "restart")
            await f.Harness.Queue.FlushIfIdleAsync(f.Harness.SessionId, CancellationToken.None);
        if (shape is "compact-only" or "2.1.327" or "2.1.354" or "extra-output" or "concurrent" or "restart")
        {
            (await f.RowsAsync()).Count.ShouldBe(2);
            f.Harness.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldContain(f.Marker);
            await f.AssertReceiptAsync();
        }
        else
        {
            if (expectHold)
            {
                await using var scope = f.Harness.Provider.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
                await dispatcher.FailNeverStartedAsync(CancellationToken.None);
                await dispatcher.FailNeverStartedAsync(CancellationToken.None);
                var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == f.Task.Id);
                task.Status.ShouldBe(AgentTaskStatus.Blocked);
                task.FailureReason.ShouldStartWith("dispatch_brief_recovery_held");
                var held = await db.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == task.Id
                    && e.Type == AgentTaskEventType.Blocked);
                held.Detail.ShouldBe(task.FailureReason);
                f.Harness.Adapter.Killed.ShouldBeFalse();
            }
            (await f.RowsAsync()).ShouldHaveSingleItem().Id.ShouldBe(compact.Id);
            f.Harness.Adapter.SubmittedBodies.ShouldBeEmpty();
        }
    }

    [Test]
    [Arguments("missing-key")]
    [Arguments("empty-key")]
    [Arguments("unknown-key")]
    [Arguments("other-task")]
    [Arguments("other-attempt")]
    [Arguments("other-generation")]
    [Arguments("wrong-provider")]
    [Arguments("wrong-body")]
    [Arguments("marker-in-goal")]
    [Arguments("retained-payload")]
    [Arguments("foreign-owner")]
    public async Task C1529_Only_positive_current_refocus_identity_excludes_evidence(string shape)
    {
        await using var f = await Fixture.CreateAsync();
        await f.Harness.MarkWorkingAsync();
        await using (var db = f.Harness.CreateObserverContext())
        {
            var row = f.Compact();
            switch (shape)
            {
                case "missing-key": row.ConversationKey = null; break;
                case "empty-key": row.ConversationKey = ""; break;
                case "unknown-key": row.ConversationKey = "unknown-purpose"; break;
                case "other-task": row.ConversationKey = f.Key.Replace(f.Task.Id.ToString("D"), Guid.NewGuid().ToString("D")); break;
                case "other-attempt": row.ConversationKey = f.Key.Replace(":1:", ":2:"); break;
                case "other-generation": row.ConversationKey += ":stale"; break;
                case "wrong-provider":
                    await db.AgentSessions.Where(s => s.Id == f.Harness.SessionId)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.AgentKind, AgentKind.Codex));
                    break;
                case "wrong-body": row.Body = "uncertain input"; break;
                case "marker-in-goal": row.Body += f.Marker; break;
                case "retained-payload": row.RemoteSpillBody = f.Marker + " possible brief"; break;
                case "foreign-owner":
                    row.ExecutionTaskId = await db.AgentTasks.Where(t => t.Id != f.Task.Id).Select(t => t.Id).FirstAsync();
                    row.SourceTaskId = f.Task.Id; // Still correlated evidence; ownership is foreign.
                    break;
            }
            db.SessionQueuedMessages.Add(row);
            await db.SaveChangesAsync();
        }
        var result = await f.Harness.Queue.EnsureDispatchBriefAsync(f.Request, CancellationToken.None);
        result.Kind.ShouldBe(DispatchBriefKind.Uncertain, shape);
        result.Inserted.ShouldBeFalse(shape);
        (await f.RowsAsync()).Count.ShouldBe(1, shape);
        await using var verify = f.Harness.CreateObserverContext();
        var task = await verify.AgentTasks.SingleAsync(t => t.Id == f.Task.Id);
        task.Status.ShouldBe(AgentTaskStatus.Blocked, shape);
        task.FailureReason.ShouldBe(DispatchBriefEvidence.EvidenceUncertainReason, shape);
        f.Harness.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1529_Real_brief_blocks_a_second_brief_without_a_receipt(bool compactReceived)
    {
        await using var f = await Fixture.CreateAsync();
        await f.Harness.MarkWorkingAsync();
        await using (var db = f.Harness.CreateObserverContext())
        {
            var compact = f.Compact();
            if (compactReceived)
            {
                compact.Status = QueuedMessageStatus.Sent;
                compact.DeliveryAttempts = 1;
                compact.SentAt = DateTime.UtcNow;
            }
            db.SessionQueuedMessages.Add(compact);
            await db.SaveChangesAsync();
        }
        if (compactReceived)
            await StoreAwareTranscript.WriteAsync(f.Harness.Provider, f.Harness.SessionId, () =>
                BridgeQueueHarness.InsertEntryAsync(f.Harness.SessionId, TranscriptKinds.UserPrompt, f.CompactBody,
                    timestamp: DateTime.UtcNow, connectionString: f.Harness.ConnectionString));
        var first = await f.Harness.Queue.EnsureDispatchBriefAsync(f.Request, CancellationToken.None);
        first.Inserted.ShouldBeTrue();
        var second = await f.Harness.Queue.EnsureDispatchBriefAsync(f.Request, CancellationToken.None);
        second.Kind.ShouldBe(DispatchBriefKind.Reuse);
        second.Inserted.ShouldBeFalse();
        second.MessageId.ShouldBe(first.MessageId);
        (await f.RowsAsync()).Count.ShouldBe(2);
        f.Harness.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    [Arguments("goal-null")]
    [Arguments("goal-empty")]
    [Arguments("kind-null")]
    [Arguments("payload-empty")]
    [Arguments("value")]
    public async Task C1529_Optional_identity_inputs_fail_closed_without_throwing(string shape)
    {
        await using var f = await Fixture.CreateAsync();
        var row = f.Compact();
        if (shape == "payload-empty")
        {
            row.RemoteSpillBody = "";
            row.RemoteSpillRelativePath = "";
        }
        var snapshot = new DispatchBriefTaskSnapshot(AgentTaskStatus.Dispatched, f.Task.Attempt,
            f.Harness.SessionId, f.Task.DispatchedAt, f.Started,
            shape == "goal-null" ? null : shape == "goal-empty" ? "" : f.Task.Goal,
            shape == "kind-null" ? null : AgentKind.ClaudeCode);
        var result = DispatchBriefEvidence.Classify(f.Request, snapshot,
            [SessionMessageQueueService.ToBriefEvidence(row)], []);
        result.Kind.ShouldBe(shape is "value" or "payload-empty" ? DispatchBriefKind.Absent : DispatchBriefKind.Uncertain);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required BridgeQueueHarness Harness { get; init; }
        public required AgentTask Task { get; init; }
        public required DateTime Started { get; init; }
        public required PersistCut Cut { get; init; }
        public string Marker => DelegationReportFormatter.TaskMarker(Task.Id);
        public string CompactBody => "/compact This session is being handed NEW, unrelated work. Keep only context useful for: " + Task.Goal;
        // Independent wire fixture: do not generate the identity using the implementation under test.
        public string Key => FormattableString.Invariant($"refocus-compact:v1:{Task.Id:D}:{Task.Attempt}:{Harness.SessionId:D}:{SessionGeneration.Normalize(Task.DispatchedAt!.Value).Ticks}:{SessionGeneration.Normalize(Started).Ticks}:ClaudeCode");
        public DispatchBriefEnsureRequest Request => new(Task.Id, Task.Attempt, Harness.SessionId, Task.DispatchedAt!.Value, Started);
        public SessionQueuedMessage Compact() => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = Harness.SessionId, Origin = QueuedMessageOrigin.Delegation,
            Status = QueuedMessageStatus.Pending, Sequence = 1, CreatedAt = Task.DispatchedAt!.Value,
            Body = CompactBody, ConversationKey = Key, ExecutionTaskId = Task.Id,
            ExecutionDeadlineAt = Task.ExecutionDeadlineAt,
        };
        public async Task<List<SessionQueuedMessage>> RowsAsync()
        {
            await using var db = Harness.CreateObserverContext();
            return await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == Harness.SessionId)
                .OrderBy(m => m.Sequence).ToListAsync();
        }
        public async Task ResumeAsync()
        {
            await using var scope = Harness.Provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AgentSessionService>()
                .ResumeInterruptedLaunchAsync(Harness.SessionId, Harness.AgentId, CancellationToken.None);
        }
        public async Task AssertReceiptAsync()
        {
            var brief = (await RowsAsync()).Single(m => m.Body.Contains(Marker));
            await using var db = Harness.CreateObserverContext();
            var prompts = await db.TranscriptEntries.Where(e => e.AgentSessionId == Harness.SessionId
                && e.Kind == TranscriptKinds.UserPrompt && e.Text != null && e.Text.Contains(Marker)).ToListAsync();
            var prompt = prompts.ShouldHaveSingleItem();
            PromptSubmissionMatch.IsCompleteIn(brief.Body, prompt.Text!).ShouldBeTrue();
            prompt.Sequence.ShouldBeGreaterThan(brief.LastDeliveryBaselineSequence ?? 0);
            brief.Status.ShouldBe(QueuedMessageStatus.Sent);
        }
        public static async Task<Fixture> CreateAsync(bool cut = false, bool echo = true, bool overdue = false)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var fault = new PersistCut { Armed = cut };
            FakeAgentProtocolAdapter? adapter = null;
            var h = await BridgeQueueHarness.CreateAsync(new()
            {
                ConnectionString = schema.ConnectionString, AlwaysOn = false,
                ConfigureDbContext = o => o.AddInterceptors(fault),
                ConfigureServices = services =>
                {
                    services.AddSingleton<IAgentProtocolAdapterFactory>(new AdapterFactory(() => adapter!));
                    services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
                    services.AddSingleton<DelegationWorkspaceResolver>();
                    services.AddDelegationWorktreeGraph();
                    services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
                    services.AddScoped<AgentTaskService>();
                    services.AddPhase9DispatcherStore();
                    services.AddScoped<AgentTaskDispatcher>();
                },
            });
            h.AfterDispose = schema;
            adapter = h.Adapter;
            adapter.RegisterOnStart = h.Runtime;
            var now = SessionGeneration.Normalize(DateTime.UtcNow.AddSeconds(overdue ? -1200 : -1));
            var id = Guid.NewGuid();
            var task = new AgentTask
            {
                Id = id, RootTaskId = id, Title = "New unrelated work", Goal = "Preserve this exact refocus goal.",
                Role = AgentTaskRole.Code, AgentKind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Frontier,
                Workspace = WorkspaceMode.Shared, WorkingDirectory = h.TempRoot, AgentId = h.AgentId,
                AgentSessionId = h.SessionId, Status = AgentTaskStatus.Dispatched, Attempt = 1,
                CreatedAt = now, DispatchedAt = now, ExecutionDeadlineAt = now.AddMinutes(overdue ? 30 : 10), ReplyTo = AgentTaskReplyTo.None,
            };
            await using var db = h.CreateObserverContext();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
            session.AgentKind = AgentKind.ClaudeCode;
            session.StartedAt = now.AddHours(-1);
            var prior = Guid.NewGuid();
            db.AgentTasks.Add(new AgentTask { Id = prior, RootTaskId = prior, Title = "Old work", Goal = "Old work",
                AgentSessionId = h.SessionId, AgentId = h.AgentId, Status = AgentTaskStatus.Succeeded,
                CreatedAt = now.AddMinutes(-10), DispatchedAt = now.AddMinutes(-9), CompletedAt = now.AddMinutes(-5) });
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            h.Runtime.SetTestAcceptedStartedAt(h.SessionId, session.StartedAt);
            adapter.DialogGuardEnabled = true;
            adapter.AcceptedStartedAt = session.StartedAt;
            adapter.ClaudeComposerChrome = true;
            var f = new Fixture { Harness = h, Task = task, Started = session.StartedAt, Cut = fault };
            h.Adapter.OnSubmitted = body => StoreAwareTranscript.WriteAsync(h.Provider, h.SessionId, async () =>
            {
                var now = DateTime.UtcNow;
                if (echo || !body.StartsWith("/compact", StringComparison.Ordinal))
                    await BridgeQueueHarness.InsertEntryAsync(h.SessionId, TranscriptKinds.UserPrompt, body,
                        timestamp: now, connectionString: h.ConnectionString);
                // Manual compaction ends without a TurnEnd; the boundary must release the following brief.
                await BridgeQueueHarness.InsertEntryAsync(h.SessionId,
                    body.StartsWith("/compact", StringComparison.Ordinal) ? TranscriptKinds.CompactBoundary : TranscriptKinds.TurnEnd,
                    body.StartsWith("/compact", StringComparison.Ordinal) ? "Context compacted (manual)" : null,
                    stopReason: "end_turn", connectionString: h.ConnectionString,
                    timestamp: body.StartsWith("/compact", StringComparison.Ordinal) ? now.AddMilliseconds(2) : null);
                if (body.StartsWith("/compact", StringComparison.Ordinal))
                {
                    await BridgeQueueHarness.InsertEntryAsync(h.SessionId, TranscriptKinds.UserPrompt,
                        "This session is being continued from a previous conversation that ran out of context. The conversation is summarized below:",
                        timestamp: now.AddMilliseconds(1), connectionString: h.ConnectionString);
                    await BridgeQueueHarness.InsertEntryAsync(h.SessionId, TranscriptKinds.UserPrompt,
                        "<command-name>/compact</command-name>", timestamp: now, connectionString: h.ConnectionString);
                    await BridgeQueueHarness.InsertEntryAsync(h.SessionId, TranscriptKinds.UserPrompt,
                        "<local-command-stdout>Compacted</local-command-stdout>", timestamp: now.AddMilliseconds(2),
                        connectionString: h.ConnectionString);
                }
            });
            return f;
        }
        public ValueTask DisposeAsync() => Harness.DisposeAsync();
    }

    private sealed class AdapterFactory(Func<IAgentProtocolAdapter> create) : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) => create();
    }

    private sealed class PersistCut : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public int Throws { get; private set; }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>()
                    .Any(e => e.Entity.Body.StartsWith("/compact", StringComparison.Ordinal)))
            {
                Armed = false;
                Throws++;
                throw new IOException("C1529 compact persisted before probe failure");
            }
            return ValueTask.FromResult(result);
        }
    }
}
