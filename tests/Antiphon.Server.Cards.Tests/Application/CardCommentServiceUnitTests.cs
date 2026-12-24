using System.Data;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CardCommentService"/> over an in-memory <see cref="ICardCommentStore"/> (CARD-1729 Phase 9; no test
/// isolated it before): a comment is trimmed, stamped, added and saved once, then BoardChanged is published; a missing
/// card is NotFound for both list and create, and an invalid body never reaches the store.
/// Phase9CardCommentStoreTests covers the queries on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class CardCommentServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 11, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Create_trims_adds_saves_once_and_publishes_board_changed()
    {
        var card = new Card { Id = Guid.NewGuid(), BoardId = Guid.NewGuid() };
        var store = new FakeStore { Card = card };
        var work = new CountingWork();
        var events = new MockEventBus();
        var service = new CardCommentService(store, work, events, new FakeTimeProvider(Now));

        var dto = await service.CreateAsync(card.Id, new CreateCardDiscussionRequest("  hello  ", "  operator "), default);

        var added = store.Added.ShouldHaveSingleItem();
        (added.Body, added.Author, added.Origin, added.CreatedAt, added.Card).ShouldBe(
            ("hello", "operator", CardCommentOrigin.Antiphon, Now.UtcDateTime, card));
        dto.Id.ShouldBe(added.Id);
        work.Saves.ShouldBe(1);
        events.PublishedEvents.ShouldHaveSingleItem().EventName.ShouldBe("BoardChanged");
        (await service.ListAsync(card.Id, default)).Select(c => c.Id).ShouldBe([added.Id]);
    }

    [Test]
    public async Task Missing_card_is_not_found_and_an_empty_body_never_reaches_the_store()
    {
        var store = new FakeStore();
        var work = new CountingWork();
        var service = new CardCommentService(store, work, new MockEventBus(), new FakeTimeProvider(Now));

        await Should.ThrowAsync<NotFoundException>(() => service.ListAsync(Guid.NewGuid(), default));
        await Should.ThrowAsync<NotFoundException>(() =>
            service.CreateAsync(Guid.NewGuid(), new CreateCardDiscussionRequest("body"), default));
        store.CardReads.ShouldBe(2);
        await Should.ThrowAsync<ValidationException>(() =>
            service.CreateAsync(Guid.NewGuid(), new CreateCardDiscussionRequest("   "), default));
        store.CardReads.ShouldBe(2);
        store.Added.ShouldBeEmpty();
        work.Saves.ShouldBe(0);
    }

    private sealed class FakeStore : ICardCommentStore
    {
        public Card? Card { get; init; }
        public List<CardComment> Added { get; } = [];
        public int CardReads { get; private set; }

        public Task<Card?> FindCardAsync(Guid cardId, CancellationToken ct)
        {
            CardReads++;
            return Task.FromResult(Card?.Id == cardId ? Card : null);
        }

        public Task<List<CardComment>> ListCommentsAsync(Guid cardId, CancellationToken ct) =>
            Task.FromResult(Added.Where(c => c.CardId == cardId).ToList());

        public void AddComment(CardComment comment) => Added.Add(comment);
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new InvalidOperationException("no transaction expected");
        public Task SaveAsync(CancellationToken ct) { Saves++; return Task.CompletedTask; }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("no TrySave expected");
        public void Discard() { }
    }
}
