using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The board summary view sends a terminal column's newest <c>Cards:SummaryTerminalCards</c> cards and every column's
/// real count, and GET /api/boards/{id}/columns/{columnId}/cards pages the rest newest first. In January 2027 the
/// Antiphon board's Done column held 2,582 of its 2,915 cards: 4.9 MB of summary JSON and about 3 s a load.
/// </summary>
[NotInParallel]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerTestSession)]
[Category("Integration")]
public class BoardSummaryTerminalCapTests
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly DateTime FirstDone = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly AntiphonWebAppFactory _factory;
    private Guid _projectId;

    public BoardSummaryTerminalCapTests(AntiphonWebAppFactory factory) => _factory = factory;

    [Before(Test)]
    public Task ResetAsync() => _factory.ResetAsync();

    [After(Test)]
    public async Task CleanupAsync()
    {
        if (_projectId == Guid.Empty)
            return;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var boardIds = await db.Boards.Where(b => b.ProjectId == _projectId).Select(b => b.Id).ToListAsync();
        var cardIds = await db.Cards.Where(c => boardIds.Contains(c.BoardId)).Select(c => c.Id).ToListAsync();
        await db.CardWorktreeCleanups.Where(c => cardIds.Contains(c.CardId)).ExecuteDeleteAsync();
        await db.CardRevisions.Where(r => cardIds.Contains(r.CardId)).ExecuteDeleteAsync();
        await db.Cards.Where(c => cardIds.Contains(c.Id)).ExecuteDeleteAsync();
        await db.BoardWorkflowDefinitions.Where(d => boardIds.Contains(d.BoardId)).ExecuteDeleteAsync();
        await db.BoardColumns.Where(c => boardIds.Contains(c.BoardId)).ExecuteDeleteAsync();
        await db.Boards.Where(b => boardIds.Contains(b.Id)).ExecuteDeleteAsync();
        await db.Projects.Where(p => p.Id == _projectId).ExecuteDeleteAsync();
        _projectId = Guid.Empty;
    }

    [Test]
    public async Task Summary_sends_the_newest_terminal_cards_and_every_columns_real_count()
    {
        var (board, backlog, done) = await SeedAsync(backlogCards: 2, doneCards: 7);
        using var scope = _factory.Services.CreateScope();
        var service = CappedService(scope, terminalCards: 3);

        var summary = await service.GetByIdAsync(board.Id, includeArchived: false, summary: true, CancellationToken.None);

        var doneColumn = summary.Columns.Single(c => c.CardStatus == CardStatus.Done);
        doneColumn.CardCount.ShouldBe(7);
        // Newest first by completion: the last three finished.
        doneColumn.Cards.Select(c => c.Id).ShouldBe([done[6], done[5], done[4]], ignoreOrder: true);
        var backlogColumn = summary.Columns.Single(c => c.CardStatus == CardStatus.Backlog);
        backlogColumn.CardCount.ShouldBe(2);
        backlogColumn.Cards.Select(c => c.Id).ShouldBe(backlog, ignoreOrder: true);
        summary.Columns.Single(c => c.CardStatus == CardStatus.InProgress).CardCount.ShouldBe(0);
    }

    [Test]
    public async Task Column_pages_run_newest_first_without_overlap_to_the_last_card()
    {
        var (board, _, done) = await SeedAsync(backlogCards: 0, doneCards: 7);
        using var scope = _factory.Services.CreateScope();
        var service = CappedService(scope, terminalCards: 3);
        var doneColumnId = board.Columns.Single(c => c.CardStatus == CardStatus.Done).Id;

        var first = await service.GetColumnCardsAsync(board.Id, doneColumnId, skip: 3, take: 2, includeArchived: false, CancellationToken.None);
        var second = await service.GetColumnCardsAsync(board.Id, doneColumnId, skip: first.NextSkip!.Value, take: 2, includeArchived: false, CancellationToken.None);

        first.Total.ShouldBe(7);
        first.Cards.Select(c => c.Id).ShouldBe([done[3], done[2]]);
        first.NextSkip.ShouldBe(5);
        second.Cards.Select(c => c.Id).ShouldBe([done[1], done[0]]);
        second.NextSkip.ShouldBeNull();
        second.Cards.ShouldAllBe(c => c.Sessions.Count == 0);
    }

    [Test]
    public async Task Summary_and_column_route_over_http_cap_at_the_default_and_the_full_view_is_unchanged()
    {
        var (board, _, done) = await SeedAsync(backlogCards: 1, doneCards: 52);
        var doneColumnId = board.Columns.Single(c => c.CardStatus == CardStatus.Done).Id;
        using var client = _factory.CreateClient();

        var summary = (await client.GetFromJsonAsync<BoardDetailDto>($"/api/boards/{board.Id}?view=summary", Json))!;
        var doneColumn = summary.Columns.Single(c => c.Id == doneColumnId);
        doneColumn.CardCount.ShouldBe(52);
        doneColumn.Cards.Count.ShouldBe(new CardsSettings().SummaryTerminalCards);
        doneColumn.Cards.ShouldNotContain(c => c.Id == done[0] || c.Id == done[1]);

        var older = (await client.GetFromJsonAsync<BoardColumnCardsDto>(
            $"/api/boards/{board.Id}/columns/{doneColumnId}/cards?skip=50&take=10", Json))!;
        older.Cards.Select(c => c.Id).ShouldBe([done[1], done[0]]);
        older.Total.ShouldBe(52);
        older.NextSkip.ShouldBeNull();

        var full = await client.GetStringAsync($"/api/boards/{board.Id}");
        full.ShouldNotContain("cardCount");
        (await client.GetFromJsonAsync<BoardDetailDto>($"/api/boards/{board.Id}", Json))!
            .Columns.Single(c => c.Id == doneColumnId).Cards.Count.ShouldBe(52);

        (await client.GetAsync($"/api/boards/{board.Id}/columns/{Guid.NewGuid()}/cards")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/boards/{board.Id}/columns/{doneColumnId}/cards?take=0")).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    private static BoardService CappedService(IServiceScope scope, int terminalCards) =>
        ActivatorUtilities.CreateInstance<BoardService>(
            scope.ServiceProvider,
            Options.Create(new CardsSettings { SummaryTerminalCards = terminalCards }));

    // Done cards finish a minute apart in creation order, so done[^1] is the newest.
    private async Task<(BoardDetailDto Board, List<Guid> Backlog, List<Guid> Done)> SeedAsync(int backlogCards, int doneCards)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var boards = scope.ServiceProvider.GetRequiredService<BoardService>();
        var cards = scope.ServiceProvider.GetRequiredService<CardService>();

        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"Summary Cap Project {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            LocalRepositoryPath = Path.Combine(Path.GetTempPath(), $"antiphon-summary-cap-{Guid.NewGuid():N}"),
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        _projectId = project.Id;

        var board = await boards.CreateAsync(new CreateBoardRequest(project.Id, "Summary cap board"), CancellationToken.None);
        var doneColumnId = board.Columns.Single(c => c.CardStatus == CardStatus.Done).Id;
        var backlog = new List<Guid>();
        for (var i = 0; i < backlogCards; i++)
            backlog.Add((await cards.CreateAsync(board.Id, new CreateCardRequest(null, $"Open {i}", "Still to do."), CancellationToken.None)).Id);
        var done = new List<Guid>();
        for (var i = 0; i < doneCards; i++)
        {
            var id = (await cards.CreateAsync(board.Id, new CreateCardRequest(null, $"Finished {i}", "Done."), CancellationToken.None)).Id;
            var completedAt = FirstDone.AddMinutes(i);
            await db.Cards.Where(c => c.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.BoardColumnId, doneColumnId)
                .SetProperty(c => c.Status, CardStatus.Done)
                .SetProperty(c => c.CompletedAt, completedAt));
            done.Add(id);
        }
        return (board, backlog, done);
    }
}
