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
        doneColumn.OlderBefore.ShouldNotBeNull();
        var backlogColumn = summary.Columns.Single(c => c.CardStatus == CardStatus.Backlog);
        backlogColumn.CardCount.ShouldBe(2);
        backlogColumn.Cards.Select(c => c.Id).ShouldBe(backlog, ignoreOrder: true);
        backlogColumn.OlderBefore.ShouldBeNull();
        summary.Columns.Single(c => c.CardStatus == CardStatus.InProgress).CardCount.ShouldBe(0);
    }

    [Test]
    public async Task Column_pages_go_on_from_the_summary_cursor_newest_first_without_overlap_to_the_last_card()
    {
        var (board, _, done) = await SeedAsync(backlogCards: 0, doneCards: 7);
        using var scope = _factory.Services.CreateScope();
        var service = CappedService(scope, terminalCards: 3);
        var summary = await service.GetByIdAsync(board.Id, includeArchived: false, summary: true, CancellationToken.None);
        var doneColumn = summary.Columns.Single(c => c.CardStatus == CardStatus.Done);

        var first = await service.GetColumnCardsAsync(board.Id, doneColumn.Id, doneColumn.OlderBefore, take: 2, includeArchived: false, CancellationToken.None);
        var second = await service.GetColumnCardsAsync(board.Id, doneColumn.Id, first.Next, take: 2, includeArchived: false, CancellationToken.None);

        first.Total.ShouldBe(7);
        first.PageSize.ShouldBe(2);
        first.Cards.Select(c => c.Id).ShouldBe([done[3], done[2]]);
        second.Cards.Select(c => c.Id).ShouldBe([done[1], done[0]]);
        second.Cards.ShouldAllBe(c => c.Sessions.Count == 0);
        first.Next.ShouldNotBeNull();
        // Review round 2: a full page with nothing after it says so; "more" comes from the cards, never from the count.
        second.Next.ShouldBeNull();
    }

    [Test]
    public async Task A_column_holding_exactly_the_cap_sends_no_cursor()
    {
        var (board, _, done) = await SeedAsync(backlogCards: 0, doneCards: 2);
        using var scope = _factory.Services.CreateScope();
        var summary = await CappedService(scope, terminalCards: 2).GetByIdAsync(board.Id, includeArchived: false, summary: true, CancellationToken.None);

        var doneColumn = summary.Columns.Single(c => c.CardStatus == CardStatus.Done);
        doneColumn.Cards.Select(c => c.Id).ShouldBe(done, ignoreOrder: true);
        doneColumn.OlderBefore.ShouldBeNull();
        doneColumn.OlderVersion.ShouldBeNull();
    }

    [Test]
    public async Task Pages_carry_the_summary_version_until_the_columns_cards_change()
    {
        // Review round 2 blocker 1: a page read before B was archived still held B; the client merged it into the summary read
        // after, filled the count and hid A. The version says which membership a page was read against.
        var (board, _, done) = await SeedAsync(backlogCards: 0, doneCards: 3);
        using var scope = _factory.Services.CreateScope();
        var service = CappedService(scope, terminalCards: 1);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var doneColumn = (await service.GetByIdAsync(board.Id, includeArchived: false, summary: true, CancellationToken.None))
            .Columns.Single(c => c.CardStatus == CardStatus.Done);
        var page = await service.GetColumnCardsAsync(board.Id, doneColumn.Id, doneColumn.OlderBefore, take: 1, includeArchived: false, CancellationToken.None);
        doneColumn.OlderVersion.ShouldNotBeNull();
        page.Version.ShouldBe(doneColumn.OlderVersion);

        await db.Cards.Where(c => c.Id == done[1]).ExecuteUpdateAsync(u => u.SetProperty(c => c.ArchivedAt, DateTime.UtcNow));
        var afterArchive = await service.GetColumnCardsAsync(board.Id, doneColumn.Id, doneColumn.OlderBefore, take: 1, includeArchived: false, CancellationToken.None);
        afterArchive.Version.ShouldNotBe(page.Version);
        afterArchive.Cards.Single().Id.ShouldBe(done[0]);
        afterArchive.Next.ShouldBeNull();
        var resummary = (await service.GetByIdAsync(board.Id, includeArchived: false, summary: true, CancellationToken.None))
            .Columns.Single(c => c.CardStatus == CardStatus.Done);
        resummary.OlderVersion.ShouldBe(afterArchive.Version);

        await db.Cards.Where(c => c.Id == done[1]).ExecuteUpdateAsync(u => u.SetProperty(c => c.ArchivedAt, (DateTime?)null));
        var afterRestore = await service.GetColumnCardsAsync(board.Id, doneColumn.Id, doneColumn.OlderBefore, take: 1, includeArchived: false, CancellationToken.None);
        afterRestore.Version.ShouldNotBe(afterArchive.Version);
        afterRestore.Cards.Single().Id.ShouldBe(done[1]);
        afterRestore.Next.ShouldNotBeNull();
    }

    [Test]
    public async Task A_member_swap_with_the_same_count_and_older_time_stamps_gives_a_new_version()
    {
        // Review round 3 blocker: a tracker sync stamps 10:00 and waits; H finishes at 10:01; A is archived; the sync then
        // finishes B with 10:00. Count, newest update and cursor stay equal, so a version over count and time let the held page
        // with A through and B was never reachable. The version is now a fingerprint of the members.
        var (board, backlog, done) = await SeedAsync(backlogCards: 1, doneCards: 3);
        using var scope = _factory.Services.CreateScope();
        var service = CappedService(scope, terminalCards: 1);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stamp = await db.Cards.Where(c => c.Id == done[0]).Select(c => c.UpdatedAt).SingleAsync();
        await db.Cards.Where(c => c.Id == done[2]).ExecuteUpdateAsync(u => u.SetProperty(c => c.UpdatedAt, stamp.AddMinutes(1)));
        var before = (await service.GetByIdAsync(board.Id, includeArchived: false, summary: true, CancellationToken.None))
            .Columns.Single(c => c.CardStatus == CardStatus.Done);
        var held = await service.GetColumnCardsAsync(board.Id, before.Id, before.OlderBefore, take: 5, includeArchived: false, CancellationToken.None);
        held.Cards.Select(c => c.Id).ShouldContain(done[1]);

        // A (done[1]) archived, B (backlog[0]) finished into Done; neither write moves the newest update time past H's.
        await db.Cards.Where(c => c.Id == done[1]).ExecuteUpdateAsync(u => u.SetProperty(c => c.ArchivedAt, stamp));
        await db.Cards.Where(c => c.Id == backlog[0]).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.BoardColumnId, before.Id).SetProperty(c => c.Status, CardStatus.Done)
            .SetProperty(c => c.CompletedAt, FirstDone.AddSeconds(90)).SetProperty(c => c.UpdatedAt, stamp));

        var after = (await service.GetByIdAsync(board.Id, includeArchived: false, summary: true, CancellationToken.None))
            .Columns.Single(c => c.CardStatus == CardStatus.Done);
        after.CardCount.ShouldBe(before.CardCount, "the same count");
        after.OlderBefore.ShouldBe(before.OlderBefore, "the same cursor");
        after.OlderVersion.ShouldNotBe(before.OlderVersion);
        var page = await service.GetColumnCardsAsync(board.Id, after.Id, after.OlderBefore, take: 5, includeArchived: false, CancellationToken.None);
        page.Version.ShouldBe(after.OlderVersion);
        page.Version.ShouldNotBe(held.Version);
        page.Cards.Select(c => c.Id).ShouldBe([backlog[0], done[0]]);
    }

    [Test]
    public async Task Editing_a_done_card_without_a_completion_time_keeps_its_place()
    {
        // Review round 2: ordered by the update time, an edited card jumped above every cursor and no page held it.
        var (board, _, done) = await SeedAsync(backlogCards: 0, doneCards: 3, withoutCompletion: true);
        using var scope = _factory.Services.CreateScope();
        var service = CappedService(scope, terminalCards: 1);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var doneColumn = (await service.GetByIdAsync(board.Id, includeArchived: false, summary: true, CancellationToken.None))
            .Columns.Single(c => c.CardStatus == CardStatus.Done);
        doneColumn.Cards.Single().Id.ShouldBe(done[2]);

        await db.Cards.Where(c => c.Id == done[0]).ExecuteUpdateAsync(u => u.SetProperty(c => c.UpdatedAt, DateTime.UtcNow.AddDays(1)));
        var page = await service.GetColumnCardsAsync(board.Id, doneColumn.Id, doneColumn.OlderBefore, take: 5, includeArchived: false, CancellationToken.None);

        page.Cards.Select(c => c.Id).ShouldBe([done[1], done[0]]);
    }

    [Test]
    public async Task A_card_finishing_between_the_summarys_reads_is_neither_counted_twice_nor_missed()
    {
        // Review round 2 blocker 2: the counts and the cards were separate reads; D finishing between them came twice with
        // the count still 3 and hid A. The summary and the pages read one snapshot.
        var (board, backlog, done) = await SeedAsync(backlogCards: 2, doneCards: 3);
        var doneColumnId = board.Columns.Single(c => c.CardStatus == CardStatus.Done).Id;
        var finish = new FinishBetweenReads(_factory, backlog[0], doneColumnId, FirstDone.AddDays(1));

        using (var scope = _factory.Services.CreateScope())
        {
            await using var db = finish.Context(scope);
            var graph = (await new BoardStore(db).LoadSummaryGraphAsync(board.Id, includeArchived: false, terminalCards: 1, CancellationToken.None))!;
            finish.Fired.ShouldBeTrue();
            graph.ColumnCardCounts[doneColumnId].ShouldBe(3);
            graph.Board.Cards.Where(c => c.BoardColumnId == doneColumnId).Select(c => c.Id).ShouldBe([done[2]]);
            graph.OlderBefore[doneColumnId].Id.ShouldBe(done[2]);
        }

        // The page: its count and cards from one snapshot too. D is Done now; E finishes between the page's reads.
        var finishB = new FinishBetweenReads(_factory, backlog[1], doneColumnId, FirstDone.AddDays(2));
        using (var scope = _factory.Services.CreateScope())
        {
            await using var db = finishB.Context(scope);
            var page = await new BoardStore(db).ListColumnCardsAsync(board.Id, doneColumnId, includeArchived: false, before: null, take: 10, CancellationToken.None);
            finishB.Fired.ShouldBeTrue();
            page.Total.ShouldBe(4);
            page.Cards.Select(c => c.Id).ShouldBe([backlog[0], done[2], done[1], done[0]]);
        }
    }

    /// <summary>After the first aggregate read (the counts), moves a card into a column from another connection, once.</summary>
    private sealed class FinishBetweenReads(AntiphonWebAppFactory factory, Guid cardId, Guid columnId, DateTime completedAt)
        : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public AppDbContext Context(IServiceScope scope) =>
            new(new DbContextOptionsBuilder<AppDbContext>(scope.ServiceProvider.GetRequiredService<DbContextOptions<AppDbContext>>())
                .AddInterceptors(this).Options);

        public override async ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData, System.Data.Common.DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired && (command.CommandText.Contains("count(", StringComparison.OrdinalIgnoreCase)))
            {
                Fired = true;
                using var scope = factory.Services.CreateScope();
                var other = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await other.Cards.Where(c => c.Id == cardId).ExecuteUpdateAsync(u => u
                    .SetProperty(c => c.BoardColumnId, columnId)
                    .SetProperty(c => c.Status, CardStatus.Done)
                    .SetProperty(c => c.CompletedAt, completedAt), cancellationToken);
            }
            return result;
        }
    }

    [Test]
    public async Task A_card_finishing_or_reopening_between_pages_neither_skips_nor_repeats_a_card()
    {
        // Review F1: with offsets, cap 1 and Done = A, B, C, loading B and C while D finished asked for offset 201 and A
        // never came; a reopened card stayed in its old page.
        var (board, backlog, done) = await SeedAsync(backlogCards: 1, doneCards: 3);
        using var scope = _factory.Services.CreateScope();
        var service = CappedService(scope, terminalCards: 1);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var summary = await service.GetByIdAsync(board.Id, includeArchived: false, summary: true, CancellationToken.None);
        var doneColumn = summary.Columns.Single(c => c.CardStatus == CardStatus.Done);
        doneColumn.Cards.Single().Id.ShouldBe(done[2]);

        var b = await service.GetColumnCardsAsync(board.Id, doneColumn.Id, doneColumn.OlderBefore, take: 1, includeArchived: false, CancellationToken.None);
        b.Cards.Single().Id.ShouldBe(done[1]);

        // D finishes: it is newer than every cursor, so the next page still goes on from B.
        await db.Cards.Where(c => c.Id == backlog[0]).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.BoardColumnId, doneColumn.Id)
            .SetProperty(c => c.Status, CardStatus.Done)
            .SetProperty(c => c.CompletedAt, FirstDone.AddDays(1)));
        var a = await service.GetColumnCardsAsync(board.Id, doneColumn.Id, b.Next, take: 1, includeArchived: false, CancellationToken.None);
        a.Cards.Single().Id.ShouldBe(done[0]);
        a.Total.ShouldBe(4);

        // B reopens: asked again (a board event refetches the pages), the page from C's cursor no longer holds it.
        var backlogColumnId = board.Columns.Single(c => c.CardStatus == CardStatus.Backlog).Id;
        await db.Cards.Where(c => c.Id == done[1]).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.BoardColumnId, backlogColumnId)
            .SetProperty(c => c.Status, CardStatus.Backlog)
            .SetProperty(c => c.CompletedAt, (DateTime?)null));
        var again = await service.GetColumnCardsAsync(board.Id, doneColumn.Id, doneColumn.OlderBefore, take: 1, includeArchived: false, CancellationToken.None);
        again.Cards.Single().Id.ShouldBe(done[0]);
    }

    [Test]
    public async Task Cards_finished_at_the_same_moment_are_paged_by_id_each_exactly_once()
    {
        var (board, _, done) = await SeedAsync(backlogCards: 0, doneCards: 5, sameMoment: true);
        using var scope = _factory.Services.CreateScope();
        var service = CappedService(scope, terminalCards: 1);
        var doneColumnId = board.Columns.Single(c => c.CardStatus == CardStatus.Done).Id;

        var seen = new List<Guid>();
        string? before = null;
        do
        {
            var page = await service.GetColumnCardsAsync(board.Id, doneColumnId, before, take: 2, includeArchived: false, CancellationToken.None);
            seen.AddRange(page.Cards.Select(c => c.Id));
            before = page.Next;
        } while (before is not null);

        seen.ShouldBe(done, ignoreOrder: true);
        seen.Distinct().Count().ShouldBe(5);
    }

    [Test]
    public async Task Without_a_take_the_page_size_is_capped_at_the_list_maximum_and_said()
    {
        // Review F3: Cards:MaxListResults below 200 made every "Show older" a 422.
        var (board, _, _) = await SeedAsync(backlogCards: 0, doneCards: 3);
        using var scope = _factory.Services.CreateScope();
        var service = ActivatorUtilities.CreateInstance<BoardService>(
            scope.ServiceProvider, Options.Create(new CardsSettings { SummaryTerminalCards = 1, MaxListResults = 2 }));
        var doneColumnId = board.Columns.Single(c => c.CardStatus == CardStatus.Done).Id;

        var page = await service.GetColumnCardsAsync(board.Id, doneColumnId, before: null, take: null, includeArchived: false, CancellationToken.None);

        page.PageSize.ShouldBe(2);
        page.Cards.Count.ShouldBe(2);
        page.Next.ShouldNotBeNull();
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
            $"/api/boards/{board.Id}/columns/{doneColumnId}/cards?before={doneColumn.OlderBefore}", Json))!;
        older.Cards.Select(c => c.Id).ShouldBe([done[1], done[0]]);
        older.Total.ShouldBe(52);
        older.PageSize.ShouldBe(BoardService.DefaultColumnPage);
        older.Next.ShouldBeNull();

        var full = await client.GetStringAsync($"/api/boards/{board.Id}");
        full.ShouldNotContain("cardCount");
        full.ShouldNotContain("olderBefore");
        (await client.GetFromJsonAsync<BoardDetailDto>($"/api/boards/{board.Id}", Json))!
            .Columns.Single(c => c.Id == doneColumnId).Cards.Count.ShouldBe(52);

        (await client.GetAsync($"/api/boards/{board.Id}/columns/{Guid.NewGuid()}/cards")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/boards/{board.Id}/columns/{doneColumnId}/cards?take=0")).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await client.GetAsync($"/api/boards/{board.Id}/columns/{doneColumnId}/cards?before=not-a-cursor")).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    private static BoardService CappedService(IServiceScope scope, int terminalCards) =>
        ActivatorUtilities.CreateInstance<BoardService>(
            scope.ServiceProvider,
            Options.Create(new CardsSettings { SummaryTerminalCards = terminalCards }));

    // Done cards finish a minute apart in creation order, so done[^1] is the newest (or all at one moment). Every card is
    // written in one batch: the card service's create per card made the 52-card case take 9 s.
    private async Task<(BoardDetailDto Board, List<Guid> Backlog, List<Guid> Done)> SeedAsync(int backlogCards, int doneCards,
        bool sameMoment = false, bool withoutCompletion = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var boards = scope.ServiceProvider.GetRequiredService<BoardService>();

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
        var backlogColumnId = board.Columns.Single(c => c.CardStatus == CardStatus.Backlog).Id;
        var doneColumnId = board.Columns.Single(c => c.CardStatus == CardStatus.Done).Id;
        var prefix = $"CAP{Guid.NewGuid():N}"[..10].ToUpperInvariant();
        Card Card(int n, string title, Guid columnId, CardStatus status, DateTime? completedAt, DateTime? createdAt = null) => new()
        {
            Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = columnId, Identifier = $"{prefix}-{n:0000}", Title = title,
            Description = "Seeded.", Status = status, CompletedAt = completedAt, CreatedAt = createdAt ?? now, UpdatedAt = now
        };
        var backlog = Enumerable.Range(0, backlogCards)
            .Select(i => Card(i, $"Open {i}", backlogColumnId, CardStatus.Backlog, null)).ToList();
        var done = Enumerable.Range(0, doneCards)
            .Select(i => withoutCompletion
                ? Card(backlogCards + i, $"Finished {i}", doneColumnId, CardStatus.Done, null, FirstDone.AddMinutes(i))
                : Card(backlogCards + i, $"Finished {i}", doneColumnId, CardStatus.Done, sameMoment ? FirstDone : FirstDone.AddMinutes(i)))
            .ToList();
        db.Cards.AddRange(backlog);
        db.Cards.AddRange(done);
        await db.SaveChangesAsync();
        return (board, backlog.Select(c => c.Id).ToList(), done.Select(c => c.Id).ToList());
    }
}
