using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9LandNoteExpirySweepStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Open_aged_notes_are_paged_by_id_after_the_cursor_and_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = Phase9Rows.Task(At);
        db.AgentTasks.Add(task);
        var cutoff = At.AddDays(-7);
        AgentTaskLandNotification Note(LandNotificationState state, DateTime created)
        {
            var own = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.LandRequested, At = At };
            db.AgentTaskEvents.Add(own);
            var note = new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = own.Id, Body = "note", Kind = LandNotificationKind.Outcome,
                State = state, CreatedAt = created, NextAttemptAt = created,
            };
            db.AgentTaskLandNotifications.Add(note);
            return note;
        }
        var eligible = new List<AgentTaskLandNotification>();
        for (var i = 0; i < ILandNoteExpirySweepStore.PageSize + 2; i++)
            eligible.Add(Note(i % 2 == 0 ? LandNotificationState.AwaitingReceipt : LandNotificationState.DestinationUnavailable,
                i == 0 ? cutoff : cutoff.AddDays(-1)));
        Note(LandNotificationState.AwaitingReceipt, cutoff.AddSeconds(1));
        Note(LandNotificationState.Queued, cutoff.AddDays(-1));
        Note(LandNotificationState.Confirmed, cutoff.AddDays(-1));
        Note(LandNotificationState.LegacyUnverified, cutoff.AddDays(-1));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new LandNoteExpirySweepStore(db);
        var eligibleIds = eligible.Select(n => n.Id).ToList();
        var expected = await db.AgentTaskLandNotifications.AsNoTracking().Where(n => eligibleIds.Contains(n.Id))
            .OrderBy(n => n.Id).Select(n => n.Id).ToListAsync();

        var first = await store.ListOpenAgedNoteIdsAsync(cutoff, null, default);
        first.ShouldBe(expected.Take(ILandNoteExpirySweepStore.PageSize).ToList());
        var second = await store.ListOpenAgedNoteIdsAsync(cutoff, first[^1], default);
        second.ShouldBe(expected.Skip(ILandNoteExpirySweepStore.PageSize).ToList());
        (await store.ListOpenAgedNoteIdsAsync(cutoff, expected[^1], default)).ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
