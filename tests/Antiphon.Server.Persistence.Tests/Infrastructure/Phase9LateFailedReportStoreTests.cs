using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9LateFailedReportStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Session_transcript_task_card_and_notice_reads_match_the_forwarder()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9701");
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Failed, At);
        session.EndedAt = At.AddMinutes(3);
        var live = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var parent = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var task = Phase9Rows.Task(At, session.Id, cardId, AgentTaskRole.Code, AgentTaskStatus.Failed);
        task.WorktreeBranch = "feat/late";
        var dispatched = At.AddMinutes(1);
        AgentTask Newer(int minutes, Action<AgentTask> shape)
        {
            var row = Phase9Rows.Task(At.AddMinutes(minutes));
            shape(row);
            return row;
        }
        var sameRole = Newer(5, t => { t.CardId = cardId; t.Role = AgentTaskRole.Code; });
        var followUp = Newer(4, t => t.FollowUpOfTaskId = task.Id);
        var sameBranch = Newer(6, t => t.WorktreeBranch = "feat/late");
        var otherRole = Newer(7, t => { t.CardId = cardId; t.Role = AgentTaskRole.Review; });
        var tooOld = Newer(0, t => t.FollowUpOfTaskId = task.Id);
        TranscriptEntry Entry(Guid sessionId, long sequence, string kind, string? text = null, string? call = null) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind, Text = text, ApiCallId = call,
            CreatedAt = At,
        };
        db.AddRange(session, live, parent, task, sameRole, followUp, sameBranch, otherRole, tooOld,
            Entry(session.Id, 1, TranscriptKinds.UserPrompt, "go"),
            Entry(session.Id, 2, TranscriptKinds.AssistantText, "a", "call-1"),
            Entry(session.Id, 3, TranscriptKinds.AssistantText, null, "call-1"),
            Entry(session.Id, 4, TranscriptKinds.AssistantText, "b", "call-2"),
            Entry(session.Id, 5, TranscriptKinds.AssistantText, "c", "call-1"),
            Entry(session.Id, 6, TranscriptKinds.TurnEnd, null, "call-1"),
            Entry(parent.Id, 9, TranscriptKinds.UserPrompt, "p"));
        var noticeId = Guid.NewGuid();
        var sourceEvent = Guid.NewGuid();
        db.TaskSupervisionNotices.Add(new TaskSupervisionNotice
        {
            Id = noticeId, TaskId = task.Id, Attempt = 1, SourceEventId = sourceEvent,
            Purpose = TaskSupervisionNoticePurpose.LateFailedParent, Body = "b", Digest = "d", CreatedAt = At, NextAttemptAt = At,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new LateFailedReportStore(db);

        (await store.FindEndedAtAsync(session.Id, session.StartedAt, default)).ShouldBe(session.EndedAt);
        (await store.FindEndedAtAsync(session.Id, session.StartedAt.AddSeconds(1), default)).ShouldBeNull("another generation");
        (await store.FindEndedAtAsync(live.Id, live.StartedAt, default)).ShouldBeNull("not ended");
        (await store.MaxSessionSequenceAsync(session.Id, default)).ShouldBe(6);
        (await store.MaxSessionSequenceAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.MaxParentSequenceAsync(parent.Id, default)).ShouldBe(9);
        (await store.LateParentNoticeExistsAsync(task.Id, 1, sourceEvent, default)).ShouldBeTrue();
        (await store.LateParentNoticeExistsAsync(task.Id, 2, sourceEvent, default)).ShouldBeFalse();
        (await store.ListNewerTaskIdsAsync(task, dispatched, default)).ShouldBe(
            new[] { followUp, sameRole, sameBranch }.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).Select(t => t.Id).ToList());
        (await store.FindBoardIdAsync(cardId, default)).ShouldBe(boardId);
        (await store.FindApiCallIdAsync(session.Id, 6, default)).ShouldBe("call-1");
        (await store.ListReportRowsAsync(session.Id, 1, "call-1", 6, null, default)).Select(r => r.Sequence).ShouldBe([2L, 5L]);
        (await store.ListReportRowsAsync(session.Id, 1, "call-1", 6, 5, default)).Select(r => r.Sequence).ShouldBe([2L]);
        (await store.ListReportRowsAsync(session.Id, 1, null, 5, null, default)).Select(r => r.Sequence).ShouldBe([2L, 4L]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddNotice(new TaskSupervisionNotice
        {
            Id = Guid.NewGuid(), TaskId = task.Id, Attempt = 2, SourceEventId = sourceEvent,
            Purpose = TaskSupervisionNoticePurpose.LateFailedParent, Body = "b", Digest = "d", CreatedAt = At, NextAttemptAt = At,
        });
        await db.SaveChangesAsync();
        (await store.LateParentNoticeExistsAsync(task.Id, 2, sourceEvent, default)).ShouldBeTrue();
    }
}
