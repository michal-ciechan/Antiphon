using System.Reflection;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class CardServiceTrackerPushUnitTests
{
    [Test]
    public Task Unlinked_card_move_has_null_TrackerPush_and_zero_writes() =>
        MoveWithoutPushAsync(linked: false, CardStatus.Done);

    [Test]
    public Task Backlog_to_InProgress_on_a_linked_card_does_not_push() =>
        MoveWithoutPushAsync(linked: true, CardStatus.InProgress);

    private static async Task MoveWithoutPushAsync(bool linked, CardStatus targetStatus)
    {
        var board = new Board { Id = Guid.NewGuid(), TrackerKind = linked ? TrackerKind.GitHubIssues : TrackerKind.Internal };
        var source = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, CardStatus = CardStatus.Backlog };
        var target = new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = board.Id, CardStatus = targetStatus,
            IsTerminal = targetStatus == CardStatus.Done, IsActive = targetStatus == CardStatus.InProgress,
        };
        board.Columns.Add(source);
        board.Columns.Add(target);
        var card = new Card
        {
            Id = Guid.NewGuid(), Identifier = "CARD-0001", Status = CardStatus.Backlog,
            Board = board, BoardId = board.Id, BoardColumn = source, BoardColumnId = source.Id,
            ConcurrencyToken = Guid.NewGuid(),
        };
        if (linked)
            card.ExternalIssueRef = new ExternalIssueRef { CardId = card.Id, Card = card };
        var database = new InMemoryDatabase();
        var rows = database.Table(new InMemoryRows<Card>(row => row.Id), row => row.Id);
        rows.Insert(card);
        var work = database.OpenUnitOfWork();
        var store = DispatchProxy.Create<ICardStore, CardMoveStore>();
        var moveStore = (CardMoveStore)(object)store;
        moveStore.Initialize(rows, target, work);
        var push = new UnexpectedTrackerPush();
        var service = new CardService(store, new PassthroughContextUsage(), work,
            new InMemoryRowLocks(work), new InMemoryAdvisoryLocks(work),
            null!, null!, null!, new MockEventBus(), TimeProvider.System, null!, trackerStatePush: push);

        var result = await service.MoveAsync(card.Id, new MoveCardRequest(target.Id, card.ConcurrencyToken, "Move."), default);

        result.TrackerPush.ShouldBeNull();
        result.Card.Status.ShouldBe(targetStatus);
        rows.Snapshot().ShouldHaveSingleItem().Status.ShouldBe(targetStatus);
    }

    public class CardMoveStore : DispatchProxy
    {
        private InMemoryRows<Card> _rows = null!;
        private BoardColumn _target = null!;
        private InMemoryUnitOfWork _work = null!;
        private Card? _staged;

        internal void Initialize(InMemoryRows<Card> rows, BoardColumn target, InMemoryUnitOfWork work)
        {
            _rows = rows;
            _target = target;
            _work = work;
            work.Participate(() =>
            {
                if (_staged is { } card)
                    _rows.Update(card).ShouldBeTrue();
                _staged = null;
            }, () => _staged = null);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(ICardStore.FindCardForUpdateAsync) or nameof(ICardStore.FindCardAsync) =>
                Task.FromResult(_rows.FirstOrDefault(row => row.Id == (Guid)args![0]!)),
            nameof(ICardStore.FindColumnAsync) => Task.FromResult<BoardColumn?>(
                _target.Id == (Guid)args![0]! ? _target : null),
            nameof(ICardStore.SaveCardWriteAsync) => SaveAsync((Card)args![0]!, (CancellationToken)args[1]!),
            nameof(ICardStore.LoadBlockersAsync) => Task.FromResult(new Dictionary<Guid, List<CardBlockerSummaryDto>>()),
            _ => throw new InvalidOperationException($"Unexpected card store call {method.Name}."),
        };

        private Task SaveAsync(Card card, CancellationToken ct)
        {
            _staged = card;
            return _work.SaveAsync(ct);
        }
    }

    private sealed class UnexpectedTrackerPush : ICardStatePush
    {
        public Task<TrackerCardStatePushResult?> PushForCardAsync(Guid cardId, CancellationToken ct) =>
            throw new InvalidOperationException("This move must leave the tracker untouched.");
    }

    private sealed class PassthroughContextUsage : ICardContextUsageReader
    {
        public Task<CardDto> AttachAsync(CardDto card, ContextWindowSettings settings, ILogger? logger, CancellationToken ct) =>
            Task.FromResult(card);
    }
}
