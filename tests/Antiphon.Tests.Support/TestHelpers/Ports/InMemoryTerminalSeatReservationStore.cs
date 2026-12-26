using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers.Ports;

// Single-writer reservation tests seed terminal tasks without settlement events or other
// custodians. SQL visibility, park publication, and release confirmation stay on PostgreSQL.
internal sealed class InMemoryTerminalSeatReservationStore(InMemoryDatabase database, ISetBasedWriter writer)
    : ITerminalRunnerSeatReleaseStore
{
    public InMemoryRows<AgentTask> Tasks { get; } = database.Table(new InMemoryRows<AgentTask>(row => row.Id), row => row.Id);
    public InMemoryRows<AgentSession> Sessions { get; } = database.Table(new InMemoryRows<AgentSession>(row => row.Id), row => row.Id);
    public InMemoryRows<SessionQueuedMessage> Messages { get; } = database.Table(new InMemoryRows<SessionQueuedMessage>(row => row.Id), row => row.Id);
    public InMemoryRows<RunnerSeatRelease> Releases { get; } = database.Table(new InMemoryRows<RunnerSeatRelease>(row => row.Id), row => row.Id);

    private RunnerSeatRelease? FindGeneration(string runnerId, Guid storeId, Guid sessionId, DateTime startedAt) =>
        Releases.FirstOrDefault(release => release.RunnerId == runnerId && release.RunnerStoreId == storeId
            && release.SessionId == sessionId && release.AcceptedStartedAt == startedAt);

    public Task<AgentTask?> FindTaskAsync(Guid? id, CancellationToken ct) =>
        Task.FromResult(Tasks.FirstOrDefault(task => task.Id == id));

    public Task<AgentTask> ReadTaskAsync(Guid id, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Sessions.FirstOrDefault(session => session.Id == id));

    public Task<AgentTaskPark> ReadParkAsync(Guid id, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<AgentTaskPark?> FindParkAsync(Guid id, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<int> CountBlockedAsync(CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<AgentTask?> FindLatestTaskAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<RunnerSeatRelease> ReadReleaseAsync(Guid releaseId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<RunnerSeatRelease?> FindReleaseAsync(Guid releaseId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<RunnerSeatRelease> ReadGenerationAsync(string runnerId, Guid storeId, Guid sessionId, DateTime startedAt, CancellationToken ct) =>
        Task.FromResult(FindGeneration(runnerId, storeId, sessionId, startedAt) ?? throw new InvalidOperationException("Release generation is missing."));

    public Task<RunnerSeatRelease?> FindGenerationAsync(string runnerId, Guid storeId, Guid sessionId, DateTime startedAt, CancellationToken ct) =>
        Task.FromResult(FindGeneration(runnerId, storeId, sessionId, startedAt));

    public Task<int> InsertRowlessAsync(Guid id, string runnerId, Guid sessionId, TerminalSeatObservationRequest request, DateTime now, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<int> InsertAttemptAsync(Guid id, string runnerId, Guid sessionId, TerminalSeatObservationRequest observation, AgentTask task, Guid? settlementEventId, DateTime now, CancellationToken ct)
    {
        var inserted = Releases.TryInsert(new RunnerSeatRelease
        {
            Id = id,
            RunnerId = runnerId,
            RunnerStoreId = observation.ExpectedRunnerStoreId,
            SessionId = sessionId,
            AcceptedStartedAt = observation.ExpectedAcceptedStartedAt,
            TaskId = task.Id,
            Attempt = task.Attempt,
            AgentId = task.AgentId,
            SettlementRevision = task.ConcurrencyToken,
            SettledAt = task.CompletedAt,
            SettlementEventId = settlementEventId,
            State = RunnerSeatReleaseState.Observing,
            ReasonCode = "Observing",
            CreatedAt = now,
            UpdatedAt = now,
        }, release => release.RunnerId == runnerId && release.RunnerStoreId == observation.ExpectedRunnerStoreId
            && release.SessionId == sessionId && release.AcceptedStartedAt == observation.ExpectedAcceptedStartedAt);
        return Task.FromResult(inserted ? 1 : 0);
    }

    public Task<bool> HasRowlessOwnerAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<List<Guid>> ListAttentionIdsAsync(DateTime since, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<DateTime?> LatestBlockedAtAsync(Guid taskId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Guid?> SettlementEventAsync(AgentTask task, CancellationToken ct) =>
        Task.FromResult<Guid?>(null);

    public Task<bool> HasPendingDeliveryAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(Messages.Any(message => message.AgentSessionId == sessionId
            && (message.Status == QueuedMessageStatus.Pending
                || ((message.Status == QueuedMessageStatus.Sent || message.DeliveryAttempts > 0)
                    && message.DeliveryVerdict != DeliveryVerdict.Delivered && message.DeliveryVerdict != DeliveryVerdict.LateConfirmed))));

    public Task<AgentTaskPark?> FindCurrentParkAsync(AgentTask task, Guid? blockId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<List<AgentTask>> ReadOtherOwnersAsync(AgentTask task, Guid sessionId, Guid[] agentIds, CancellationToken ct) =>
        Task.FromResult(Tasks.Snapshot().Where(owner => owner.Id != task.Id
            && (owner.AgentSessionId == sessionId
                || (owner.AgentId is Guid agentId && (agentId == task.AgentId || agentIds.Contains(agentId))))).ToList());

    public Task<List<Agent>> ReadAgentsAsync(Guid? agentId, string sessionKey, CancellationToken ct) =>
        Task.FromResult(new List<Agent>());

    public Task<List<Agent>> ReadAgentsAsync(Guid? agentId, Guid? standingAgentId, string sessionKey, CancellationToken ct) =>
        Task.FromResult(new List<Agent>());

    public Task<int> ReserveRowlessAsync(RunnerSeatRelease release, TerminalSeatObservation observed, DateTime now, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<int> MarkSendIntentAsync(RunnerSeatRelease release, DateTime updatedAt, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<int> ReserveRetryAsync(RunnerSeatRelease release, Guid actionId, TerminalSeatObservation fresh, DateTime updatedAt, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<int> ConfirmAsync(RunnerSeatRelease release, TerminalSeatReleaseOutcome outcome, DateTime now, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<int> StopSessionAsync(RunnerSeatRelease release, DateTime now, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<int> MarkParkedAsync(RunnerSeatRelease release, DateTime now, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<int> StopParkedAgentAsync(RunnerSeatRelease release, DateTime now, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<int> MarkPendingAsync(RunnerSeatRelease release, string outcome, DateTime updatedAt, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<int> RecordHoldAsync(RunnerSeatRelease expected, string reason, DateTime now, CancellationToken ct) =>
        writer.UpdateAsync<RunnerSeatRelease>(release => release.Id == expected.Id && release.Revision == expected.Revision,
        [
            ColumnValue<RunnerSeatRelease>.Of(release => release.ReasonCode, reason),
            ColumnValue<RunnerSeatRelease>.Of(release => release.Revision, expected.Revision + 1),
            ColumnValue<RunnerSeatRelease>.Of(release => release.UpdatedAt, now),
            ColumnValue<RunnerSeatRelease>.Of(release => release.LastObservedAt, (DateTime?)now),
            ColumnValue<RunnerSeatRelease>.Of(release => release.FirstStableObservedAt, (DateTime?)null),
            ColumnValue<RunnerSeatRelease>.Of(release => release.ObservationToken, (string?)null),
        ], ct);

    public Task<int> ReserveAttemptAsync(RunnerSeatRelease expected, AgentTask task, Guid actionId, TerminalSeatObservation observed, DateTime now, CancellationToken ct) =>
        writer.UpdateAsync<RunnerSeatRelease>(release => release.Id == expected.Id && release.Revision == expected.Revision
            && Tasks.Any(current => current.Id == expected.TaskId && current.Attempt == expected.Attempt
                && current.ConcurrencyToken == expected.SettlementRevision && current.Status == task.Status
                && current.CompletedAt == expected.SettledAt && current.AgentSessionId == expected.SessionId
                && current.AgentId == task.AgentId && current.ReportEvidence == task.ReportEvidence),
        [
            ColumnValue<RunnerSeatRelease>.Of(release => release.State, RunnerSeatReleaseState.Reserved),
            ColumnValue<RunnerSeatRelease>.Of(release => release.Revision, expected.Revision + 1),
            ColumnValue<RunnerSeatRelease>.Of(release => release.ActionId, (Guid?)actionId),
            ColumnValue<RunnerSeatRelease>.Of(release => release.ReasonCode, $"Reserved:{task.Status}"),
            ColumnValue<RunnerSeatRelease>.Of(release => release.ObservationToken, observed.Token),
            ColumnValue<RunnerSeatRelease>.Of(release => release.BindingIdentity, observed.Transcript.BindingIdentity),
            ColumnValue<RunnerSeatRelease>.Of(release => release.FileRevision, observed.Transcript.FileRevision),
            ColumnValue<RunnerSeatRelease>.Of(release => release.TranscriptRevision, observed.Transcript.TranscriptRevision),
            ColumnValue<RunnerSeatRelease>.Of(release => release.FirstStableObservedAt, (DateTime?)now),
            ColumnValue<RunnerSeatRelease>.Of(release => release.LastObservedAt, (DateTime?)now),
            ColumnValue<RunnerSeatRelease>.Of(release => release.UpdatedAt, now),
        ], ct);

    public Task<int> LinkParkAsync(AgentTaskPark park, RunnerSeatRelease expected, DateTime now, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<bool> AmbiguousOwnershipAsync(AgentTask task, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<bool> RequiresPublicationAsync(RunnerSeatRelease release, bool recoveryOnly, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<RunnerSeatRelease?> FindAttemptReleaseAsync(AgentTask task, CancellationToken ct) =>
        throw new NotSupportedException();
}
