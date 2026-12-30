using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.LandReceiptFixture;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2880: the queue types a long land note as a pointer to an inbox file and drops the text once the pointer is a
/// complete UserPrompt. The note must then find its receipt, also when no file is left that this server can read.
/// </summary>
[Category("Integration")]
public sealed class AgentTaskLandReceiptPointerTests
{
    private const string Mismatch = "queue_pointer_content_mismatch";
    private const string Expired = AgentTaskLandNotificationService.ReceiptExpiredCode;

    [Test]
    [Arguments("local", true, null)]
    [Arguments("local, file gone", true, null)]
    [Arguments("remote", true, null)]
    [Arguments("remote, text held", true, null)]
    [Arguments("remote, stuck before", true, null)]
    [Arguments("local, another text in the file", false, Mismatch)]
    [Arguments("local, the file cannot be read", false, Mismatch)]
    [Arguments("local, file gone, another digest", false, Mismatch)]
    [Arguments("local, file gone, not released by a receipt", false, Mismatch)]
    [Arguments("remote, another text held", false, Mismatch)]
    [Arguments("remote, another digest", false, Mismatch)]
    [Arguments("local, moved", true, null)]
    [Arguments("remote, moved", true, null)]
    [Arguments("remote, text held, moved", true, null)]
    [Arguments("remote, stuck before, moved, past the expiry", true, null)]
    [Arguments("remote, wrapped, moved, past the expiry", true, null)]
    [Arguments("local, wrapped, moved, another text in the file", false, Mismatch)]
    [Arguments("remote, wrapped, moved, another digest", false, Mismatch)]
    [Arguments("local, moved, another digest", false, Mismatch)]
    [Arguments("remote, moved, another digest", false, Mismatch)]
    [Arguments("remote, text held, moved, another digest", false, Mismatch)]
    [Arguments("local, moved, another text in the file", false, Mismatch)]
    [Arguments("local, moved, prompt in the old session", false, null)]
    [Arguments("remote, moved, prompt in the old session", false, null)]
    [Arguments("remote, text held, moved, prompt in the old session", false, null)]
    [Arguments("local, another text in the file, past the expiry", false, Expired)]
    [Arguments("local, moved, another text in the file, past the expiry", false, Expired)]
    [Arguments("remote, another text held, past the expiry", false, Expired)]
    [Arguments("local, the file cannot be read, past the expiry", false, Mismatch)]
    [Arguments("local, moved, the file cannot be read, past the expiry", false, Mismatch)]
    [Arguments("local, the file cannot be read, no prompt, past the expiry", false, Expired)]
    [Arguments("local, file gone, past the expiry", true, null)]
    [Arguments("remote, stuck before, no prompt", false, null)]
    public async Task C2880_A_note_typed_as_a_pointer_is_confirmed_by_its_own_receipt_only(string arm, bool confirmed, string? error)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = false, ConnectionString = schema.ConnectionString, ConfigureServices = s => s.AddSingleton<RemoteSpillCourier>(),
        });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        session.Cwd = h.TempRoot;
        if (arm.StartsWith("remote"))
            (session.RunnerId, session.RunnerStoreId, session.RunnerCwd) = ("c2880-runner", Guid.NewGuid(), "/runner/only/c2880");
        await db.SaveChangesAsync();
        var note = await SeedAsync(db, h.SessionId);
        await ReconcileAsync(schema.ConnectionString, h, note.Id);
        await h.MarkIdleAsync();
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        db.ChangeTracker.Clear();
        note = await db.AgentTaskLandNotifications.SingleAsync(n => n.Id == note.Id);
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.SourceLandNotificationId == note.Id);
        (OwnedSpillPointer.Is(row), row.RemoteSpillBody, row.DeliveryVerdict).ShouldBe((true, null, DeliveryVerdict.Delivered));
        var prompt = await db.TranscriptEntries.SingleAsync(t =>
            t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.UserPrompt && t.Text == row.Body);
        var file = TypedBodySpill.InboxAbsolutePath(h.TempRoot, row.Id.ToString("D"));
        if (arm.Contains("wrapped"))
        {
            prompt.Kind = TranscriptKinds.QueuedUserPrompt;
            prompt.Text = $"<pasted_content id=\"6768\">\n{row.Body}\n</pasted_content id=\"6768\">";
        }
        if (arm.Contains("file gone") || arm.Contains("cannot be read")) File.Delete(file);
        if (arm.Contains("cannot be read")) Directory.CreateDirectory(file);
        if (arm.Contains("another text in the file")) await File.WriteAllTextAsync(file, note.Body + " and more");
        if (arm.Contains("another digest")) row.ContentDigest = "another";
        if (arm.Contains("not released")) row.DeliveryVerdict = DeliveryVerdict.NoTranscriptRecord;
        if (arm.Contains("text held")) row.RemoteSpillBody = arm.Contains("another text") ? "another text" : note.Body;
        if (arm.Contains("stuck before")) note.LastErrorCode = Mismatch;
        if (arm.Contains("no prompt")) db.TranscriptEntries.Remove(prompt);
        if (arm.Contains("past the expiry")) note.CreatedAt = DateTime.UtcNow.AddDays(-30);
        if (arm.Contains("moved"))
        {
            // What a new conversation of the standing agent leaves behind: the row, and what was typed for it, is there.
            var other = new AgentSession
            {
                Id = Guid.NewGuid(), DefinitionName = session.DefinitionName, AgentKind = session.AgentKind, Status = session.Status,
                Cwd = session.Cwd, RunnerCwd = session.RunnerCwd,
                RunnerId = session.RunnerId, RunnerStoreId = session.RunnerStoreId, CreatedAt = session.CreatedAt, StartedAt = session.StartedAt,
            };
            db.AgentSessions.Add(other);
            row.AgentSessionId = other.Id;
            if (!arm.Contains("old session")) prompt.AgentSessionId = other.Id;
        }
        await db.SaveChangesAsync();

        await ReconcileAsync(schema.ConnectionString, h, note.Id);

        var after = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id);
        (after.State, after.LastErrorCode).ShouldBe((confirmed ? LandNotificationState.Confirmed
            : error == Expired ? LandNotificationState.LegacyUnverified : LandNotificationState.AwaitingReceipt, error));
        after.ConfirmingPromptSequence.ShouldBe(confirmed ? prompt.Sequence : null);
        (await new AttentionStore(db).ListUnconfirmedLandNotesAsync(100, 100, CancellationToken.None)).Any(n => n.Id == note.Id)
            .ShouldBe(!confirmed && error != Expired);
        h.Adapter.SubmittedBodies.Count.ShouldBe(1, "looking for a receipt types nothing");
    }

    /// <summary>The move itself: a Fresh start of the standing agent carries the waiting row, which is then typed there.</summary>
    [Test]
    [Arguments("file there", true)]
    [Arguments("file gone", true)]
    [Arguments("another digest", false)]
    public async Task C2880_A_fresh_start_carries_a_long_note_and_its_pointer_is_confirmed_there(string arm, bool confirmed)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var connection = schema.ConnectionString;
        await using var h = await SystemPromptLaunchWorld.CreateHarnessAsync(true, new()
        {
            ConnectionString = connection, PreserveDatabaseOnDispose = true, ConfigureServices = s => s.AddSingleton<RemoteSpillCourier>(),
        });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var note = await SeedAsync(db, h.SessionId);
        await ReconcileAsync(connection, h, note.Id);
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.Status, SessionStatus.Stopped).SetProperty(s => s.StandingAgentId, h.AgentId));
        SystemPromptLaunchWorld.Factory(h).ConfigureNext.Enqueue(adapter => adapter.OnSubmitted = async body =>
        {
            var id = adapter.StartedSessionId!.Value;
            await BridgeQueueHarness.InsertEntryAsync(id, TranscriptKinds.UserPrompt, body, timestamp: DateTime.UtcNow, connectionString: connection);
            await BridgeQueueHarness.InsertEntryAsync(id, TranscriptKinds.TurnEnd, stopReason: "end_turn", connectionString: connection);
        });

        var successor = Guid.Parse((await SystemPromptLaunchWorld.StartAsync(h, fresh: true)).PersistentSessionId!);
        await h.Queue.FlushSessionAsync(successor, CancellationToken.None);

        successor.ShouldNotBe(h.SessionId);
        db.ChangeTracker.Clear();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.SourceLandNotificationId == note.Id);
        (row.AgentSessionId, OwnedSpillPointer.Is(row), row.DeliveryVerdict).ShouldBe((successor, true, DeliveryVerdict.Delivered));
        row.LastDeliveryBaselineSequence.ShouldBeNull("it is the first message of the new conversation");
        var prompt = await db.TranscriptEntries.SingleAsync(t => t.Kind == TranscriptKinds.UserPrompt && t.Text == row.Body);
        prompt.AgentSessionId.ShouldBe(successor);
        var folder = await db.AgentSessions.Where(s => s.Id == successor).Select(s => s.Cwd).SingleAsync();
        var file = TypedBodySpill.InboxAbsolutePath(folder, row.Id.ToString("D"));
        File.Exists(file).ShouldBeTrue();
        if (arm == "file gone") File.Delete(file);
        if (arm == "another digest") row.ContentDigest = "another";
        await db.SaveChangesAsync();

        await ReconcileAsync(connection, h, note.Id);

        var after = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id);
        (after.State, after.LastErrorCode, after.ConfirmingPromptSequence).ShouldBe(confirmed
            ? (LandNotificationState.Confirmed, null, prompt.Sequence)
            : (LandNotificationState.AwaitingReceipt, Mismatch, null));
        after.ParentSessionId.ShouldBe(h.SessionId, "the note keeps its parent");
    }

    /// <summary>
    /// The first attempt was refunded before a byte was typed, so the file lies in the old folder (or on the runner) and
    /// the row is carried as a pointer. The new conversation starts in another folder and must find the text there.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2880_A_refunded_pointer_that_moves_brings_its_text_along(bool fromRemote)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var connection = schema.ConnectionString;
        await using var h = await SystemPromptLaunchWorld.CreateHarnessAsync(true, new()
        {
            ConnectionString = connection, PreserveDatabaseOnDispose = true, ConfigureServices = s => s.AddSingleton<RemoteSpillCourier>(),
        });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var note = await SeedAsync(db, h.SessionId);
        await ReconcileAsync(connection, h, note.Id);
        var old = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        old.Cwd = Directory.CreateDirectory(Path.Combine(h.TempRoot, "old-folder")).FullName;
        if (fromRemote) (old.RunnerId, old.RunnerStoreId, old.RunnerCwd) = ("c2880-runner", Guid.NewGuid(), "/runner/only/c2880");
        await db.SaveChangesAsync();
        h.Adapter.BeforeConditionalAdmission = (_, _) =>
        {
            h.Adapter.RenderedScreenOverride = ClaudeDialogFixture.CapturedPermissionFrame;
            return Task.CompletedTask;
        };
        await h.MarkIdleAsync();
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        var waiting = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceLandNotificationId == note.Id);
        (waiting.Status, waiting.DeliveryAttempts, OwnedSpillPointer.Is(waiting), waiting.RemoteSpillBody)
            .ShouldBe((QueuedMessageStatus.Pending, 0, true, note.Body), "refunded, already a pointer");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();

        (old.Status, old.StandingAgentId) = (SessionStatus.Stopped, h.AgentId);
        // There is no runner in this test that could say the old process is gone; the start would wait for it.
        (old.RunnerId, old.RunnerStoreId, old.RunnerCwd) = (null, null, null);
        await db.SaveChangesAsync();
        SystemPromptLaunchWorld.Factory(h).ConfigureNext.Enqueue(adapter => adapter.OnSubmitted = async body =>
        {
            var id = adapter.StartedSessionId!.Value;
            await BridgeQueueHarness.InsertEntryAsync(id, TranscriptKinds.UserPrompt, body, timestamp: DateTime.UtcNow, connectionString: connection);
            await BridgeQueueHarness.InsertEntryAsync(id, TranscriptKinds.TurnEnd, stopReason: "end_turn", connectionString: connection);
        });
        var successor = Guid.Parse((await SystemPromptLaunchWorld.StartAsync(h, fresh: true)).PersistentSessionId!);
        await h.Queue.FlushSessionAsync(successor, CancellationToken.None);

        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceLandNotificationId == note.Id);
        (row.AgentSessionId, row.DeliveryVerdict, row.RemoteSpillBody).ShouldBe((successor, DeliveryVerdict.Delivered, null));
        var folder = await db.AgentSessions.Where(s => s.Id == successor).Select(s => s.Cwd).SingleAsync();
        folder.ShouldNotBe(old.Cwd);
        var file = TypedBodySpill.InboxAbsolutePath(folder, row.Id.ToString("D"));
        File.Exists(file).ShouldBeTrue("the agent is told to read it");
        (await File.ReadAllTextAsync(file)).ShouldBe(note.Body);
        await ReconcileAsync(connection, h, note.Id);
        (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id)).State.ShouldBe(LandNotificationState.Confirmed);
    }

    [Test]
    [Arguments("local")]
    [Arguments("remote")]
    [Arguments("legacy wrapped")]
    [Arguments("legacy missing")]
    [Arguments("legacy altered")]
    [Arguments("legacy wrong digest")]
    [Arguments("after input")]
    public async Task C2884_One_spilled_prompt_proves_each_failure_note(string arm)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = false, ConnectionString = schema.ConnectionString, ConfigureServices = s => s.AddSingleton<RemoteSpillCourier>(),
        });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        session.Cwd = h.TempRoot;
        if (arm == "remote")
            (session.RunnerId, session.RunnerStoreId, session.RunnerCwd) = ("c2884-runner", Guid.NewGuid(), "/runner/only/c2884");
        var first = await SeedDeliveryFailureAsync(db, h.SessionId);
        var last = await SeedDeliveryFailureAsync(db, h.SessionId);
        (await db.AgentTasks.SingleAsync(t => t.Id == last.TaskId)).RootTaskId = first.TaskId;
        foreach (var note in new[] { first, last })
        {
            note.Body += new string(note == first ? 'a' : 'b', 540);
            note.ContentDigest = DelegationNoteDigest.Compute(note.Body);
        }
        await db.SaveChangesAsync();
        await ReconcileAsync(schema.ConnectionString, h, first.Id);
        await ReconcileAsync(schema.ConnectionString, h, last.Id);
        await h.MarkIdleAsync();
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        db.ChangeTracker.Clear();
        var rows = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId).OrderBy(m => m.Sequence).ToListAsync();
        rows.Count.ShouldBe(2);
        var wire = h.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        wire.ShouldContain(TypedBodySpill.PointerHeadline);
        rows.ShouldAllBe(r => r.Body == wire && r.DeliveryAttempts == 1 && r.RemoteSpillBody == null);
        var prompt = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.UserPrompt);
        var path = TypedBodySpill.InboxAbsolutePath(h.TempRoot, rows[0].Id.ToString("D"));
        if (arm != "remote") (await File.ReadAllTextAsync(path)).ShouldBe(ChannelPromptFormat.FormatBatch([first.Body], last.Body));
        if (arm == "after input")
        {
            // A hard stop after the prompt arrived but before the queue saved its verdict.
            rows[0].RemoteSpillBody = await File.ReadAllTextAsync(path);
            foreach (var row in rows) row.DeliveryVerdict = null;
        }
        if (arm.StartsWith("legacy"))
        {
            var notes = await db.AgentTaskLandNotifications.OrderBy(n => n.CreatedAt).ToListAsync();
            foreach (var note in notes)
            {
                note.CreatedAt = DateTime.UtcNow.AddDays(-30);
                note.LastErrorCode = note.Id == first.Id ? Mismatch : "queue_payload_changed_unconfirmed";
            }
            if (arm == "legacy wrapped") prompt.Text = $"<pasted_content id=\"12ab\">\n{wire}\n</pasted_content id=\"12ab\">";
            if (arm == "legacy missing") db.TranscriptEntries.Remove(prompt);
            if (arm == "legacy altered") await File.WriteAllTextAsync(path, ChannelPromptFormat.FormatBatch([last.Body], first.Body));
            if (arm == "legacy wrong digest") rows[1].ContentDigest = "wrong";
        }
        await db.SaveChangesAsync();

        var valid = arm is not ("legacy missing" or "legacy altered" or "legacy wrong digest");
        foreach (var id in new[] { last.Id, first.Id })
        {
            await ReconcileAsync(schema.ConnectionString, h, id);
            var after = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == id);
            (after.State, after.LastErrorCode, after.ConfirmingPromptSequence).ShouldBe(valid
                ? (LandNotificationState.Confirmed, null, prompt.Sequence)
                : (LandNotificationState.LegacyUnverified, Expired, null));
        }
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        h.Adapter.SubmittedBodies.Count.ShouldBe(1);
    }

    [Test]
    public async Task C2887_Short_note_is_confirmed_after_Fresh()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var connection = schema.ConnectionString;
        await using var h = await SystemPromptLaunchWorld.CreateHarnessAsync(true, new()
        {
            ConnectionString = connection, PreserveDatabaseOnDispose = true,
        });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var note = await SeedAsync(db, h.SessionId, detail: "short land outcome");
        await ReconcileAsync(connection, h, note.Id);
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.Status, SessionStatus.Stopped).SetProperty(s => s.StandingAgentId, h.AgentId));
        SystemPromptLaunchWorld.Factory(h).ConfigureNext.Enqueue(adapter => adapter.OnSubmitted = async body =>
        {
            var id = adapter.StartedSessionId!.Value;
            await BridgeQueueHarness.InsertEntryAsync(id, TranscriptKinds.UserPrompt, body, timestamp: DateTime.UtcNow, connectionString: connection);
            await BridgeQueueHarness.InsertEntryAsync(id, TranscriptKinds.TurnEnd, stopReason: "end_turn", connectionString: connection);
        });
        var successor = Guid.Parse((await SystemPromptLaunchWorld.StartAsync(h, fresh: true)).PersistentSessionId!);
        successor.ShouldNotBe(h.SessionId);
        await h.Queue.FlushSessionAsync(successor, CancellationToken.None);
        await ReconcileAsync(connection, h, note.Id);
        await h.Queue.FlushSessionAsync(successor, CancellationToken.None);
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.SourceLandNotificationId == note.Id);
        (row.AgentSessionId, row.Body, row.DeliveryAttempts).ShouldBe((successor, note.Body, 1));
        row.LastDeliveryBaselineSequence.ShouldBeNull("an empty conversation has no sequence yet");
        var prompt = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == successor && t.Kind == TranscriptKinds.UserPrompt);
        var after = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id);
        (after.State, after.ParentSessionId, after.ConfirmingPromptSequence).ShouldBe((LandNotificationState.Confirmed, h.SessionId, prompt.Sequence));
    }

    /// <summary>
    /// The first message of a new conversation, with no record in time: the terminal took it, so it is not typed again and
    /// the conversation is not ended. The receipt follows with the record.
    /// </summary>
    [Test]
    public async Task C2887_A_late_record_after_Fresh_does_not_type_the_note_twice()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var connection = schema.ConnectionString;
        await using var h = await SystemPromptLaunchWorld.CreateHarnessAsync(true, new()
        {
            ConnectionString = connection, PreserveDatabaseOnDispose = true,
        });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var note = await SeedAsync(db, h.SessionId, detail: "short land outcome");
        await ReconcileAsync(connection, h, note.Id);
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.Status, SessionStatus.Stopped).SetProperty(s => s.StandingAgentId, h.AgentId));
        FakeAgentProtocolAdapter? terminal = null;
        SystemPromptLaunchWorld.Factory(h).ConfigureNext.Enqueue(adapter => (terminal = adapter).OnSubmitted = _ => Task.CompletedTask);
        var successor = Guid.Parse((await SystemPromptLaunchWorld.StartAsync(h, fresh: true)).PersistentSessionId!);

        await h.Queue.FlushSessionAsync(successor, CancellationToken.None);
        await h.Queue.FlushSessionAsync(successor, CancellationToken.None);

        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceLandNotificationId == note.Id);
        terminal.ShouldNotBeNull().SubmittedBodies.Count(b => b == note.Body).ShouldBe(1);
        (row.Status, row.DeliveryVerdict, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Sent, DeliveryVerdict.Delivered, 1));
        terminal.KillGenerationCalls.ShouldBeEmpty();
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == successor)).Status.ShouldBe(SessionStatus.Running);

        await ReconcileAsync(connection, h, note.Id);
        (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id)).State.ShouldBe(LandNotificationState.AwaitingReceipt);
        await BridgeQueueHarness.InsertEntryAsync(successor, TranscriptKinds.UserPrompt, note.Body, timestamp: DateTime.UtcNow, connectionString: connection);
        await ReconcileAsync(connection, h, note.Id);
        (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id)).State.ShouldBe(LandNotificationState.Confirmed);
    }

    private static async Task ReconcileAsync(string connection, BridgeQueueHarness h, Guid id)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        await new AgentTaskLandNotificationService(new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue,
            new CompletionNoteFlushQueue(), h.Runtime, TimeProvider.System).ReconcileAsync(id, CancellationToken.None);
    }
}
