using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public sealed record RetentionInboundCandidate(Guid Id, Guid? QueueMessageId, long AcceptanceSequence);

public interface IDataRetentionStore
{
    Task<List<RetentionInboundCandidate>> ReadInboundPageAsync(long cursor, int pageSize, CancellationToken ct);
    Task<SessionQueuedMessage?> FindQueueOwnerAsync(Guid ownerId, CancellationToken ct);
    Task<List<TranscriptEntry>> ReadPromptPageAsync(Guid sessionId, long sequence, int pageSize, CancellationToken ct);
    Task<int> ClearInboundEnvelopeAsync(Guid id, Guid ownerId, CancellationToken ct);
    Task<List<Guid>> ReadSessionCandidatesAsync(DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct);
    Task<int> DeleteEligibleSessionAsync(Guid sessionId, DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct);
    Task<List<Guid>> ReadTranscriptCandidatesAsync(DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct);
    Task<int> DeleteEligibleTranscriptAsync(Guid sessionId, DateTime cutoff, CancellationToken ct);
    Task<(List<Guid> SessionIds, List<Guid> AlternatePointerIds)> ReadQueueSessionCandidatesAsync(
        DateTime cutoff, CancellationToken ct);
    Task<int> DeleteEligibleQueueRowsAsync(Guid sessionId, DateTime cutoff, List<Guid> alternatePointerIds,
        CancellationToken ct);
    Task<int> DeleteResolvedModalEpisodesAsync(DateTime cutoff, CancellationToken ct);
    IDisposable UseCommandTimeout(TimeSpan timeout);
    Task<List<Guid>> ReadTaskRootsAsync(DateTime cutoff, Guid? cursor, int batchSize, CancellationToken ct);
    Task<(int Trees, int Rows)> DeleteTaskTreesAsync(List<Guid> batch, DateTime cutoff, HashSet<Guid> outboundTaskIds, CancellationToken ct);
    Task<int> RetainConfirmedPublicationIdentitiesAsync(CancellationToken ct);
    Task<int> DeleteTerminalCompactionRecoveriesAsync(DateTime cutoff, CheckCompactionRecoveryState[] unresolved, CancellationToken ct);
    Task<int> DeleteUsageSamplesAsync(DateTime cutoff, int size, CancellationToken ct);
    Task<int> DeleteQuotaObservationsAsync(DateTime cutoff, int size, CancellationToken ct);
    Task<int> DeleteResidueCandidatesAsync(DateTime cutoff, int size, CancellationToken ct);
    Task<List<string>> ReadPersistentSessionIdsAsync(CancellationToken ct);
    Task<List<Guid>> ReadOutboundSourceTaskIdsAsync(CancellationToken ct);
    IAsyncEnumerable<ChannelOutboundDelivery> StreamProtectedDeliveries();
}
