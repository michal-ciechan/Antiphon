using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using static Antiphon.Tests.TestHelpers.TrackedBoardFixture;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-0170 S2: imports land in Backlog; tracker owns only the terminal boundary by default.</summary>
[Category("Integration")]
[NotInParallel]
public class ExternalTrackerSyncLandingColumnTests
{
    [Test]
    public async Task Default_import_lands_in_the_backlog_column()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = await SeedTrackedBoardAsync(db, tempRoot);
            var tracker = new FakeIssueTracker(TrackerKind.GitHubIssues, [
                Issue("acme/app#3", "#3", "Imported", "body")
            ]);
            var sut = NewSut(db, tracker);
            await sut.SyncAsync(DateTime.UtcNow, graph.Board.Id, CancellationToken.None);

            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.BoardId == graph.Board.Id);
            card.BoardColumnId.ShouldBe(graph.Backlog.Id);
            card.Status.ShouldBe(CardStatus.Backlog);
            card.StartedAt.ShouldBeNull();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Default_mode_never_moves_a_non_terminal_card_for_an_open_issue()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = await SeedTrackedBoardAsync(db, tempRoot);
            var tracker = new FakeIssueTracker(TrackerKind.GitHubIssues, [
                Issue("acme/app#3", "#3", "Imported", "body")
            ]);
            await NewSut(db, tracker).SyncAsync(DateTime.UtcNow, graph.Board.Id, CancellationToken.None);

            Guid cardId;
            await using (var move = CreateContext())
            {
                var card = await move.Cards.SingleAsync(c => c.BoardId == graph.Board.Id);
                cardId = card.Id;
                card.BoardColumnId = graph.Active.Id;
                card.Status = CardStatus.InProgress;
                await move.SaveChangesAsync();
            }

            await using (var sync2 = CreateContext())
                await NewSut(sync2, tracker).SyncAsync(DateTime.UtcNow, graph.Board.Id, CancellationToken.None);

            await using (var move2 = CreateContext())
            {
                var card = await move2.Cards.SingleAsync(c => c.Id == cardId);
                card.BoardColumnId = graph.Review.Id;
                card.Status = CardStatus.Review;
                await move2.SaveChangesAsync();
            }

            await using (var sync3 = CreateContext())
                await NewSut(sync3, tracker).SyncAsync(DateTime.UtcNow, graph.Board.Id, CancellationToken.None);

            await using var verify = CreateContext();
            var after = await verify.Cards
                .Include(c => c.Revisions)
                .SingleAsync(c => c.Id == cardId);
            after.BoardColumnId.ShouldBe(graph.Review.Id);
            after.Revisions.Count(r => r.EditedBy == "external-tracker").ShouldBe(0);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Default_mode_still_moves_closed_to_terminal()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = await SeedTrackedBoardAsync(db, tempRoot);
            var open = Issue("acme/app#9", "#9", "Will close", "body");
            var tracker = new FakeIssueTracker(TrackerKind.GitHubIssues, [open]);
            var sut = NewSut(db, tracker);
            await sut.SyncAsync(DateTime.UtcNow, graph.Board.Id, CancellationToken.None);

            tracker.Candidates = [];
            tracker.LookupIssues =
            [
                new TrackedIssue(
                    "acme/app#9",
                    "#9",
                    "Will close",
                    "body",
                    "closed",
                    0,
                    [],
                    [],
                    "https://github.test/acme/app/issues/9",
                    "{}")
            ];
            await sut.SyncAsync(DateTime.UtcNow, graph.Board.Id, CancellationToken.None);

            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.BoardId == graph.Board.Id);
            card.BoardColumnId.ShouldBe(graph.Done.Id);
            card.Status.ShouldBe(CardStatus.Done);
            card.TerminalReason.ShouldNotBeNull();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Landing_column_falls_back_when_the_board_has_no_backlog_status_column()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = await SeedTwoColumnBoardAsync(db, tempRoot);
            var tracker = new FakeIssueTracker(TrackerKind.GitHubIssues, [
                Issue("acme/app#3", "#3", "Imported", "body")
            ]);
            var sut = NewSut(db, tracker);
            await sut.SyncAsync(DateTime.UtcNow, graph.Board.Id, CancellationToken.None);

            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.BoardId == graph.Board.Id);
            card.BoardColumnId.ShouldBe(graph.Todo.Id);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public void Resolve_prefers_backlog_then_waiting_then_first_column()
    {
        var board = new Board { Id = Guid.NewGuid() };
        var todo = Col(board, "todo", "Todo", 0, CardStatus.InProgress, active: true, terminal: false, DateTime.UtcNow);
        var done = Col(board, "done", "Done", 1, CardStatus.Done, active: false, terminal: true, DateTime.UtcNow);
        board.Columns.Add(todo);
        board.Columns.Add(done);

        var config = new IssueTrackerConfig(
            TrackerKind.GitHubIssues,
            "https://api.github.com",
            null,
            "acme/app",
            ["open"],
            null,
            null,
            new Dictionary<string, string>());

        TrackerLandingColumn.Resolve(board, config)!.Id.ShouldBe(todo.Id);
    }
}
