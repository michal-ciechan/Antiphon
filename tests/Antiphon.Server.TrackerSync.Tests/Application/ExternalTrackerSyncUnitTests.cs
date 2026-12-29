using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.TestHelpers.TrackedBoardFixture;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ExternalTrackerSyncService"/>'s read half over an in-memory <see cref="IExternalTrackerSyncStore"/> and a
/// recording <see cref="IUnitOfWork"/> (CARD-1729 Phase 9): no tracker board reads nothing more and saves nothing; a new
/// issue adds its card and ref through the store, numbers the card from the store's identifier reader and is saved once
/// before the board event; a failed save is logged with the store's description, discards the tracked work and
/// publishes nothing, while any other save failure still throws. The PostgreSQL classes (ExternalTrackerSyncLandingColumnTests,
/// ExternalTrackerSyncIdentifierTests, TrackerBidirectionalSyncTests) keep the end-to-end cases;
/// Phase9ExternalTrackerSyncStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ExternalTrackerSyncUnitTests
{
    [Test]
    public async Task No_tracker_board_reads_nothing_more_and_saves_nothing()
    {
        var store = new FakeStore();
        var work = new RecordingWork();
        var board = Guid.NewGuid();

        (await Service(store, work, new MockEventBus()).SyncAsync(DateTime.UtcNow, board, default)).ShouldBe(0);

        store.Calls.ShouldBe(["boards:" + board]);
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task A_new_issue_adds_its_card_and_ref_through_the_store_and_saves_once_before_the_event()
    {
        var store = new FakeStore();
        var board = TrackedBoard();
        store.Boards.Add(board);
        store.ExistingIdentifiers.Add("CARD-0007");
        var work = new RecordingWork();
        var events = new MockEventBus();

        var synced = await Service(store, work, events).SyncAsync(DateTime.UtcNow, board.Id, default);

        synced.ShouldBe(1);
        store.Calls.ShouldBe(["boards:" + board.Id, "refs:GitHubIssues:acme/app#3", "identifiers:" + board.Id,
            "stale:GitHubIssues:" + board.Id + ":acme/app#3"]);
        var card = store.AddedCards.ShouldHaveSingleItem();
        card.Identifier.ShouldBe(CardIdentifierAllocator.FromIdentifiers(["CARD-0007"]).Next());
        card.BoardColumnId.ShouldBe(board.Columns.Single(c => c.CardStatus == CardStatus.Backlog).Id);
        store.AddedRefs.ShouldHaveSingleItem().Card.ShouldBeSameAs(card);
        work.Saves.ShouldBe(1);
        work.Discards.ShouldBe(0);
        events.PublishedEvents.Select(e => e.EventName).ShouldBe(["BoardChanged"]);
    }

    [Test]
    public async Task A_failed_save_is_logged_with_the_store_description_and_discarded_and_another_failure_throws()
    {
        var store = new FakeStore { SaveFailureDescription = "duplicate value on IX_Cards_BoardId_Identifier" };
        var board = TrackedBoard();
        store.Boards.Add(board);
        var failure = new InvalidOperationException("lost the race");
        store.SaveFailures.Add(failure);
        var work = new RecordingWork { Throw = failure };
        var events = new MockEventBus();
        var logger = new ListLogger<ExternalTrackerSyncService>();

        var synced = await new ExternalTrackerSyncService(store, work, [Tracker()], events, logger)
            .SyncAsync(DateTime.UtcNow, board.Id, default);

        synced.ShouldBe(1);
        work.Discards.ShouldBe(1);
        events.PublishedEvents.ShouldBeEmpty();
        var warning = logger.Entries.ShouldHaveSingleItem();
        (warning.Level, warning.Exception).ShouldBe((LogLevel.Warning, failure));
        warning.Message.ShouldBe("Tracker sync save failed (duplicate value on IX_Cards_BoardId_Identifier); next tick will retry");

        var other = new RecordingWork { Throw = new TimeoutException("db down") };
        var again = new FakeStore();
        again.Boards.Add(TrackedBoard());
        await Should.ThrowAsync<TimeoutException>(() =>
            Service(again, other, new MockEventBus()).SyncAsync(DateTime.UtcNow, again.Boards[0].Id, default));
        other.Discards.ShouldBe(0);
    }

    private static FakeIssueTracker Tracker() =>
        new(TrackerKind.GitHubIssues, [Issue("acme/app#3", "#3", "Imported", "body")]);

    private static ExternalTrackerSyncService Service(FakeStore store, RecordingWork work, MockEventBus events) =>
        new(store, work, [Tracker()], events, NullLogger<ExternalTrackerSyncService>.Instance);

    private static Board TrackedBoard()
    {
        var now = DateTime.UtcNow;
        var board = new Board
        {
            Id = Guid.NewGuid(), ProjectId = Guid.NewGuid(), Name = "tracked", TrackerKind = TrackerKind.GitHubIssues,
            CreatedAt = now, UpdatedAt = now,
        };
        BoardColumn Column(string key, int order, CardStatus status, bool terminal) => new()
        {
            Id = Guid.NewGuid(), BoardId = board.Id, StateKey = key, Name = key, ColumnOrder = order, CardStatus = status,
            IsTerminal = terminal, CreatedAt = now, UpdatedAt = now, Board = board,
        };
        board.Columns.Add(Column("backlog", 0, CardStatus.Backlog, terminal: false));
        board.Columns.Add(Column("done", 1, CardStatus.Done, terminal: true));
        board.WorkflowDefinitions.Add(new BoardWorkflowDefinition
        {
            Id = Guid.NewGuid(), BoardId = board.Id, Version = 1, Name = "Tracked", IsActive = true, CreatedAt = now,
            UpdatedAt = now, Board = board, Content = """
                ---
                tracker:
                  kind: github_issues
                  repository: acme/app
                  active_states: [open]
                ---
                Work on {{ issue.identifier }}.
                """,
        });
        return board;
    }

    private sealed class FakeStore : IExternalTrackerSyncStore, ICardIdentifierReader
    {
        public List<Board> Boards { get; } = [];
        public List<string> ExistingIdentifiers { get; } = [];
        public List<Card> AddedCards { get; } = [];
        public List<ExternalIssueRef> AddedRefs { get; } = [];
        public List<Exception> SaveFailures { get; } = [];
        public string SaveFailureDescription { get; init; } = "";
        public List<string> Calls { get; } = [];

        public ICardIdentifierReader Identifiers => this;

        public Task<IReadOnlyList<string>> IdentifiersForBoardAsync(Guid boardId, CancellationToken ct)
        {
            Calls.Add("identifiers:" + boardId);
            return Task.FromResult<IReadOnlyList<string>>(ExistingIdentifiers.ToList());
        }

        public Task<List<Board>> ListTrackerBoardsAsync(Guid? boardId, CancellationToken ct)
        {
            Calls.Add("boards:" + boardId);
            return Task.FromResult(Boards.Where(b => boardId is null || b.Id == boardId).ToList());
        }

        public Task<Dictionary<string, ExternalIssueRef>> MapRefsAsync(TrackerKind trackerKind, List<string> externalIds,
            CancellationToken ct)
        {
            Calls.Add("refs:" + trackerKind + ":" + string.Join(",", externalIds));
            return Task.FromResult(new Dictionary<string, ExternalIssueRef>(StringComparer.Ordinal));
        }

        public Task<bool> IsCardLinkedAsync(Guid cardId, CancellationToken ct) => throw new InvalidOperationException("no marker");

        public Task<Card?> FindBoardCardAsync(Guid cardId, Guid boardId, CancellationToken ct) =>
            throw new InvalidOperationException("no marker");

        public Task<List<ExternalIssueRef>> ListStaleRefsAsync(TrackerKind trackerKind, Guid boardId,
            HashSet<string> activeExternalIds, CancellationToken ct)
        {
            Calls.Add("stale:" + trackerKind + ":" + boardId + ":" + string.Join(",", activeExternalIds));
            return Task.FromResult(new List<ExternalIssueRef>());
        }

        public Task<DateTime?> FindLastReopenAtAsync(Guid cardId, string trackerActor, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct) =>
            throw new InvalidOperationException("no queued card");

        public void AddCard(Card card) => AddedCards.Add(card);

        public void AddExternalIssueRef(ExternalIssueRef externalRef) => AddedRefs.Add(externalRef);

        public bool IsSaveFailure(Exception exception) => SaveFailures.Contains(exception);

        public string DescribeSaveFailure(Exception exception) => SaveFailureDescription;
    }

    private sealed class RecordingWork : IUnitOfWork
    {
        public Exception? Throw { get; init; }
        public int Saves { get; private set; }
        public int Discards { get; private set; }
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null,
            bool joinExisting = true) => throw new NotSupportedException();

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Throw is null ? Task.CompletedTask : Task.FromException(Throw);
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();

        public void Discard() => Discards++;
    }
}
