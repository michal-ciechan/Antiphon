using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ExpectationWatchdogStatusStoreTests
{
    [Test]
    public async Task Board_state_episode_nudge_card_and_task_reads_page_and_project_as_the_status_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3911");
        var (otherBoardId, otherCardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3912");
        var channel = new ChatChannel
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = "phase9-status", Kind = ChatChannelKind.Direct,
            Enabled = true, CreatedAt = now, UpdatedAt = now,
        };
        db.ChatChannels.Add(channel);
        db.ExpectationWatchStates.Add(new ExpectationWatchState
        {
            Id = Guid.NewGuid(), DirectiveId = "status", ConfigDigest = new string('d', 64), LastSuccessfulScanAt = now,
            LastObservationError = "probe", UpdatedAt = now,
        });
        ExpectationEpisode Episode(string directive, string subject, DateTime first) => new()
        {
            Id = Guid.NewGuid(), DirectiveId = directive, Kind = ExpectationEpisodeKind.CapacityDeficit, SubjectKey = subject,
            FirstObservedAt = first, LastObservedAt = first.AddMinutes(1), Evidence = "e-" + subject,
            ConfigDigest = new string('d', 64),
        };
        var oldest = Episode("status", "a", now.AddMinutes(-3));
        var middle = Episode("status", "b", now.AddMinutes(-2));
        var newest = Episode("status", "c", now.AddMinutes(-1));
        db.ExpectationEpisodes.AddRange(oldest, middle, newest, Episode("other", "d", now));
        var comment = new CardComment { Id = Guid.NewGuid(), CardId = cardId, Body = "audit", Author = "watchdog", CreatedAt = now };
        db.CardComments.Add(comment);
        ExpectationNudge Nudge(string directive, int ordinal, DateTime created) => new()
        {
            Id = Guid.NewGuid(), DirectiveId = directive, Ordinal = ordinal, Body = "prompt " + ordinal,
            BodyDigest = new string('a', 64), AuditCommentId = comment.Id, CreatedAt = created,
            AttemptState = ExpectationAttemptState.Attempting, OperatorOutboxState = ExpectationOperatorOutboxState.Due,
            OperatorAttemptCount = ordinal,
        };
        var firstNudge = Nudge("status", 1, now.AddMinutes(-2));
        var secondNudge = Nudge("status", 2, now.AddMinutes(-1));
        db.ExpectationNudges.AddRange(firstNudge, secondNudge, Nudge("other", 1, now));
        var running = Phase9Rows.Task(now, cardId: cardId, status: AgentTaskStatus.Working);
        running.RunnerId = "server2";
        var queued = Phase9Rows.Task(now, cardId: cardId, status: AgentTaskStatus.Queued);
        db.AgentTasks.AddRange(running, queued, Phase9Rows.Task(now, cardId: otherCardId), Phase9Rows.Task(now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ExpectationWatchdogStatusStore(db);

        (await store.FindBoardIdAsync(boardId, default)).ShouldBe(boardId);
        (await store.FindBoardIdAsync(Guid.NewGuid(), default)).ShouldBe(Guid.Empty);
        var directive = new ExpectationDirectiveSettings { Id = "status", BoardId = boardId, OperatorChannelId = channel.Id };
        var timing = new ExpectationTimingSettings();
        (await store.ResolveConfigDigestAsync(directive, timing, default))
            .ShouldBe(ExpectationDirectiveDigest.Compute(directive, timing, "telegram\u001fphase9-status"));
        (await store.ResolveConfigDigestAsync(new ExpectationDirectiveSettings { Id = "status", BoardId = boardId }, timing, default))
            .ShouldBe(ExpectationDirectiveDigest.Compute(new ExpectationDirectiveSettings { Id = "status", BoardId = boardId }, timing, null));
        var state = (await store.FindWatchStateAsync("status", default)).ShouldNotBeNull();
        (state.LastSuccessfulScanAt, state.LastObservationError).ShouldBe((now, "probe"));
        (await store.FindWatchStateAsync("missing", default)).ShouldBeNull();
        (await store.ListEpisodesAsync("status", 0, 1, default)).ShouldBe(
        [
            new ExpectationStatusEpisode(newest.Id, "c", "CapacityDeficit", newest.FirstObservedAt, newest.LastObservedAt, null, "e-c"),
            new ExpectationStatusEpisode(middle.Id, "b", "CapacityDeficit", middle.FirstObservedAt, middle.LastObservedAt, null, "e-b"),
        ]);
        (await store.ListEpisodesAsync("status", 2, 5, default)).Select(e => e.Id).ShouldBe([oldest.Id]);
        var nudges = await store.ListNudgesAsync("status", 0, 1, default);
        nudges.ShouldBe([new ExpectationStatusNudge(secondNudge.Id, 2, secondNudge.CreatedAt, "Attempting", null, null, null,
            null, null, null, "Due", 2, null, null, comment.Id)]);
        (await store.ListNudgesAsync("status", 1, 5, default)).Select(n => n.Id).ShouldBe([firstNudge.Id]);
        (await store.ListBoardCardIdsAsync(boardId, default)).ShouldBe([cardId]);
        (await store.ListCardTasksAsync([cardId], default)).OrderBy(t => t.Status).ShouldBe(
            [new ExpectationStatusTaskRow(null, AgentTaskStatus.Queued), new ExpectationStatusTaskRow("server2", AgentTaskStatus.Working)]);
        (await store.ListCardTasksAsync([], default)).ShouldBeEmpty();
        _ = otherBoardId;
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
