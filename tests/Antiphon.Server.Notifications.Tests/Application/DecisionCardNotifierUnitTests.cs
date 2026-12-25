using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="DecisionCardNotifier"/> over an in-memory <see cref="IDecisionCardNotifierStore"/> (CARD-1729 Phase 9): a
/// notifier with WakeOnDecision off reads nothing; with no digest channel it stops after the channel read, before the
/// attention projection or any card read, and saves nothing. DecisionCardNotifierTests keeps the ping and stamp cases on
/// PostgreSQL; Phase9DecisionCardNotifierStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class DecisionCardNotifierUnitTests
{
    [Test]
    public async Task A_notifier_without_wake_on_decision_reads_nothing()
    {
        var store = new FakeStore { ChannelIds = [Guid.NewGuid()] };

        await Notifier(store, wake: false).SweepAsync(default);

        store.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task No_digest_channel_stops_after_the_channel_read()
    {
        var store = new FakeStore();

        // The attention service and channel service are null: reaching either would throw.
        await Notifier(store, wake: true).SweepAsync(default);

        store.Calls.ShouldBe(["channels"]);
    }

    private static DecisionCardNotifier Notifier(FakeStore store, bool wake) =>
        new(store, new NoSaveWork(), null!, null!, Options.Create(new DigestSettings { WakeOnDecision = wake }),
            new FakeTimeProvider(), NullLogger<DecisionCardNotifier>.Instance);

    private sealed class FakeStore : IDecisionCardNotifierStore
    {
        public List<Guid> ChannelIds { get; init; } = [];
        public List<string> Calls { get; } = [];

        public Task<List<Guid>> ListDigestChannelIdsAsync(CancellationToken ct)
        {
            Calls.Add("channels");
            return Task.FromResult(ChannelIds.ToList());
        }

        public Task<List<Card>> ListDecisionCardsAsync(IReadOnlyCollection<Guid> cardIds, CancellationToken ct)
        {
            Calls.Add("cards");
            return Task.FromResult(new List<Card>());
        }
    }

    private sealed class NoSaveWork : IUnitOfWork
    {
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null,
            bool joinExisting = true) => throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct) => throw new InvalidOperationException("no save expected");
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();
    }
}
