using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class CardDiagnosisDecisionTests
{
    [Test]
    public async Task a_held_alias_creates_no_seat_row_and_ledgers_DegradedHeld()
    {
        using var h = new Harness(held: true);
        var specialist = await h.EnsureSpecialistAsync();
        var card = h.SeedCard();

        await h.Diagnose.RunCardAsync(card.Id, forced: false, CancellationToken.None);

        h.RunCount(specialist.Id).ShouldBe(0);
        h.Ledger.Snapshot().Where(row => row.CardId == card.Id).ShouldHaveSingleItem().Outcome
            .ShouldBe(DiagnosisOutcome.DegradedHeld);
    }

    [Test]
    public async Task a_spent_budget_creates_no_seat_row_and_ledgers_DegradedBudget()
    {
        using var h = new Harness();
        var specialist = await h.EnsureSpecialistAsync();
        h.SeedDiagnoseCost(2.00m);
        var card = h.SeedCard();

        await h.Diagnose.RunCardAsync(card.Id, forced: false, CancellationToken.None);

        h.RunCount(specialist.Id).ShouldBe(0);
        h.Ledger.Snapshot().Where(row => row.CardId == card.Id).ShouldHaveSingleItem().Outcome
            .ShouldBe(DiagnosisOutcome.DegradedBudget);
    }

    [Test]
    public async Task both_families_already_present_skips_without_a_seat_row()
    {
        using var h = new Harness();
        var specialist = await h.EnsureSpecialistAsync();
        var card = h.SeedCard(labels: ["complexity:medium", "ui:no"]);

        await h.Diagnose.RunCardAsync(card.Id, forced: false, CancellationToken.None);

        h.RunCount(specialist.Id).ShouldBe(0);
        h.Ledger.Snapshot().Where(row => row.CardId == card.Id).ShouldHaveSingleItem().Outcome
            .ShouldBe(DiagnosisOutcome.SkippedAlreadyLabelled);
    }

    private sealed class Harness : IDisposable
    {
        private readonly TimeProvider _clock = new FakeTimeProvider(new DateTimeOffset(2100, 1, 1, 12, 0, 0, TimeSpan.Zero));
        private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("diagnose-decision-");
        private readonly DiagnoseProvisioner _provisioner;
        private readonly SpecialistTaskRunnerDecisionTests.DecisionStore _runs;
        private readonly DecisionStore _store;

        public Harness(bool held = false)
        {
            var db = new InMemoryDatabase();
            var work = db.OpenUnitOfWork();
            var settings = Options.Create(new DelegationSettings { DiagnoseEnabled = true, DiagnoseDailyBudgetUsd = 2m });
            var seats = new InMemoryStandingSpecialistStore();
            _provisioner = new DiagnoseProvisioner(seats, settings, _clock, NullLogger<DiagnoseProvisioner>.Instance);
            var id = Guid.NewGuid();
            var seat = new Agent
            {
                Id = id, Name = "Diagnose", Slug = DiagnoseProvisioner.Slug(settings.Value), Kind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Low, StandingSpecialistRole = AgentTaskRole.Diagnose,
                StandingSpecialistOwnerId = id, WorkingDirectory = _scratch.FullName,
            };
            seats.Agents.Insert(seat);
            _runs = new SpecialistTaskRunnerDecisionTests.DecisionStore(work, seat);
            _store = new DecisionStore(work, _runs.Tasks);
            var runner = new SpecialistTaskRunner(_runs, work, new InMemorySetBasedWriter(db), _clock, NullLogger.Instance);
            Diagnose = new DiagnoseService(_store, work, _provisioner, settings, new MockEventBus(), _clock,
                NullLogger<DiagnoseService>.Instance, runner, held ? new HeldAvailability() : null);
        }

        public DiagnoseService Diagnose { get; }
        public InMemoryRows<DiagnosisRecord> Ledger => _store.Ledger;

        public async Task<Agent> EnsureSpecialistAsync() =>
            (await _provisioner.EnsureAsync(default))!;

        public void Dispose() => _scratch.Delete(recursive: true);

        public int RunCount(Guid seatId) => _runs.Tasks.Snapshot().Count(t => t.AgentId == seatId);

        public Card SeedCard(IReadOnlyList<string>? labels = null)
        {
            var card = new Card { Id = Guid.NewGuid(), LabelsJson = BoardService.SerializeLabels(labels ?? []) };
            _store.Cards.Insert(card);
            return card;
        }

        public void SeedDiagnoseCost(decimal costUsd) => _runs.Tasks.Insert(new AgentTask
        {
            Id = Guid.NewGuid(), Role = AgentTaskRole.Diagnose, CreatedAt = _clock.GetUtcNow().UtcDateTime,
            CostUsd = costUsd,
        });
    }

    private sealed class DecisionStore : IDiagnoseStore
    {
        private readonly InMemoryRows<AgentTask> _tasks;
        private DiagnosisRecord? _pending;

        public DecisionStore(InMemoryUnitOfWork work, InMemoryRows<AgentTask> tasks)
        {
            _tasks = tasks;
            Cards = work.Database.Table(new InMemoryRows<Card>(c => c.Id), c => c.Id);
            Ledger = work.Database.Table(new InMemoryRows<DiagnosisRecord>(d => d.Id), d => d.Id);
            work.Participate(() =>
            {
                if (_pending is { } row)
                    Ledger.Insert(row);
                _pending = null;
            }, () => _pending = null);
        }

        public InMemoryRows<Card> Cards { get; }
        public InMemoryRows<DiagnosisRecord> Ledger { get; }

        public Task<Card?> FindCardAsync(Guid id, bool tracked, CancellationToken ct) =>
            !tracked ? Task.FromResult(Cards.FirstOrDefault(c => c.Id == id)) : throw new NotSupportedException();

        public Task<decimal> SumSpendAsync(DateTime start, DateTime end, CancellationToken ct) =>
            Task.FromResult(_tasks.Snapshot().Where(t => t.Role == AgentTaskRole.Diagnose
                && t.CreatedAt >= start && t.CreatedAt < end).Sum(t => t.CostUsd));

        public void AddDiagnosis(DiagnosisRecord diagnosis) => _pending = diagnosis;
        public Task<AgentTask?> FindTaskAsync(Guid id, bool tracked, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> FindCardIdentifierAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<DiagnosisLedgerRows> ListAsync(Guid? cardId, Guid? taskId, DateTime? since,
            DiagnosisOutcome? outcome, DiagnosisKind? kind, int take, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<DiagnosisRecord>> ListForStatsAsync(DateTime? start, CancellationToken ct) => throw new NotSupportedException();
        public void AddEvent(AgentTaskEvent taskEvent) => throw new NotSupportedException();
        public Task SaveLabelsAsync(string cardIdentifier, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class HeldAvailability : IModelAvailability
    {
        public Task<bool> IsHeldAsync(AgentKind kind, string alias, CancellationToken ct) =>
            Task.FromResult(true);
    }
}
