using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TrackerCardStatePushStoreTests
{
    [Test]
    public async Task Card_loads_tracked_with_its_push_graph_and_the_cursor_stamp_saves()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = "phase9 push " + Guid.NewGuid().ToString("N"),
            GitRepositoryUrl = "https://example.test/phase9.git", CreatedAt = now, UpdatedAt = now,
        };
        var board = new Board
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, Name = "phase9 push", TrackerKind = TrackerKind.GitHubIssues,
            CreatedAt = now, UpdatedAt = now,
        };
        var backlog = Column(board.Id, "backlog", 0, CardStatus.Backlog, terminal: false, now);
        var done = Column(board.Id, "done", 1, CardStatus.Done, terminal: true, now);
        var definition = new BoardWorkflowDefinition
        {
            Id = Guid.NewGuid(), BoardId = board.Id, Version = 1, Name = "Tracked", Content = "---\n---\nWork.",
            IsActive = true, CreatedAt = now, UpdatedAt = now,
        };
        var card = new Card
        {
            Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = done.Id, Identifier = "CARD-0347",
            Title = "push", Status = CardStatus.Done, RevisionCount = 1, CreatedAt = now, UpdatedAt = now,
        };
        var issueRef = new ExternalIssueRef
        {
            Id = Guid.NewGuid(), CardId = card.Id, TrackerKind = TrackerKind.GitHubIssues, ExternalId = "acme/app#1",
            ExternalKey = "#1", Url = "https://github.test/acme/app/1", RawPayloadJson = "{}", LastSyncedAt = now,
            Origin = ExternalIssueOrigin.ExternalImport, LastKnownExternalState = "open",
        };
        var revision = new CardRevision
        {
            Id = Guid.NewGuid(), CardId = card.Id, RevisionNumber = 1, Kind = CardRevisionKind.Reopen,
            EditedBy = "operator", CreatedAt = now,
        };
        writer.AddRange(project, board, backlog, done, definition, card, issueRef, revision);
        await writer.SaveChangesAsync();

        var store = new TrackerCardStatePushStore(reader);
        (await store.FindCardForPushAsync(Guid.NewGuid(), default)).ShouldBeNull();
        var loaded = (await store.FindCardForPushAsync(card.Id, default)).ShouldNotBeNull();
        loaded.ExternalIssueRef.ShouldNotBeNull().Id.ShouldBe(issueRef.Id);
        loaded.BoardColumn.Id.ShouldBe(done.Id);
        loaded.Board.Columns.Select(c => c.Id).ShouldBe(new[] { backlog.Id, done.Id }, ignoreOrder: true);
        loaded.Board.WorkflowDefinitions.ShouldHaveSingleItem().Id.ShouldBe(definition.Id);
        loaded.Revisions.ShouldHaveSingleItem().Id.ShouldBe(revision.Id);
        reader.Entry(loaded.ExternalIssueRef).State.ShouldBe(EntityState.Unchanged);

        // The service stamps the tracked ref and commits through the unit of work over the same context.
        var stampedAt = new DateTime(2026, 8, 24, 12, 0, 0, DateTimeKind.Utc);
        loaded.ExternalIssueRef.LastKnownExternalState = "closed";
        loaded.ExternalIssueRef.LastOutboundSyncedAt = stampedAt;
        await new EfUnitOfWork(reader).SaveAsync(default);

        var saved = await observer.ExternalIssueRefs.AsNoTracking().SingleAsync(r => r.Id == issueRef.Id);
        saved.LastKnownExternalState.ShouldBe("closed");
        saved.LastOutboundSyncedAt.ShouldBe(stampedAt);
    }

    private static BoardColumn Column(Guid boardId, string key, int order, CardStatus status, bool terminal, DateTime now) => new()
    {
        Id = Guid.NewGuid(), BoardId = boardId, StateKey = key, Name = key, ColumnOrder = order, CardStatus = status,
        IsTerminal = terminal, CreatedAt = now, UpdatedAt = now,
    };
}
