using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="SessionCompactionTracker.StageAsync"/> over an in-memory <see cref="ISessionCompactionFactsStore"/>
/// (CARD-1729 Phase 9): no pending insert reads nothing; a stored row is folded without a backfill; a missing row is
/// backfilled from the three narrow reads, added, and the pending rows folded on top. Phase9SessionCompactionFactsStoreTests
/// covers the change-tracker and facts reads.
/// </summary>
[Category("Unit")]
public sealed class SessionCompactionTrackerStageUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task No_pending_insert_reads_nothing()
    {
        var store = new FakeStore([], null);

        await SessionCompactionTracker.StageAsync(store, Guid.NewGuid(), default);

        store.Calls.ShouldBe(["pending"]);
        store.Added.ShouldBeEmpty();
    }

    [Test]
    public async Task A_stored_row_is_folded_without_a_backfill()
    {
        var sessionId = Guid.NewGuid();
        var facts = new SessionCompactionFacts { AgentSessionId = sessionId, CoveredThroughSequence = 3, NewestActivityAt = Now.AddHours(-1) };
        var store = new FakeStore([Entry(sessionId, 4, TranscriptKinds.QueueEnqueue, Now)], facts);

        await SessionCompactionTracker.StageAsync(store, sessionId, default);

        store.Calls.ShouldBe(["pending", "facts"]);
        store.Added.ShouldBeEmpty();
        facts.CoveredThroughSequence.ShouldBe(4);
        facts.NewestActivityAt.ShouldBe(Now);
    }

    [Test]
    public async Task A_missing_row_is_backfilled_from_the_narrow_reads_added_and_the_pending_rows_folded_on_top()
    {
        var sessionId = Guid.NewGuid();
        var compactAt = Now.AddMinutes(-30);
        var store = new FakeStore([Entry(sessionId, 9, TranscriptKinds.QueueEnqueue, Now)], null)
        {
            Newest = Now.AddMinutes(-10),
            Signals = [new CompactionSignalRow(5, TranscriptKinds.CompactBoundary, "Context compacted (auto)", compactAt, compactAt)],
        };

        await SessionCompactionTracker.StageAsync(store, sessionId, default);

        store.Calls.ShouldBe(["pending", "facts", "newest", "signals", "usage"]);
        var added = store.Added.ShouldHaveSingleItem();
        added.AgentSessionId.ShouldBe(sessionId);
        added.CooldownSignalAt.ShouldBe(compactAt);
        added.AutoBySequence.ShouldBe(5);
        added.NewestActivityAt.ShouldBe(Now);
        added.CoveredThroughSequence.ShouldBe(9);
    }

    private static TranscriptEntry Entry(Guid sessionId, long sequence, string kind, DateTime at) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind, Timestamp = at, CreatedAt = at,
    };

    private sealed class FakeStore(List<TranscriptEntry> pending, SessionCompactionFacts? facts)
        : ISessionCompactionFactsStore, IContextCompactionStore
    {
        public List<string> Calls { get; } = [];
        public List<SessionCompactionFacts> Added { get; } = [];
        public DateTime? Newest { get; init; }
        public List<CompactionSignalRow> Signals { get; init; } = [];

        public IReadOnlyList<TranscriptEntry> PendingTranscriptInserts(Guid sessionId)
        {
            Calls.Add("pending");
            return pending;
        }

        public Task<SessionCompactionFacts?> FindTrackedFactsAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("facts");
            return Task.FromResult(facts);
        }

        public void AddFacts(SessionCompactionFacts row) => Added.Add(row);

        public IContextCompactionStore Reads => this;

        public Task<DateTime?> ReadNewestActivityAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("newest");
            return Task.FromResult(Newest);
        }

        public Task<List<CompactionSignalRow>> ReadCompactSignalsAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("signals");
            return Task.FromResult(Signals);
        }

        public Task<CompactionUsageRead> ReadUsageInputsAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("usage");
            return Task.FromResult(new CompactionUsageRead(null, null));
        }

        public Task<List<ContextCompactionSessionRow>> ListRunningSessionsAsync(AgentKind[] kinds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Agent>> ListClaimingAgentsAsync(List<string> sessionIdTexts, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsRunningAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasOpenSupervisionMessageAsync(Guid sessionId, DateTime sentCutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ContextCompactionTranscriptRow>> ListTranscriptRowsAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionCompactionFacts?> ReadFactsAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<SessionQueuedMessage>> ListTimedOutSupervisionMessagesAsync(Guid sessionId, DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasAutoCompactFailedSinceAsync(Guid sessionId, string dedupKey, DateTime sinceUtc, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasManualCompactBoundaryAfterAsync(Guid sessionId, long floor, CancellationToken ct) => throw new NotSupportedException();
    }
}
