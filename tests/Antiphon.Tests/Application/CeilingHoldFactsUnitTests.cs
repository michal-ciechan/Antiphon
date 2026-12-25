using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CeilingHoldFacts.DescribeAsync"/> over an in-memory <see cref="ICeilingHoldFactsStore"/> (CARD-1729 Phase 9):
/// an inactive hold reads nothing; a session whose generation no longer matches is null after one read and never reaches
/// the deadline reads; a matching generation describes the hold from the deadline store's last entry. The phase verdicts
/// stay in TaskCeilingControlTests on PostgreSQL; Phase9CeilingHoldFactsStoreTests covers the query.
/// </summary>
[Category("Unit")]
public sealed class CeilingHoldFactsUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task An_inactive_hold_reads_nothing()
    {
        var store = new FakeStore();
        var task = HeldTask();
        task.CeilingAcknowledgedAt = At;

        (await CeilingHoldFacts.DescribeAsync(store, task, At, new DelegationSettings(), default)).ShouldBeNull();

        store.GenerationReads.ShouldBe(0);
        store.Deadline.Reads.ShouldBe(0);
    }

    [Test]
    public async Task A_changed_generation_is_null_after_one_read()
    {
        var store = new FakeStore { Matches = false };
        var task = HeldTask();

        (await CeilingHoldFacts.DescribeAsync(store, task, At, new DelegationSettings(), default)).ShouldBeNull();

        store.GenerationReads.ShouldBe(1);
        store.LastStartedAt.ShouldBe(task.CeilingHoldSessionStartedAt);
        store.Deadline.Reads.ShouldBe(0);
    }

    [Test]
    public async Task A_matching_generation_describes_the_hold_from_the_last_entry()
    {
        var store = new FakeStore { Matches = true };
        store.Deadline.GrokRulesUnsettled = true; // no phase verdict: the ceiling is the only deadline
        store.Deadline.LastEntry = new TaskDeadlineTranscriptEntry(7, "assistant_text", At.AddMinutes(-3));
        var task = HeldTask();

        var facts = (await CeilingHoldFacts.DescribeAsync(store, task, At, new DelegationSettings(), default)).ShouldNotBeNull();

        facts.EpisodeId.ShouldBe(task.CeilingHoldEpisodeId!.Value);
        facts.LastTranscriptKind.ShouldBe("assistant_text");
        facts.PhaseDeadlineAt.ShouldBeNull();
        facts.Question.ShouldContain("No phase deadline covers this tail");
        store.GenerationReads.ShouldBe(1);
    }

    private static AgentTask HeldTask()
    {
        var sessionId = Guid.NewGuid();
        var dispatched = At.AddMinutes(-90);
        return new AgentTask
        {
            Id = Guid.NewGuid(), Status = AgentTaskStatus.Working, Attempt = 1, AgentSessionId = sessionId,
            DispatchedAt = dispatched, CeilingHoldEpisodeId = Guid.NewGuid(), CeilingHeldAt = At.AddMinutes(-1),
            CeilingHoldAttempt = 1, CeilingHoldSessionId = sessionId, CeilingHoldDispatchedAt = dispatched,
            CeilingHoldSessionStartedAt = dispatched, ResolvedCeilingMinutes = 60, ResolvedCeilingSource = "default",
            NextCeilingMinutes = 60,
        };
    }

    private sealed class FakeStore : ICeilingHoldFactsStore
    {
        public bool Matches { get; init; }
        public int GenerationReads { get; private set; }
        public DateTime? LastStartedAt { get; private set; }
        public InMemoryTaskDeadlineStore Deadline { get; } = new();
        public ITaskDeadlineStore Deadlines => Deadline;

        public Task<bool> SessionGenerationMatchesAsync(Guid sessionId, DateTime? startedAt, CancellationToken ct)
        {
            GenerationReads++;
            LastStartedAt = startedAt;
            return Task.FromResult(Matches);
        }
    }
}
