using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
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
    [Arguments("local, another session's row", false, Mismatch)]
    [Arguments("remote, another session's row", false, Mismatch)]
    [Arguments("remote, text held, another session's row", false, Mismatch)]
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
        if (arm.Contains("file gone") || arm.Contains("cannot be read")) File.Delete(file);
        if (arm.Contains("cannot be read")) Directory.CreateDirectory(file);
        if (arm.Contains("another text in the file")) await File.WriteAllTextAsync(file, note.Body + " and more");
        if (arm.Contains("another digest")) row.ContentDigest = "another";
        if (arm.Contains("not released")) row.DeliveryVerdict = DeliveryVerdict.NoTranscriptRecord;
        if (arm.Contains("text held")) row.RemoteSpillBody = arm.Contains("another text") ? "another text" : note.Body;
        if (arm.Contains("stuck before")) note.LastErrorCode = Mismatch;
        if (arm.Contains("no prompt")) db.TranscriptEntries.Remove(prompt);
        if (arm.Contains("another session"))
        {
            // The file and the prompt are still those of the note's parent.
            var other = new AgentSession
            {
                Id = Guid.NewGuid(), DefinitionName = session.DefinitionName, AgentKind = session.AgentKind, Status = session.Status,
                Cwd = session.Cwd, RunnerCwd = session.RunnerCwd,
                RunnerId = session.RunnerId, RunnerStoreId = session.RunnerStoreId, CreatedAt = session.CreatedAt, StartedAt = session.StartedAt,
            };
            db.AgentSessions.Add(other);
            row.AgentSessionId = other.Id;
        }
        await db.SaveChangesAsync();

        await ReconcileAsync(schema.ConnectionString, h, note.Id);

        var after = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id);
        (after.State, after.LastErrorCode).ShouldBe((confirmed ? LandNotificationState.Confirmed : LandNotificationState.AwaitingReceipt, error));
        after.ConfirmingPromptSequence.ShouldBe(confirmed ? prompt.Sequence : null);
        (await new AttentionStore(db).ListUnconfirmedLandNotesAsync(100, 100, CancellationToken.None)).Any(n => n.Id == note.Id).ShouldBe(!confirmed);
        h.Adapter.SubmittedBodies.Count.ShouldBe(1, "looking for a receipt types nothing");
    }

    private static async Task ReconcileAsync(string connection, BridgeQueueHarness h, Guid id)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        await new AgentTaskLandNotificationService(new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue,
            new CompletionNoteFlushQueue(), h.Runtime, TimeProvider.System).ReconcileAsync(id, CancellationToken.None);
    }
}
