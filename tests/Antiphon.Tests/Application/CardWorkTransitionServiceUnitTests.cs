using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CardWorkTransitionService.ScanAsync"/> over an in-memory <see cref="ICardWorkTransitionStore"/> (CARD-1729
/// Phase 9): a disabled sweep reads nothing; no candidate stops after one read; evidence that is not newer than the
/// card's last word (its newest Move or Reopen revision, else UpdatedAt) or that already matches the column moves
/// nothing. The moves themselves stay in CardWorkTransitionServiceTests on PostgreSQL;
/// Phase9CardWorkTransitionStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class CardWorkTransitionServiceUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_disabled_sweep_reads_nothing_and_no_candidate_stops_after_one_read()
    {
        var store = new FakeStore();
        (await Service(store, enabled: false, new ListLogger()).ScanAsync(default)).ShouldBe(0);
        store.Calls.ShouldBeEmpty();

        (await Service(store, enabled: true, new ListLogger()).ScanAsync(default)).ShouldBe(0);
        store.Calls.ShouldBe(["candidates"]);
    }

    [Test]
    public async Task Evidence_not_newer_than_the_last_word_moves_nothing()
    {
        var revised = new CardWorkTransitionCandidateRow(Guid.NewGuid(), "CARD-0001", CardStatus.Backlog, At.AddDays(-1));
        var touched = new CardWorkTransitionCandidateRow(Guid.NewGuid(), "CARD-0002", CardStatus.Backlog, At.AddMinutes(5));
        var already = new CardWorkTransitionCandidateRow(Guid.NewGuid(), "CARD-0003", CardStatus.InProgress, At.AddDays(-1));
        CardWorkTransitionTaskRow Dispatched(Guid cardId) => new(Guid.NewGuid(), cardId, AgentTaskRole.Code,
            AgentModelLevel.Medium, AgentTaskStatus.Working, At, null);
        var store = new FakeStore
        {
            Candidates = [revised, touched, already],
            Tasks = [Dispatched(revised.Id), Dispatched(touched.Id), Dispatched(already.Id)],
            Revisions = [new(revised.Id, At.AddMinutes(-1)), new(revised.Id, At.AddMinutes(1))],
        };
        var logger = new ListLogger();

        (await Service(store, enabled: true, logger).ScanAsync(default)).ShouldBe(0);

        store.Calls.ShouldBe(["candidates", "tasks", "revisions"]);
        store.CardIds.ShouldBe([revised.Id, touched.Id, already.Id]);
        logger.Entries.Count(e => e.Level == LogLevel.Debug && e.Message.Contains("was skipped")).ShouldBe(2);
        logger.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning);
    }

    private static CardWorkTransitionService Service(FakeStore store, bool enabled, ListLogger logger) => new(store, null!,
        Options.Create(new CardWorkTransitionSettings { Enabled = enabled }), logger);

    private sealed class FakeStore : ICardWorkTransitionStore
    {
        public List<CardWorkTransitionCandidateRow> Candidates { get; init; } = [];
        public List<CardWorkTransitionTaskRow> Tasks { get; init; } = [];
        public List<CardWorkTransitionRevisionRow> Revisions { get; init; } = [];
        public List<string> Calls { get; } = [];
        public List<Guid> CardIds { get; private set; } = [];

        public Task<List<CardWorkTransitionCandidateRow>> ListCandidatesAsync(CancellationToken ct)
        {
            Calls.Add("candidates");
            return Task.FromResult(Candidates.ToList());
        }

        public Task<List<CardWorkTransitionTaskRow>> ListBoundTasksAsync(List<Guid> cardIds, CancellationToken ct)
        {
            Calls.Add("tasks");
            CardIds = cardIds;
            return Task.FromResult(Tasks.Where(t => cardIds.Contains(t.CardId)).ToList());
        }

        public Task<List<CardWorkTransitionRevisionRow>> ListMoveRevisionsAsync(List<Guid> cardIds, CancellationToken ct)
        {
            Calls.Add("revisions");
            return Task.FromResult(Revisions.Where(r => cardIds.Contains(r.CardId)).ToList());
        }
    }

    private sealed class ListLogger : ILogger<CardWorkTransitionService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
