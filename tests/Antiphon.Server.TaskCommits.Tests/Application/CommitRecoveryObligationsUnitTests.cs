using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CommitRecoveryObligations"/>' loaders over an in-memory <see cref="ICommitRecoveryObligationsStore"/>
/// (CARD-1729 Phase 9): the single-task loader applies the rule to one read; the set loader reads nothing for an empty
/// set, passes each id once and omits tasks with nothing pending; the saved-failure loader reads the starts and
/// abandonments and keeps only a proven pair. CommitRecoveryObligationsLoaderTests keeps the loaders on PostgreSQL;
/// Phase9CommitRecoveryObligationsStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class CommitRecoveryObligationsUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task The_single_task_loader_applies_the_rule_to_one_read()
    {
        var task = Guid.NewGuid();
        var resolved = Event(task, AgentTaskEventType.CommitRecoveryStarted, "s1", -30);
        var open = Event(task, AgentTaskEventType.CommitRecoveryStarted, "s2", -10);
        var store = new FakeStore
        {
            Events =
            {
                resolved, open,
                Event(task, AgentTaskEventType.CommitRecoveryNotNeeded, $"{resolved.Id:D} NothingToCommit", -29),
                Event(Guid.NewGuid(), AgentTaskEventType.CommitRecoveryStarted, "other", -10),
            },
        };

        var pending = await CommitRecoveryObligations.LoadUnresolvedAsync(store, task, default);

        var only = pending.ShouldHaveSingleItem();
        (only.TaskId, only.EventId, only.Settlement, only.StartedAt).ShouldBe((task, open.Id, "s2", open.At));
        store.Calls.ShouldBe(["relevant:" + task]);
    }

    [Test]
    public async Task The_set_loader_reads_nothing_for_an_empty_set_and_omits_tasks_with_nothing_pending()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var store = new FakeStore();
        (await CommitRecoveryObligations.LoadUnresolvedAsync(store, Array.Empty<Guid>(), default)).ShouldBeEmpty();
        store.Calls.ShouldBeEmpty();

        var startA = Event(a, AgentTaskEventType.CommitRecoveryStarted, "s", -20);
        var startB = Event(b, AgentTaskEventType.CommitRecoveryStarted, "s", -20);
        store.Events.AddRange([startA, startB, Event(b, AgentTaskEventType.Committed, "c", -5)]);

        var pending = await CommitRecoveryObligations.LoadUnresolvedAsync(store, [a, b, c, a], default);

        pending.Keys.ShouldBe([a]);
        pending[a].ShouldHaveSingleItem().EventId.ShouldBe(startA.Id);
        store.Calls.ShouldBe(["relevant-set:" + string.Join(",", a, b, c)]);
    }

    [Test]
    public async Task The_saved_failure_loader_keeps_only_a_proven_abandonment()
    {
        var task = Guid.NewGuid();
        var proven = Event(task, AgentTaskEventType.CommitRecoveryStarted, "s1", -30);
        var unproven = Event(task, AgentTaskEventType.CommitRecoveryStarted, "s2", -20);
        var reason = $"died; {proven.Id:D} (settlement s1); {unproven.Id:D} (settlement s2)";
        var store = new FakeStore
        {
            Events =
            {
                proven, unproven,
                Event(task, AgentTaskEventType.CommitRecoveryAbandoned,
                    $"{proven.Id:D} {CommitRecoveryObligations.DeadSessionReconcilerSweep}: {reason}", -1),
                Event(task, AgentTaskEventType.CommitRecoveryAbandoned, $"{unproven.Id:D} requeue:x: other", -1),
            },
        };

        var selected = await CommitRecoveryObligations.LoadAbandonedForSavedFailureAsync(store, task, reason, default);

        selected.ShouldHaveSingleItem().EventId.ShouldBe(proven.Id);
        store.Calls.ShouldBe(["starts-abandonments:" + task]);
    }

    private static AgentTaskEvent Event(Guid task, AgentTaskEventType type, string detail, int minutes) => new()
    {
        Id = Guid.NewGuid(), AgentTaskId = task, Type = type, Detail = detail, At = At.AddMinutes(minutes),
    };

    private sealed class FakeStore : ICommitRecoveryObligationsStore
    {
        private static readonly AgentTaskEventType[] Relevant =
        [
            AgentTaskEventType.Committed, AgentTaskEventType.CommitRecoveryStarted,
            AgentTaskEventType.CommitRecoveryNotNeeded, AgentTaskEventType.CommitRecoveryAbandoned,
        ];

        public List<AgentTaskEvent> Events { get; } = [];
        public List<string> Calls { get; } = [];

        public Task<List<AgentTaskEvent>> ListRelevantEventsAsync(Guid taskId, CancellationToken ct)
        {
            Calls.Add("relevant:" + taskId);
            return Task.FromResult(Events.Where(e => e.AgentTaskId == taskId && Relevant.Contains(e.Type)).ToList());
        }

        public Task<List<AgentTaskEvent>> ListRelevantEventsAsync(Guid[] taskIds, CancellationToken ct)
        {
            Calls.Add("relevant-set:" + string.Join(",", taskIds));
            return Task.FromResult(Events.Where(e => taskIds.Contains(e.AgentTaskId) && Relevant.Contains(e.Type)).ToList());
        }

        public Task<List<AgentTaskEvent>> ListStartsAndAbandonmentsAsync(Guid taskId, CancellationToken ct)
        {
            Calls.Add("starts-abandonments:" + taskId);
            return Task.FromResult(Events.Where(e => e.AgentTaskId == taskId && e.Type is AgentTaskEventType.CommitRecoveryStarted
                or AgentTaskEventType.CommitRecoveryAbandoned).ToList());
        }
    }
}
