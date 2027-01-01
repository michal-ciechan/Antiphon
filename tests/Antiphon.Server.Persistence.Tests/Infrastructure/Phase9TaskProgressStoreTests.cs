using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TaskProgressStoreTests
{
    [Test]
    public async Task Progress_reads_project_the_rows_receipts_and_pending_delegations_of_one_session()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        db.AgentSessions.AddRange(session, other);
        db.TranscriptEntries.AddRange(
            new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Kind = TranscriptKinds.ToolCall,
                Uuid = Guid.NewGuid().ToString("N"), ToolName = "Read", ToolInput = "{}", Timestamp = at.AddMinutes(2), CreatedAt = at,
            },
            new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 2, Kind = TranscriptKinds.ToolResult,
                Uuid = Guid.NewGuid().ToString("N"), Text = "result", CreatedAt = at.AddMinutes(3),
            },
            new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 3, Kind = TranscriptKinds.UserPrompt,
                Uuid = Guid.NewGuid().ToString("N"), Text = "a long prompt", CreatedAt = at.AddMinutes(4),
            },
            new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 4, Kind = TranscriptKinds.AssistantText,
                Uuid = Guid.NewGuid().ToString("N"), Text = "before the task", Timestamp = at.AddSeconds(119), CreatedAt = at.AddMinutes(9),
            },
            new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = other.Id, Sequence = 1, Kind = TranscriptKinds.ToolCall,
                Uuid = Guid.NewGuid().ToString("N"), CreatedAt = at,
            });
        db.TaskSupervisionNotices.AddRange(
            Notice(session.Id, 7), Notice(session.Id, null), Notice(other.Id, 9));
        db.SessionQueuedMessages.AddRange(
            Message(session.Id, QueuedMessageOrigin.Delegation, QueuedMessageStatus.Pending),
            Message(session.Id, QueuedMessageOrigin.Delegation, QueuedMessageStatus.Pending),
            Message(session.Id, QueuedMessageOrigin.Ui, QueuedMessageStatus.Pending),
            Message(session.Id, QueuedMessageOrigin.Delegation, QueuedMessageStatus.Sent),
            Message(other.Id, QueuedMessageOrigin.Delegation, QueuedMessageStatus.Pending));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new TaskProgressStore(db);
        (await store.LoadTranscriptAsync(session.Id, at.AddMinutes(2), default)).OrderBy(r => r.Sequence).ToList().ShouldBe(
            new List<Antiphon.Server.Application.Interfaces.TaskProgressTranscriptRow>
            {
                new(1, TranscriptKinds.ToolCall, "Read", "{}", null, at.AddMinutes(2)),
                new(2, TranscriptKinds.ToolResult, null, null, "result", at.AddMinutes(3)),
                new(3, TranscriptKinds.UserPrompt, null, null, null, at.AddMinutes(4)),
            }, "the clock is the timestamp, else the created time");
        (await store.ListSupervisionPromptSequencesAsync(session.Id, default)).ShouldBe([7L]);
        (await store.CountPendingDelegationsAsync(session.Id, default)).ShouldBe(2);
        (await store.IsWorkingAsync(other.Id, default)).ShouldBeTrue("an activity row and no turn end is Working");
        (await store.IsWorkingAsync(Guid.NewGuid(), default)).ShouldBeFalse("an empty transcript is idle");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static TaskSupervisionNotice Notice(Guid recipient, long? confirming) => new()
    {
        Id = Guid.NewGuid(), TaskId = Guid.NewGuid(), Attempt = 1, SourceEventId = Guid.NewGuid(),
        Purpose = TaskSupervisionNoticePurpose.FailureDelegate, RecipientSessionId = recipient,
        ConfirmingPromptSequence = confirming, Body = "notice", Digest = "d", CreatedAt = DateTime.UnixEpoch,
        NextAttemptAt = DateTime.UnixEpoch,
    };

    private static SessionQueuedMessage Message(Guid sessionId, QueuedMessageOrigin origin, QueuedMessageStatus status) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Body = "note", Origin = origin, Status = status,
    };
}
