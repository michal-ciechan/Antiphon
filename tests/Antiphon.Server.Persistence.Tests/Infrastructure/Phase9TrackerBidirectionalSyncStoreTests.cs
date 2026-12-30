using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TrackerBidirectionalSyncStoreTests
{
    [Test]
    public async Task Only_one_context_can_commit_an_issue_creation_attempt_for_a_card()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var first = new AppDbContext(options);
        await using var other = new AppDbContext(options);
        var card = Seed(first, TrackerKind.GitHubIssues).Card;
        await first.SaveChangesAsync();

        var winner = new TrackerBidirectionalSyncStore(first);
        var loser = new TrackerBidirectionalSyncStore(other);
        winner.AddIssueCreationAttempt(card, card.CreatedAt);
        loser.AddIssueCreationAttempt(card, card.CreatedAt);
        (await loser.ReadIssueCreationAttemptsAsync([card.Id], default)).ShouldBeEmpty();

        await first.SaveChangesAsync();
        var conflict = await Should.ThrowAsync<DbUpdateException>(() => other.SaveChangesAsync());
        conflict.InnerException.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        (await winner.ReadIssueCreationAttemptsAsync([card.Id], default)).ShouldBe([card.Id]);
    }

    [Test]
    public async Task Only_one_server_can_release_an_old_attempt_and_never_the_new_one_after_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var first = new AppDbContext(options);
        await using var other = new AppDbContext(options);
        var card = Seed(first, TrackerKind.GitHubIssues).Card;
        var store = new TrackerBidirectionalSyncStore(first);
        store.AddIssueCreationAttempt(card, card.CreatedAt);
        await first.SaveChangesAsync();
        first.ChangeTracker.Clear();
        var limit = card.CreatedAt.AddMinutes(1);

        (await store.ReleaseIssueCreationAttemptAsync(card.Id, card.CreatedAt, default)).ShouldBeFalse("the attempt is too new");
        (await store.ReleaseIssueCreationAttemptAsync(card.Id, limit, default)).ShouldBeTrue();
        store.AddIssueCreationAttempt(card, limit);
        await first.SaveChangesAsync();

        (await new TrackerBidirectionalSyncStore(other).ReleaseIssueCreationAttemptAsync(card.Id, limit, default)).ShouldBeFalse();
        (await store.ReadIssueCreationAttemptsAsync([card.Id], default)).ShouldBe([card.Id]);
    }

    [Test]
    public async Task Tracked_boards_skip_Internal_and_load_their_cards_with_refs_columns_and_revisions()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var tracked = Seed(writer, TrackerKind.GitHubIssues);
        var other = Seed(writer, TrackerKind.GitHubIssues);
        Seed(writer, TrackerKind.Internal);
        await writer.SaveChangesAsync();

        var store = new TrackerBidirectionalSyncStore(reader);
        (await store.LoadTrackedBoardsAsync(null, default)).Select(b => b.Id)
            .ShouldBe(new[] { tracked.Board.Id, other.Board.Id }, ignoreOrder: true);
        var board = (await store.LoadTrackedBoardsAsync(tracked.Board.Id, default)).ShouldHaveSingleItem();
        board.Project.Id.ShouldBe(tracked.Board.ProjectId);
        board.Columns.ShouldHaveSingleItem().Id.ShouldBe(tracked.Column.Id);
        board.WorkflowDefinitions.ShouldHaveSingleItem();
        board.Cards.ShouldBeEmpty();

        await store.LoadCardsAsync(board, default);
        var card = board.Cards.ShouldHaveSingleItem();
        card.Id.ShouldBe(tracked.Card.Id);
        card.ExternalIssueRef.ShouldNotBeNull().ExternalId.ShouldBe(tracked.Ref.ExternalId);
        card.BoardColumn.Id.ShouldBe(tracked.Column.Id);
        card.Revisions.Select(r => r.Id).ShouldBe(new[] { tracked.Revision.Id, tracked.Reopen.Id }, ignoreOrder: true);
        reader.Entry(card.ExternalIssueRef).State.ShouldBe(EntityState.Unchanged);
    }

    [Test]
    public async Task Comment_queries_filter_pending_outbound_and_the_legacy_marker_and_staged_rows_save()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var graph = Seed(writer, TrackerKind.GitHubIssues);
        var sibling = Seed(writer, TrackerKind.GitHubIssues);
        var t0 = new DateTime(2026, 9, 7, 12, 0, 0, DateTimeKind.Utc);
        var later = Comment(graph.Card.Id, CardCommentOrigin.Antiphon, t0.AddMinutes(2));
        var earlier = Comment(graph.Card.Id, CardCommentOrigin.Antiphon, t0.AddMinutes(1));
        var posted = Comment(graph.Card.Id, CardCommentOrigin.Antiphon, t0, externalId: "900");
        var claimed = Comment(graph.Card.Id, CardCommentOrigin.Antiphon, t0, syncedAt: t0);
        var external = Comment(graph.Card.Id, CardCommentOrigin.External, t0);
        var otherCard = Comment(sibling.Card.Id, CardCommentOrigin.Antiphon, t0);
        writer.CardComments.AddRange(later, earlier, posted, claimed, external, otherCard);
        await writer.SaveChangesAsync();

        var store = new TrackerBidirectionalSyncStore(reader);
        var pending = await store.LoadPendingOutboundCommentsAsync(graph.Card.Id, default);
        pending.Select(c => c.Id).ShouldBe(new[] { earlier.Id, later.Id });
        (await store.ExternalCommentExistsAsync("900", default)).ShouldBeTrue();
        (await store.ExternalCommentExistsAsync("901", default)).ShouldBeFalse();
        (await store.ContentEditRevisionExistsAsync(graph.Revision.Id, graph.Card.Id, default)).ShouldBeTrue();
        (await store.ContentEditRevisionExistsAsync(graph.Revision.Id, sibling.Card.Id, default)).ShouldBeFalse();
        (await store.ContentEditRevisionExistsAsync(sibling.Reopen.Id, sibling.Card.Id, default)).ShouldBeFalse();
        (await store.FindCommentAsync(Guid.NewGuid(), default)).ShouldBeNull();

        // Tracked: the claim stamp on a found comment and a staged inbound row save together.
        var origin = (await store.FindCommentAsync(earlier.Id, default)).ShouldNotBeNull();
        origin.ExternalCommentId = "902";
        var inbound = Comment(graph.Card.Id, CardCommentOrigin.External, t0, externalId: "903");
        store.AddComment(inbound);
        (await store.ExternalCommentExistsAsync("903", default)).ShouldBeFalse();
        await new EfUnitOfWork(reader).SaveAsync(default);

        (await observer.CardComments.AsNoTracking().SingleAsync(c => c.Id == earlier.Id)).ExternalCommentId.ShouldBe("902");
        (await observer.CardComments.AsNoTracking().AnyAsync(c => c.Id == inbound.Id)).ShouldBeTrue();
    }

    private static Graph Seed(AppDbContext db, TrackerKind kind)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = "phase9 bisync " + Guid.NewGuid().ToString("N"),
            GitRepositoryUrl = "https://example.test/phase9.git", CreatedAt = now, UpdatedAt = now,
        };
        var board = new Board
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, Name = "phase9 bisync", TrackerKind = kind,
            CreatedAt = now, UpdatedAt = now,
        };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "backlog", Name = "Backlog", ColumnOrder = 0,
            CardStatus = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now,
        };
        var definition = new BoardWorkflowDefinition
        {
            Id = Guid.NewGuid(), BoardId = board.Id, Version = 1, Name = "Tracked", Content = "---\n---\nWork.",
            IsActive = true, CreatedAt = now, UpdatedAt = now,
        };
        var card = new Card
        {
            Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = "CARD-0166",
            Title = "bisync", Status = CardStatus.Backlog, RevisionCount = 2, CreatedAt = now, UpdatedAt = now,
        };
        var issueRef = new ExternalIssueRef
        {
            Id = Guid.NewGuid(), CardId = card.Id, TrackerKind = TrackerKind.GitHubIssues,
            ExternalId = "acme/app#" + Guid.NewGuid().ToString("N")[..8], ExternalKey = "#1",
            Url = "https://github.test/acme/app/1", RawPayloadJson = "{}", LastSyncedAt = now,
            Origin = ExternalIssueOrigin.ExternalImport, LastKnownExternalState = "open",
        };
        var contentEdit = new CardRevision
        {
            Id = Guid.NewGuid(), CardId = card.Id, RevisionNumber = 1, Kind = CardRevisionKind.ContentEdit,
            EditedBy = "operator", CreatedAt = now,
        };
        var reopen = new CardRevision
        {
            Id = Guid.NewGuid(), CardId = card.Id, RevisionNumber = 2, Kind = CardRevisionKind.Reopen,
            EditedBy = "operator", CreatedAt = now,
        };
        db.AddRange(project, board, column, definition, card, issueRef, contentEdit, reopen);
        return new Graph(board, column, card, issueRef, contentEdit, reopen);
    }

    private static CardComment Comment(
        Guid cardId, CardCommentOrigin origin, DateTime createdAt, string? externalId = null, DateTime? syncedAt = null) => new()
    {
        Id = Guid.NewGuid(), CardId = cardId, Body = "comment", Author = "alice", Origin = origin,
        ExternalCommentId = externalId, CreatedAt = createdAt, SyncedAt = syncedAt,
    };

    private sealed record Graph(
        Board Board, BoardColumn Column, Card Card, ExternalIssueRef Ref, CardRevision Revision, CardRevision Reopen);
}
