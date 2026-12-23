using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class CheckNoteDeliveryHandoffTests
{
    private const string QueuedPrompt = TranscriptKinds.QueuedUserPrompt;
    private const string UserPrompt = TranscriptKinds.UserPrompt;
    private const string CheckBody =
        "Check delivery should keep the original diagnostic when the entire submitted note is also present.";

    private sealed class RefusedVerdictException : Exception;

    // EF may accept the changes before SavedChangesAsync. Remember only real verdict transitions
    // from this context, then observe the log before the successful save returns to the queue.
    private sealed class ConfirmationProbe : SaveChangesInterceptor
    {
        private const string Template =
            "Check delivery for task {TaskId} to session {SessionId} (queue {QueueId}) confirmed by a complete {TranscriptKind} record";

        public RecordingLogger<SessionMessageQueueService> Logger { get; } = new();
        public Guid? RefuseOnce { get; set; }
        public int Refusals { get; private set; }
        private readonly Dictionary<DbContext, (Guid Id, DeliveryVerdict Verdict)[]> _saving = [];
        private readonly List<(Guid Id, DeliveryVerdict Verdict, int Count)[]> _saved = [];
        private RecordingLogEntry[] _beforeLateSave = [];
        private int _previousLateSaveEnd;

        public void Register(IServiceCollection services) =>
            services.AddSingleton<ILogger<SessionMessageQueueService>>(Logger);

        public Task<Handoff> CreateHandoffAsync() => Handoff.CreateAsync(withInterpreter: false,
            configureDbContext: options => options.AddInterceptors(this), configureServices: Register,
            inlineCheckNote: true);

        private RecordingLogEntry[] Snapshot()
        {
            lock (Logger.Entries)
                return Logger.Entries.ToArray();
        }

        private RecordingLogEntry[] Events() => Snapshot().Where(e =>
            Equals(e.State.GetValueOrDefault("{OriginalFormat}"), Template)
            || (e.State.ContainsKey("QueueId") && e.State.ContainsKey("TranscriptKind"))).ToArray();

        public int Count(Guid id) => Events().Count(e => Equals(e.State.GetValueOrDefault("QueueId"), id));

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            var changes = db.ChangeTracker.Entries<SessionQueuedMessage>()
                .Where(e => e.State == EntityState.Modified
                    && e.Entity.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed
                    && e.Property(m => m.DeliveryVerdict).OriginalValue != e.Entity.DeliveryVerdict)
                .Select(e => (e.Entity.Id, Verdict: e.Entity.DeliveryVerdict!.Value)).ToArray();
            if (changes.Length != 0)
            {
                if (changes.Any(c => c.Verdict == DeliveryVerdict.LateConfirmed))
                {
                    // The generic diagnostic describes each attempt, including a refused save.
                    var log = Snapshot();
                    _beforeLateSave = log[_previousLateSaveEnd..];
                    _previousLateSaveEnd = log.Length;
                }
                if (RefuseOnce is Guid id && changes.Contains((id, DeliveryVerdict.LateConfirmed)))
                {
                    RefuseOnce = null;
                    Refusals++;
                    throw new RefusedVerdictException();
                }
                _saving.Add(db, changes);
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (_saving.Remove(eventData.Context!, out var changes))
                _saved.Add(changes.Select(c => (c.Id, c.Verdict, Count(c.Id))).ToArray());
            return ValueTask.FromResult(result);
        }

        public void AssertNoVerdictSaved() => _saved.ShouldBeEmpty();

        public void AssertSaved(DeliveryVerdict verdict, params Guid[] ids)
        {
            var batch = _saved.Where(b => b.Any(c => c.Verdict == verdict && ids.Contains(c.Id)))
                .ShouldHaveSingleItem();
            batch.Select(c => c.Id).Order().ToArray().ShouldBe(ids.Order().ToArray());
            foreach (var change in batch)
            {
                change.Verdict.ShouldBe(verdict);
                change.Count.ShouldBe(0, $"Check events inside SavedChangesAsync for {change.Id} ({verdict})");
            }
        }

        public void AssertEvents(Guid sessionId, params (Guid Id, Guid? TaskId)[] expected)
        {
            var events = Events();
            foreach (var (id, taskId) in expected)
            {
                var matches = events.Where(e => Equals(e.State.GetValueOrDefault("QueueId"), id)).ToArray();
                matches.Length.ShouldBe(taskId.HasValue ? 1 : 0, $"Check confirmation count for queue {id}");
                if (taskId is not Guid task) continue;
                var entry = matches.Single();
                entry.Level.ShouldBe(LogLevel.Information);
                entry.State["{OriginalFormat}"].ShouldBe(Template);
                entry.State["TaskId"].ShouldBe(task);
                entry.State["SessionId"].ShouldBe(sessionId);
                entry.State["TranscriptKind"].ShouldBe(UserPrompt);
                entry.Message.ShouldBe($"Check delivery for task {task} to session {sessionId} (queue {id}) confirmed by a complete UserPrompt record");
            }
            events.Length.ShouldBe(expected.Count(x => x.TaskId.HasValue), "no unexpected Check confirmations");
        }

        public void AssertInline(Guid sessionId, long baseline, string kind, string strength = "text")
        {
            var entry = Snapshot().Where(e => e.Level == LogLevel.Debug
                && Equals(e.State.GetValueOrDefault("SessionId"), sessionId)
                && Equals(e.State.GetValueOrDefault("Baseline"), baseline)
                && e.State.ContainsKey("Strength")).ShouldHaveSingleItem();
            entry.State["TranscriptKind"].ShouldBe(kind);
            entry.State["Strength"].ShouldBe(strength);
            entry.State["Enters"].ShouldBe(1);
            entry.State["Unobs"].ShouldBe(baseline == 0 ? ", unobservable-baseline" : "");
        }

        public void AssertTruncated(Guid sessionId, long baseline)
        {
            var warning = Snapshot().Where(e => e.Level == LogLevel.Warning
                && Equals(e.State.GetValueOrDefault("SessionId"), sessionId)
                && Equals(e.State.GetValueOrDefault("Baseline"), baseline)
                && e.State.ContainsKey("Recorded")).ShouldHaveSingleItem();
            warning.State["TranscriptKind"].ShouldBe(QueuedPrompt);
            warning.State["Recorded"].ShouldBe(200);
            warning.State["Sent"].ShouldBe(220);
            warning.State["Enters"].ShouldBe(1);
        }

        public void AssertLate(Guid sessionId, Guid id, string kind)
        {
            var entry = _beforeLateSave.Where(e => e.Level == LogLevel.Information
                && Equals(e.State.GetValueOrDefault("MessageId"), id)
                && e.State.ContainsKey("TranscriptKind")).ShouldHaveSingleItem();
            entry.State["SessionId"].ShouldBe(sessionId);
            entry.State["TranscriptKind"].ShouldBe(kind);
            entry.State["Attempt"].ShouldBe(1);
            entry.State["Baseline"].ShouldBe("1");
        }
    }

    private static async Task<Guid> EnqueueCheckAsync(BridgeQueueHarness h, Guid taskId, string body,
        bool deliverIfIdle = true)
    {
        Guid? id = null;
        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None,
            QueuedMessageOrigin.Check, AgentTaskCheckService.ConversationKey(taskId), taskId,
            onCreated: created => id = created, deliverIfIdle: deliverIfIdle);
        return id!.Value;
    }

    private static async Task<SessionQueuedMessage> ReadRowAsync(BridgeQueueHarness h, Guid id)
    {
        await using var db = h.CreateObserverContext();
        return await db.SessionQueuedMessages.AsNoTracking()
            .SingleAsync(m => m.AgentSessionId == h.SessionId && m.Id == id);
    }

    private static async Task RecordTurnAsync(BridgeQueueHarness h, params (string Kind, string Body)[] records)
    {
        foreach (var (kind, body) in records)
            await h.InsertTranscriptEntryAsync(kind, body, timestamp: h.Now);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
    }

    private static async Task AssertTurnAsync(BridgeQueueHarness h, long baseline, DateTime started,
        params (string Kind, string Body)[] records)
    {
        await using var db = h.CreateObserverContext();
        var entries = await db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == h.SessionId && e.Sequence > baseline)
            .OrderBy(e => e.Sequence).ToListAsync();
        entries.Count.ShouldBe(records.Length + 1);
        for (var i = 0; i < records.Length; i++)
        {
            entries[i].Sequence.ShouldBe(baseline + i + 1);
            entries[i].Kind.ShouldBe(records[i].Kind);
            entries[i].Text.ShouldBe(records[i].Body);
            entries[i].Timestamp!.Value.ShouldBeGreaterThanOrEqualTo(started);
        }
        entries[^1].Sequence.ShouldBe(baseline + records.Length + 1);
        entries[^1].Kind.ShouldBe(TranscriptKinds.TurnEnd);
        entries[^1].Timestamp.ShouldBeNull();
    }

    private static void AssertAttempt(BridgeQueueHarness h, SessionQueuedMessage row, long? baseline,
        SessionQueuedMessage? prior = null)
    {
        row.DeliveryAttempts.ShouldBe(1);
        row.LastDeliveryBaselineSequence.ShouldBe(baseline);
        row.LastDeliveryStartedAt.ShouldNotBeNull();
        row.LastDeliveryGeneration.ShouldNotBeNull();
        row.LastDeliveryGeneration.ShouldBe(h.Adapter.AcceptedStartedAt);
        if (prior is null) return;
        row.Id.ShouldBe(prior.Id);
        row.Body.ShouldBe(prior.Body);
        row.LastDeliveryStartedAt.ShouldBe(prior.LastDeliveryStartedAt);
        row.LastDeliveryGeneration.ShouldBe(prior.LastDeliveryGeneration);
    }

    private static async Task AssertDigestConfirmationAsync(Handoff h, ConfirmationProbe probe,
        SessionQueuedMessage row, Guid taskId, SessionQueuedMessage? prior = null)
    {
        AssertAttempt(h.H, row, 1, prior);
        await AssertTurnAsync(h.H, 1, row.LastDeliveryStartedAt!.Value, (UserPrompt, row.Body));
        probe.AssertInline(h.SessionId, 1, UserPrompt);
        probe.AssertSaved(DeliveryVerdict.Delivered, row.Id);
        probe.AssertEvents(h.SessionId, (row.Id, taskId));
    }

    private static void AssertNoInput(BridgeQueueHarness h)
    {
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    public Task C2245_MixedSequence() => CheckQueuedFirstAsync(observable: true);

    [Test]
    public Task C2245_MixedTimestamp() => CheckQueuedFirstAsync(observable: false);

    private static async Task CheckQueuedFirstAsync(bool observable)
    {
        var probe = new ConfirmationProbe();
        await using var fixture = await probe.CreateHandoffAsync();
        var h = fixture.H;
        if (observable)
            await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        else
            (await h.CurrentTranscriptMaxSequenceAsync()).ShouldBe(0);
        h.Adapter.OnSubmitted = body => RecordTurnAsync(h, (QueuedPrompt, body), (UserPrompt, body));
        var task = Guid.NewGuid();
        var id = await EnqueueCheckAsync(h, task, CheckBody);

        await AssertDeliveredAsync(h, probe, id, CheckBody, observable ? 1 : null,
            (QueuedPrompt, CheckBody), (UserPrompt, CheckBody));
        probe.AssertEvents(h.SessionId, (id, task));
    }

    private static async Task AssertDeliveredAsync(BridgeQueueHarness h, ConfirmationProbe probe,
        Guid id, string body, long? baseline, params (string Kind, string Body)[] records)
    {
        var row = await ReadRowAsync(h, id);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        row.Body.ShouldBe(body);
        AssertAttempt(h, row, baseline);
        h.Adapter.Inputs.ShouldBe([body, "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([body]);
        await AssertTurnAsync(h, baseline ?? 0, row.LastDeliveryStartedAt!.Value, records);
        probe.AssertInline(h.SessionId, baseline ?? 0, records[0].Kind);
        probe.AssertSaved(DeliveryVerdict.Delivered, id);
    }

    [Test]
    public async Task C2245_QueuedOnly()
    {
        var probe = new ConfirmationProbe();
        await using var fixture = await probe.CreateHandoffAsync();
        var h = fixture.H;
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var whole = h.Adapter.OnSubmitted;
        h.Adapter.OnSubmitted = body => RecordTurnAsync(h, (QueuedPrompt, body));
        var task = Guid.NewGuid();
        var queued = await EnqueueCheckAsync(h, task, CheckBody);
        await AssertDeliveredAsync(h, probe, queued, CheckBody, 1, (QueuedPrompt, CheckBody));
        probe.AssertEvents(h.SessionId, (queued, null));

        const string weakBody = "short check";
        h.Adapter.OnSubmitted = whole;
        var weak = await EnqueueCheckAsync(h, task, weakBody);
        var row = await ReadRowAsync(h, weak);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        row.SourceTaskId.ShouldBe(task);
        AssertAttempt(h, row, 3);
        h.Adapter.Inputs.ShouldBe([CheckBody, "\r", weakBody, "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([CheckBody, weakBody]);
        await AssertTurnAsync(h, 3, row.LastDeliveryStartedAt!.Value, (UserPrompt, weakBody));
        probe.AssertInline(h.SessionId, 3, UserPrompt, "weak");
        probe.AssertSaved(DeliveryVerdict.Delivered, weak);
        probe.AssertEvents(h.SessionId, (queued, null), (weak, null));
    }

    [Test]
    public async Task C2245_PartialUserPrompt()
    {
        var probe = new ConfirmationProbe();
        await using var fixture = await probe.CreateHandoffAsync();
        var h = fixture.H;
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        h.Adapter.OnSubmitted = body => RecordTurnAsync(h, (QueuedPrompt, body), (UserPrompt, body[..70]));
        var task = Guid.NewGuid();
        var first = await EnqueueCheckAsync(h, task, CheckBody);
        await AssertDeliveredAsync(h, probe, first, CheckBody, 1,
            (QueuedPrompt, CheckBody), (UserPrompt, CheckBody[..70]));
        probe.AssertEvents(h.SessionId, (first, null));

        var longBody = new string('z', 220);
        h.Adapter.OnSubmitted = body => RecordTurnAsync(h, (QueuedPrompt, body[..200]), (UserPrompt, body[..205]));
        var second = await EnqueueCheckAsync(h, task, longBody);
        var parked = await ReadRowAsync(h, second);
        parked.Status.ShouldBe(QueuedMessageStatus.Pending);
        parked.DeliveryVerdict.ShouldBe(DeliveryVerdict.Truncated);
        parked.DeliveryAttempts.ShouldBe(3);
        parked.LastDeliveryBaselineSequence.ShouldBe(4);
        parked.LastDeliveryGeneration.ShouldBe(h.Adapter.AcceptedStartedAt);
        h.Adapter.Inputs.ShouldBe([CheckBody, "\r", longBody, "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([CheckBody, longBody]);
        await AssertTurnAsync(h, 4, parked.LastDeliveryStartedAt!.Value,
            (QueuedPrompt, longBody[..200]), (UserPrompt, longBody[..205]));
        probe.AssertTruncated(h.SessionId, 4);
        probe.AssertEvents(h.SessionId, (first, null), (second, null));
    }

    [Test]
    public async Task C2245_SendNow()
    {
        var probe = new ConfirmationProbe();
        await using var fixture = await probe.CreateHandoffAsync();
        var h = fixture.H;
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var task = Guid.NewGuid();
        var id = await EnqueueCheckAsync(h, task, CheckBody, deliverIfIdle: false);
        var pending = await ReadRowAsync(h, id);
        pending.Status.ShouldBe(QueuedMessageStatus.Pending);
        pending.DeliveryAttempts.ShouldBe(0);
        pending.DeliveryVerdict.ShouldBeNull();
        AssertNoInput(h);
        probe.AssertEvents(h.SessionId, (id, null));

        await h.Queue.SendNowAsync(h.SessionId, id, CancellationToken.None);
        await AssertDeliveredAsync(h, probe, id, CheckBody, 1, (UserPrompt, CheckBody));
        probe.AssertEvents(h.SessionId, (id, task));
    }

    [Test]
    public async Task C2245_Superseded()
    {
        var probe = new ConfirmationProbe();
        await using var fixture = await probe.CreateHandoffAsync();
        var h = fixture.H;
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var task = await SeedCheckedDelegateAsync(fixture);
        var id = await EnqueueCheckAsync(h, task, CheckBody, deliverIfIdle: false);
        await using (var db = fixture.CreateContext())
        {
            var subject = await db.AgentTasks.SingleAsync(t => t.Id == task);
            subject.Status.ShouldBe(AgentTaskStatus.Dispatched);
            subject.Status = AgentTaskStatus.Succeeded;
            subject.CompletedAt = subject.CompletionNoteQueuedAt = h.Now;
            await db.SaveChangesAsync();
        }

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        var row = await ReadRowAsync(h, id);
        row.Status.ShouldBe(QueuedMessageStatus.Canceled);
        row.CanceledAt.ShouldNotBeNull();
        row.DeliveryAttempts.ShouldBe(0);
        row.DeliveryVerdict.ShouldBeNull();
        (await fixture.PromptsAsync(h.SessionId)).ShouldBeEmpty();
        AssertNoInput(h);
        probe.AssertNoVerdictSaved();
        probe.AssertEvents(h.SessionId, (id, null));
    }

    [Test]
    public async Task C2245_NoComposerEvidence()
    {
        var probe = new ConfirmationProbe();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString, AlwaysOn = true,
            ConfigureDbContext = options => options.AddInterceptors(probe), ConfigureServices = probe.Register,
        });
        h.Adapter.EchoTypedInputToScreen = false;
        var id = await EnqueueCheckAsync(h, Guid.NewGuid(), CheckBody);
        var row = await ReadRowAsync(h, id);
        h.Adapter.Inputs.ShouldBe([CheckBody, "\u001b", CheckBody]);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        (await h.CurrentTranscriptMaxSequenceAsync()).ShouldBe(0);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoComposerEvidence);
        row.DeliveryAttempts.ShouldBe(0);
        row.LastDeliveryBaselineSequence.ShouldBeNull();
        row.LastDeliveryStartedAt.ShouldNotBeNull();
        row.LastDeliveryGeneration.ShouldNotBeNull();
        row.LastDeliveryGeneration.ShouldBe(h.Adapter.AcceptedStartedAt);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        h.Adapter.Killed.ShouldBeFalse();
        probe.AssertNoVerdictSaved();
        probe.AssertEvents(h.SessionId, (id, null));
    }

    private static Task<Guid> SeedAttemptAsync(BridgeQueueHarness h, Guid? task, string body,
        QueuedMessageOrigin origin = QueuedMessageOrigin.Check) =>
        h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: 1, origin: origin,
            conversationKey: task is Guid id ? AgentTaskCheckService.ConversationKey(id) : null);

    [Test]
    public async Task C2245_MixedLate()
    {
        var probe = new ConfirmationProbe();
        await using var fixture = await probe.CreateHandoffAsync();
        var h = fixture.H;
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var task = Guid.NewGuid();
        var primary = await SeedAttemptAsync(h, task, CheckBody);
        // Both neighbors match the same head, but only the Ui body has a complete UserPrompt.
        var head = new string('a', 200);
        var queued = await SeedAttemptAsync(h, Guid.NewGuid(), head + "q");
        var ui = await SeedAttemptAsync(h, Guid.NewGuid(), head + "u", QueuedMessageOrigin.Ui);
        var unknownBody = new string('b', 90);
        var unknown = await SeedAttemptAsync(h, null, unknownBody);
        var otherBody = new string('c', 90);
        var other = await SeedAttemptAsync(h, Guid.NewGuid(), otherBody);
        await using (var db = fixture.CreateContext())
        {
            var sibling = await db.SessionQueuedMessages.SingleAsync(m => m.Id == other);
            sibling.SourceTaskId = task;
            await db.SaveChangesAsync();
        }

        Guid[] ids = [primary, queued, ui, unknown, other];
        string[] selected = [QueuedPrompt, QueuedPrompt, UserPrompt, UserPrompt, QueuedPrompt];
        (string, string)[] records = [
            (QueuedPrompt, CheckBody), (UserPrompt, CheckBody),
            (QueuedPrompt, head + "q"), (UserPrompt, head + "u"), (UserPrompt, unknownBody),
            (QueuedPrompt, otherBody), (UserPrompt, otherBody)];
        await RecordTurnAsync(h, records);
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        await using var fresh = fixture.CreateContext();
        var rows = await fresh.SessionQueuedMessages.AsNoTracking().Where(m => ids.Contains(m.Id))
            .OrderBy(m => m.Sequence).ToListAsync();
        rows.Select(m => m.Id).ShouldBe(ids);
        rows[0].SourceTaskId.ShouldBeNull();
        rows[0].ConversationKey.ShouldBe(AgentTaskCheckService.ConversationKey(task));
        rows[^1].SourceTaskId.ShouldBe(task);
        rows[^1].ConversationKey.ShouldNotBe(rows[0].ConversationKey);
        await AssertTurnAsync(h, 1, rows.Max(m => m.LastDeliveryStartedAt!.Value), records);
        for (var i = 0; i < ids.Length; i++)
        {
            rows[i].Status.ShouldBe(QueuedMessageStatus.Sent);
            rows[i].DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
            AssertAttempt(h, rows[i], 1);
            probe.AssertLate(h.SessionId, ids[i], selected[i]);
        }
        AssertNoInput(h);
        probe.AssertSaved(DeliveryVerdict.LateConfirmed, ids);
        (Guid, Guid?)[] expected = [(primary, task), (queued, null), (ui, null), (unknown, null), (other, task)];
        probe.AssertEvents(h.SessionId, expected);

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        AssertNoInput(h);
        probe.AssertEvents(h.SessionId, expected);
    }

    [Test]
    public async Task C2245_FailedSaveRetry()
    {
        var probe = new ConfirmationProbe();
        await using var fixture = await probe.CreateHandoffAsync();
        var h = fixture.H;
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var task = Guid.NewGuid();
        var id = await SeedAttemptAsync(h, task, CheckBody);
        var original = await ReadRowAsync(h, id);
        await RecordTurnAsync(h, (UserPrompt, CheckBody));
        probe.RefuseOnce = id;
        await Should.ThrowAsync<RefusedVerdictException>(() =>
            h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None));

        probe.Refusals.ShouldBe(1);
        probe.AssertNoVerdictSaved();
        probe.AssertLate(h.SessionId, id, UserPrompt);
        var pending = await ReadRowAsync(h, id);
        pending.Status.ShouldBe(QueuedMessageStatus.Pending);
        pending.DeliveryVerdict.ShouldBeNull();
        AssertAttempt(h, pending, 1, original);
        AssertNoInput(h);
        var afterRefusal = probe.Count(id);

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        var committed = await ReadRowAsync(h, id);
        committed.Status.ShouldBe(QueuedMessageStatus.Sent);
        committed.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        AssertAttempt(h, committed, 1, original);
        await AssertTurnAsync(h, 1, original.LastDeliveryStartedAt!.Value, (UserPrompt, CheckBody));
        AssertNoInput(h);
        probe.AssertLate(h.SessionId, id, UserPrompt);
        new[] { afterRefusal, probe.Count(id) }.ShouldBe([0, 1], "Check counts after refused save and retry");
        probe.AssertSaved(DeliveryVerdict.LateConfirmed, id);
        probe.AssertEvents(h.SessionId, (id, task));

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        AssertNoInput(h);
        probe.AssertEvents(h.SessionId, (id, task));
    }

    [Test]
    public async Task C2245_SpillReceipt()
    {
        var probe = new ConfirmationProbe();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var spill = await DeliveredSpillFixture.CreateAsync(schema.ConnectionString,
            interceptor: probe, configureServices: probe.Register);
        var h = spill.H;
        var task = Guid.NewGuid();
        await spill.EnqueueSpillAsync(QueuedMessageOrigin.Check, deliverIfIdle: false);
        await using (var db = spill.Db())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
            row.SourceTaskId = task;
            row.ConversationKey = AgentTaskCheckService.ConversationKey(task);
            await db.SaveChangesAsync();
        }
        await spill.FlushAsync();
        await spill.CaptureScreenAsync();
        var id = spill.Before.Id;
        probe.AssertSaved(DeliveryVerdict.Delivered, id);
        probe.AssertEvents(h.SessionId, (id, null));

        // Leave another owed Check in the same scan without a matching prompt.
        var other = await h.SeedPendingMessageAsync(CheckBody, origin: QueuedMessageOrigin.Check,
            deliveryAttempts: 1, status: QueuedMessageStatus.Sent, deliveryVerdict: DeliveryVerdict.Delivered,
            lastDeliveryStartedAt: h.Now, conversationKey: AgentTaskCheckService.ConversationKey(Guid.NewGuid()));
        const string retained = "the other Check still owns its bytes";
        await using (var db = spill.Db())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == other);
            row.RemoteSpillRelativePath = TypedBodySpill.InboxRelativePath(other.ToString("D"));
            row.RemoteSpillBody = retained;
            await db.SaveChangesAsync();
        }

        var receipt = await spill.PublishAsync(spill.Captured.Single(), UserPrompt, h.Now);
        receipt.Sequence.ShouldBe(1);
        receipt.Timestamp!.Value.ShouldBeGreaterThanOrEqualTo(spill.Before.LastDeliveryStartedAt!.Value);
        var from = h.Now;
        for (var pass = 1; pass <= 2; pass++)
        {
            await spill.FlushAsync();
            await spill.ReleasedAsync($"release pass {pass}", from);
            var untouched = await ReadRowAsync(h, other);
            untouched.Status.ShouldBe(QueuedMessageStatus.Sent);
            untouched.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            untouched.RemoteSpillBody.ShouldBe(retained);
            probe.AssertSaved(DeliveryVerdict.LateConfirmed, id);
            probe.AssertEvents(h.SessionId, (id, task), (other, null));
        }
    }
}
