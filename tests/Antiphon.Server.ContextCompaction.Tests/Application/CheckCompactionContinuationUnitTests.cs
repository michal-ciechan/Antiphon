using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CheckCompactionContinuationService"/> over an in-memory <see cref="ICheckCompactionContinuationStore"/>
/// and a recording <see cref="IUnitOfWork"/> (CARD-1729 Phase 9): a sweep with discovery off reconciles first and reads
/// no seat; a failed reconcile discards the unit of work and goes on to the next episode; a seat an unresolved episode
/// holds stops after the admission read; an unchanged fact load reuses the cached facts after the check, human and
/// stamp reads; the store's capacity-hold reason literal equals ApiErrorRecoveryService's. The CheckCompaction* classes keep the episode scenarios on PostgreSQL;
/// Phase9CheckCompactionContinuationStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class CheckCompactionContinuationUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_sweep_with_discovery_off_reconciles_first_and_reads_no_seat()
    {
        var store = new FakeStore();
        var work = new RecordingWork();

        (await Service(store, work, new DelegationSettings { Enabled = false }).SweepAsync(default)).ShouldBe(0);

        store.Calls.ShouldBe(["unresolved"]);
        (work.Saves, work.Discards).ShouldBe((0, 0));
    }

    [Test]
    public async Task A_failed_reconcile_discards_the_unit_of_work_and_goes_on()
    {
        var (failing, gone) = (Guid.NewGuid(), Guid.NewGuid());
        var store = new FakeStore { Unresolved = [failing, gone], FailEpisode = failing };
        var work = new RecordingWork();

        await Service(store, work, new DelegationSettings { Enabled = false }).SweepAsync(default);

        store.Calls.ShouldBe(["unresolved", "episode:" + failing, "episode:" + gone]);
        work.Discards.ShouldBe(1);
    }

    [Test]
    public async Task A_seat_an_unresolved_episode_holds_stops_after_the_admission_read()
    {
        var seat = Guid.NewGuid();
        var store = new FakeStore { Seats = [seat], Blocked = true };

        await Service(store, new RecordingWork(), Enabled()).SweepAsync(default);

        store.Calls.ShouldBe(["unresolved", "seats", "blocks:" + seat]);
    }

    [Test]
    public async Task An_unchanged_fact_load_reuses_the_cached_facts()
    {
        var sessionId = Guid.NewGuid();
        var store = new FakeStore { Stamp = new CheckCompactionTranscriptStamp(0, -1, 0) };
        var service = Service(store, new RecordingWork(), Enabled());

        (await service.LoadFactsAsync(sessionId, Now, default)).ShouldBeEmpty();
        store.Calls.ShouldBe(["check-ids", "human-bodies", "stamp", "slim"]);

        store.Calls.Clear();
        (await service.LoadFactsAsync(sessionId, Now, default)).ShouldBeEmpty();
        store.Calls.ShouldBe(["check-ids", "human-bodies", "stamp"]);
    }

    [Test]
    public void The_stores_capacity_hold_literal_equals_the_api_error_recovery_reason()
    {
        // The store's copy of SessionMessageQueueService.HasTerminalCapacityHoldAsync keeps the reason a SQL literal.
        Antiphon.Server.Infrastructure.Data.CheckCompactionContinuationStore.WallUnparsedFailureReason
            .ShouldBe(ApiErrorRecoveryService.WallUnparsedFailureReason);
    }

    private static DelegationSettings Enabled() => new()
    {
        Enabled = true, CheckEnabled = true, CheckInterpreterEnabled = true, CheckCompactionContinuationWaitMinutes = 10,
    };

    private static CheckCompactionContinuationService Service(FakeStore store, RecordingWork work, DelegationSettings settings) =>
        new(store, work, new FakeTimeProvider(new DateTimeOffset(Now)), Options.Create(settings),
            new CheckCompactionContinuationGate(), NullLogger<CheckCompactionContinuationService>.Instance);

    private sealed class FakeStore : ICheckCompactionContinuationStore
    {
        public List<Guid> Unresolved { get; init; } = [];
        public List<Guid> Seats { get; init; } = [];
        public Guid? FailEpisode { get; init; }
        public bool Blocked { get; init; }
        public CheckCompactionTranscriptStamp Stamp { get; init; } = new(0, -1, 0);
        public List<string> Calls { get; } = [];

        private Task<T> Call<T>(string name, T value)
        {
            Calls.Add(name);
            return Task.FromResult(value);
        }

        public ITaskSupervisionNoticeWriterStore Notices => throw new NotSupportedException();
        public ILandCompletionFactsStore LandFacts => throw new NotSupportedException();
        public IStandingSessionOwnershipStore Ownership => throw new NotSupportedException();

        public Task<List<Guid>> ListSeatIdsAsync(CancellationToken ct) => Call("seats", Seats.ToList());
        public Task<List<Guid>> ListUnresolvedEpisodeIdsAsync(CancellationToken ct) => Call("unresolved", Unresolved.ToList());

        public Task<CheckCompactionRecovery?> FindEpisodeTrackedAsync(Guid id, CancellationToken ct)
        {
            Calls.Add("episode:" + id);
            if (id == FailEpisode)
                throw new InvalidOperationException("boom");
            return Task.FromResult<CheckCompactionRecovery?>(null);
        }

        public Task<CheckCompactionRecovery?> FindEpisodeTrackedAsync(Guid seatId, Guid sessionId, DateTime acceptedStartedAt,
            string boundaryIdentity, CancellationToken ct) => throw new NotSupportedException();
        public Task ReloadEpisodeAsync(CheckCompactionRecovery episode, CancellationToken ct) => throw new NotSupportedException();
        public void AddEpisode(CheckCompactionRecovery episode) => throw new NotSupportedException();
        public Task<bool> BlocksAutomaticRestartAsync(Guid agentId, CancellationToken ct) => Call("blocks:" + agentId, Blocked);
        public Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentSupervisionState?> FindSupervisionStateTrackedAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();
        public void AddSupervisionState(AgentSupervisionState state) => throw new NotSupportedException();
        public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentSession?> FindSessionTrackedAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<StandingSpecialistRouting?> FindRoutingAsync(Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<CheckCompactionOpenTaskRow>> ListOpenSeatTasksAsync(Guid seatId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<CheckCompactionPendingRow>> ListPendingQueueFactsAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasCheckTaskAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ListCheckTaskIdsAsync(Guid sessionId, CancellationToken ct) => Call("check-ids", new List<Guid>());
        public Task<bool> HasModelHoldAsync(AgentKind kind, string alias, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasProviderHoldAsync(AgentKind kind, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasTerminalCapacityHoldAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasUnresolvedNeedsHumanAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<string>> ListHumanSentBodiesAsync(Guid sessionId, CancellationToken ct) => Call("human-bodies", new List<string>());
        public Task<CheckCompactionTranscriptStamp> ReadTranscriptStampAsync(Guid sessionId, CancellationToken ct) => Call("stamp", Stamp);
        public Task<List<CheckCompactionSlimRow>> ListSlimTranscriptAsync(Guid sessionId, CancellationToken ct) => Call("slim", new List<CheckCompactionSlimRow>());
        public Task<List<CheckCompactionTextRow>> ListCompactBoundaryTextsAsync(Guid sessionId, CancellationToken ct) => Call("boundaries", new List<CheckCompactionTextRow>());
        public Task<List<CheckCompactionTextRow>> ListInterruptPromptTextsAsync(Guid sessionId, string interruptPrefix, CancellationToken ct) =>
            Call("interrupts:" + interruptPrefix, new List<CheckCompactionTextRow>());
        public Task<List<CheckCompactionTextRow>> ListUserPromptTextsAsync(Guid sessionId, long? afterSequence, CancellationToken ct) =>
            Call("prompts:" + afterSequence, new List<CheckCompactionTextRow>());
        public Task<AgentTask?> FindLatestUsefulCheckAsync(Guid sessionId, DateTime since, CancellationToken ct) => throw new NotSupportedException();
        public Task<TranscriptEntry?> FindLatestPromptWithMarkerAsync(Guid sessionId, string marker, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasTurnEndAfterAsync(Guid sessionId, long sequence, CancellationToken ct) => throw new NotSupportedException();
        public Task<CheckCompactionCorrelatedRequest?> FindWinningCheckRequestAsync(Guid checkTaskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionQueuedMessage?> FindCallerNoteAsync(Guid? messageId, Guid parentSessionId, Guid subjectTaskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TranscriptEntry>> ListUserPromptsAfterAsync(Guid sessionId, long floor, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AgentTask>> ListSeatOccupantsTrackedAsync(Guid seatId, Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<SessionQueuedMessage>> ListMessagesContainingTrackedAsync(Guid sessionId, string token, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ListRetiredBriefTaskIdsAsync(Guid seatId, Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<SessionQueuedMessage>> ListPendingMessagesContainingTrackedAsync(Guid sessionId, string token, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<LegacyCheckNotePublication>> ListLegacyPublicationsAsync(Guid seatId, Guid interpreterSessionId, Guid interpretationTaskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionQueuedMessage?> FindLatestQueuedForNotificationAsync(Guid notificationId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTaskLandNotification?> FindLandNotificationTrackedAsync(Guid notificationId, CancellationToken ct) => throw new NotSupportedException();
        public void AddTaskEvent(AgentTaskEvent taskEvent) => throw new NotSupportedException();
        public void AddLandNotification(AgentTaskLandNotification notification) => throw new NotSupportedException();
        public void AddIncident(AgentIncident incident) => throw new NotSupportedException();
    }

    private sealed class RecordingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public int Discards { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null,
            bool joinExisting = true) => throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();
        public void Discard() => Discards++;
    }
}
