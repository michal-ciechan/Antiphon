using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CardDiagnosisSweep"/> over an in-memory <see cref="ICardDiagnosisSweepStore"/> (CARD-1729 Phase 9): the
/// store is asked with the open statuses, the retry window and the clamped attempt cap; fully labelled cards drop out in
/// memory, the rest order Backlog, NeedsDecision, InProgress, Review and are capped at the batch; a disabled tick reads
/// nothing. CardDiagnosisSweepTests covers the sweep on PostgreSQL and Phase9CardDiagnosisSweepStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class CardDiagnosisSweepUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Select_asks_the_store_then_filters_orders_and_caps_in_memory()
    {
        var review = Card(CardStatus.Review);
        var inProgress = Card(CardStatus.InProgress);
        var decision = Card(CardStatus.NeedsDecision);
        var backlogOld = Card(CardStatus.Backlog, created: -2);
        var backlogNew = Card(CardStatus.Backlog, created: -1);
        var labelled = Card(CardStatus.Backlog, labels: ["complexity:low", "ui:none"]);
        var store = new FakeStore([review, inProgress, decision, backlogOld, backlogNew, labelled]);
        var sweep = Sweep(store, new DelegationSettings
        {
            DiagnoseSweepBatch = 4, DiagnoseRetryHours = 24, DiagnoseMaxAttemptsPerCard = 0,
        });

        var ids = await sweep.SelectAsync(default);

        ids.ShouldBe([backlogNew.Id, backlogOld.Id, decision.Id, inProgress.Id]);
        var read = store.CandidateReads.ShouldHaveSingleItem();
        read.Statuses.ShouldBe([CardStatus.Backlog, CardStatus.InProgress, CardStatus.Review, CardStatus.NeedsDecision]);
        read.RetryAfter.ShouldBe(Now.UtcDateTime.AddHours(-24));
        read.MaxAttempts.ShouldBe(1);
    }

    [Test]
    public async Task A_disabled_tick_reads_nothing()
    {
        var store = new FakeStore([Card(CardStatus.Backlog)]);
        var sweep = Sweep(store, new DelegationSettings { DiagnoseEnabled = false, DiagnoseSweepEnabled = true });

        (await sweep.TickAsync(default)).ShouldBe(0);

        store.CandidateReads.ShouldBeEmpty();
        store.CostReads.ShouldBe(0);
    }

    private static CardDiagnosisSweep Sweep(FakeStore store, DelegationSettings settings) =>
        new(store, new DiagnoseQueue(), provisioner: null!, Options.Create(settings), new FakeTimeProvider(Now));

    private static Card Card(CardStatus status, int created = 0, string[]? labels = null) => new()
    {
        Id = Guid.NewGuid(), Status = status, CreatedAt = Now.UtcDateTime.AddDays(created),
        LabelsJson = BoardService.SerializeLabels(labels ?? []),
    };

    private sealed class FakeStore(List<Card> candidates) : ICardDiagnosisSweepStore
    {
        public List<(CardStatus[] Statuses, DateTime RetryAfter, int MaxAttempts)> CandidateReads { get; } = [];
        public int CostReads { get; private set; }

        public Task<List<Card>> ListCandidatesAsync(
            CardStatus[] openStatuses, DateTime retryAfter, int maxAttempts, CancellationToken ct)
        {
            CandidateReads.Add((openStatuses, retryAfter, maxAttempts));
            return Task.FromResult(candidates.ToList());
        }

        public Task<decimal?> SumDiagnoseCostAsync(DateTime start, DateTime end, CancellationToken ct)
        {
            CostReads++;
            return Task.FromResult<decimal?>(null);
        }
    }
}
