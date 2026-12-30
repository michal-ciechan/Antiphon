using System.Data;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CardTaskSettlement"/> over an in-memory <see cref="ICardTaskSettlementStore"/> (CARD-1729 Phase 9): a Working
/// task on a closed card is left running with one Warning event, one save and one change notice, and no brief read; a
/// listing sweep reads the closed cards only when an open bound task exists, decides "started" from the brief's status
/// (Sent is started, Pending is not, no session reads nothing) and skips tasks on open cards. The cancel path and the
/// transcript fallback stay in CardTaskSettlementTests and ClosedCardSweepTests on PostgreSQL;
/// Phase9CardTaskSettlementStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class CardTaskSettlementUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_working_task_is_left_running_with_one_warning_and_one_save()
    {
        var cardId = Guid.NewGuid();
        var working = Task(cardId, AgentTaskStatus.Working, sessionId: Guid.NewGuid());
        var store = new FakeStore { Bound = [working] };
        var work = new CountingWork();
        var events = new MockEventBus();
        var settlement = new CardTaskSettlement(store, work, null!, events, TimeProvider.System,
            NullLogger<CardTaskSettlement>.Instance);

        var result = await settlement.SettleClosedCardAsync(
            new CardClosure(cardId, "CARD-0001", Guid.NewGuid(), CardClosureKind.Closed, CardStatus.Done, "shipped", At), default);

        result.Canceled.ShouldBeEmpty();
        result.LeftOpen.Single().TaskId.ShouldBe(working.Id);
        var warning = store.Events.ShouldHaveSingleItem();
        warning.Type.ShouldBe(AgentTaskEventType.Warning);
        warning.Detail.ShouldContain("it was not stopped");
        work.Saves.ShouldBe(1);
        events.PublishedEvents.Single().EventName.ShouldBe("AgentTaskChanged");
        store.Calls.ShouldBe([$"bound:{cardId}"]);
    }

    [Test]
    public async Task A_listing_sweep_decides_started_from_the_brief_and_skips_open_cards()
    {
        var closed = new Card { Id = Guid.NewGuid(), Identifier = "CARD-0002", BoardId = Guid.NewGuid(),
            Status = CardStatus.Done, CompletedAt = At, TerminalReason = "done" };
        var sent = Task(closed.Id, AgentTaskStatus.Dispatched, sessionId: Guid.NewGuid());
        var pending = Task(closed.Id, AgentTaskStatus.Dispatched, sessionId: Guid.NewGuid());
        var unbound = Task(closed.Id, AgentTaskStatus.Dispatched, sessionId: null);
        var open = Task(Guid.NewGuid(), AgentTaskStatus.Queued, sessionId: null);
        var store = new FakeStore
        {
            Bound = [sent, pending, unbound, open],
            Closed = { [closed.Id] = closed },
            Briefs = { [sent.AgentSessionId!.Value] = QueuedMessageStatus.Sent, [pending.AgentSessionId!.Value] = QueuedMessageStatus.Pending },
        };
        var work = new CountingWork();
        var settlement = new CardTaskSettlement(store, work, null!, new MockEventBus(), TimeProvider.System,
            NullLogger<CardTaskSettlement>.Instance);

        var sweep = await settlement.SweepAsync(apply: false, default);

        sweep.Rows.Select(r => (r.TaskId, r.Started, r.Action)).ShouldBe([
            (sent.Id, true, ClosedCardSweepAction.Listed),
            (pending.Id, false, ClosedCardSweepAction.Listed),
            (unbound.Id, false, ClosedCardSweepAction.Listed)]);
        store.Calls.Count(c => c == "closed").ShouldBe(1);
        store.Calls.Count(c => c.StartsWith("brief:")).ShouldBe(2);
        work.Saves.ShouldBe(0);

        var empty = new FakeStore();
        (await new CardTaskSettlement(empty, work, null!, new MockEventBus(), TimeProvider.System,
            NullLogger<CardTaskSettlement>.Instance).SweepAsync(apply: false, default)).Rows.ShouldBeEmpty();
        empty.Calls.ShouldBe(["all"]);
    }

    private static AgentTask Task(Guid cardId, AgentTaskStatus status, Guid? sessionId) => new()
    {
        Id = Guid.NewGuid(), RootTaskId = Guid.NewGuid(), CardId = cardId, Status = status, AgentSessionId = sessionId,
        Title = "t", Goal = "g", CreatedAt = At.AddMinutes(-30), DispatchedAt = At.AddMinutes(-20),
    };

    private sealed class FakeStore : ICardTaskSettlementStore
    {
        public List<AgentTask> Bound { get; init; } = [];
        public Dictionary<Guid, Card> Closed { get; } = [];
        public Dictionary<Guid, QueuedMessageStatus> Briefs { get; } = [];
        public List<AgentTaskEvent> Events { get; } = [];
        public List<string> Calls { get; } = [];
        public ITranscriptPromptSpanStore PromptSpans => throw new InvalidOperationException("no transcript read expected");

        public Task<List<AgentTask>> ListOpenBoundTasksAsync(Guid cardId, CancellationToken ct)
        {
            Calls.Add($"bound:{cardId}");
            return System.Threading.Tasks.Task.FromResult(Bound.Where(t => t.CardId == cardId).ToList());
        }

        public Task<List<AgentTask>> ListOpenCardBoundTasksAsync(CancellationToken ct)
        {
            Calls.Add("all");
            return System.Threading.Tasks.Task.FromResult(Bound.ToList());
        }

        public Task<Dictionary<Guid, Card>> MapClosedCardsAsync(List<Guid> cardIds, CancellationToken ct)
        {
            Calls.Add("closed");
            return System.Threading.Tasks.Task.FromResult(Closed.Where(c => cardIds.Contains(c.Key))
                .ToDictionary(c => c.Key, c => c.Value));
        }

        public Task<QueuedMessageStatus?> FindBriefStatusAsync(Guid sessionId, string marker, DateTime? dispatchedAt,
            CancellationToken ct)
        {
            Calls.Add($"brief:{sessionId}");
            return System.Threading.Tasks.Task.FromResult<QueuedMessageStatus?>(
                Briefs.TryGetValue(sessionId, out var status) ? status : null);
        }

        public void AddEvent(AgentTaskEvent taskEvent) => Events.Add(taskEvent);
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new InvalidOperationException("no transaction expected");
        public Task SaveAsync(CancellationToken ct) { Saves++; return System.Threading.Tasks.Task.CompletedTask; }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("no TrySave expected");
        public void Discard() { }
    }
}
