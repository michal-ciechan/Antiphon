using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TaskSupervisionNoticeWriterStoreTests
{
    [Test]
    public async Task Writer_reads_see_staged_and_stored_notices_the_newest_parent_generation_and_the_bounded_frontier()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var parent = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var storedEvent = Guid.NewGuid();
        db.AgentSessions.Add(session);
        db.TaskSupervisionNotices.AddRange(
            Notice(taskId, storedEvent, TaskSupervisionNoticePurpose.FailureDelegate, at, null, null),
            Notice(taskId, Guid.NewGuid(), TaskSupervisionNoticePurpose.CeilingParent, at, parent, at.AddMinutes(1)),
            Notice(taskId, Guid.NewGuid(), TaskSupervisionNoticePurpose.CeilingParent, at.AddMinutes(5), parent, at.AddMinutes(2)),
            Notice(taskId, Guid.NewGuid(), TaskSupervisionNoticePurpose.CeilingParent, at.AddMinutes(9), Guid.NewGuid(), at.AddMinutes(3)));
        db.TranscriptEntries.AddRange(Entry(session.Id, 2, at), Entry(session.Id, 7, at.AddMinutes(1)), Entry(session.Id, 11, null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new TaskSupervisionNoticeWriterStore(db);
        (await store.HasFailureNoticeAsync(taskId, 1, storedEvent, default)).ShouldBeTrue("stored");
        var stagedEvent = Guid.NewGuid();
        (await store.HasFailureNoticeAsync(taskId, 1, stagedEvent, default)).ShouldBeFalse();
        store.Add(Notice(taskId, stagedEvent, TaskSupervisionNoticePurpose.FailureDelegate, at, null, null));
        (await store.HasFailureNoticeAsync(taskId, 1, stagedEvent, default)).ShouldBeTrue("staged in this unit of work");
        (await store.HasFailureNoticeAsync(taskId, 2, storedEvent, default)).ShouldBeFalse("another attempt");

        (await store.FindCeilingParentGenerationAsync(taskId, 1, parent, default)).ShouldBe(at.AddMinutes(2));
        (await store.FindCeilingParentGenerationAsync(taskId, 1, null, default)).ShouldBeNull();
        (await store.FindSessionAsync(session.Id, default)).ShouldNotBeNull().Id.ShouldBe(session.Id);
        (await store.MaxTranscriptSequenceAsync(session.Id, historical: false, at, default)).ShouldBe(11);
        (await store.MaxTranscriptSequenceAsync(session.Id, historical: true, at, default)).ShouldBe(2);
        (await store.MaxTranscriptSequenceAsync(Guid.NewGuid(), historical: false, at, default)).ShouldBeNull();

        store.RuntimeActionFenceGeneration.ShouldBeNull("no runtime-action fence is set on this context");
    }

    private static TaskSupervisionNotice Notice(Guid taskId, Guid sourceEventId, TaskSupervisionNoticePurpose purpose,
        DateTime created, Guid? parent, DateTime? parentStartedAt) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, Attempt = 1, SourceEventId = sourceEventId, Purpose = purpose,
        ParentSessionId = parent, ParentStartedAt = parentStartedAt, Body = "notice", Digest = "d", CreatedAt = created,
        NextAttemptAt = created,
    };

    private static TranscriptEntry Entry(Guid sessionId, long sequence, DateTime? timestamp) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Timestamp = timestamp,
        Uuid = Guid.NewGuid().ToString("N"), Kind = "assistant_text", CreatedAt = DateTime.UnixEpoch.AddDays(1),
    };
}
