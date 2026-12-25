using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the modal-episode, maintenance-row, session and incident persistence behind
/// <c>RemoteControlRecoveryService</c>. Rows a method returns tracked are saved through the scope's
/// <see cref="IUnitOfWork"/>; the two insert-or-race methods save their own row, as the service's catch did.
/// </summary>
public interface IRemoteControlRecoveryStore
{
    /// <summary>Whether an unresolved episode exists for the session generation (untracked).</summary>
    Task<bool> HasOpenEpisodeAsync(Guid sessionId, DateTime normalizedGeneration, CancellationToken ct);

    /// <summary>Every unresolved episode of the session generation, tracked.</summary>
    Task<List<RemoteControlModalEpisode>> ListOpenEpisodesAsync(Guid sessionId, DateTime normalizedGeneration, CancellationToken ct);

    /// <summary>The first unresolved episode of the session generation, tracked; null when none.</summary>
    Task<RemoteControlModalEpisode?> FindOpenEpisodeAsync(Guid sessionId, DateTime normalizedGeneration, CancellationToken ct);

    /// <summary>The episode, tracked; null when it is gone.</summary>
    Task<RemoteControlModalEpisode?> FindEpisodeAsync(Guid episodeId, CancellationToken ct);

    /// <summary>
    /// Adds and saves a new episode. False when the save failed (the open-episode unique index raced); the row stays
    /// in the tracker, as before.
    /// </summary>
    Task<bool> TryAddEpisodeAsync(RemoteControlModalEpisode episode, CancellationToken ct);

    /// <summary>Unclassified Pending or Sent queue rows with no delivery verdict, tracked.</summary>
    Task<List<SessionQueuedMessage>> ListUnclassifiedOpenMessagesAsync(CancellationToken ct);

    /// <summary>Whether the session generation already has an ArmUnconfirmed maintenance row.</summary>
    Task<bool> HasUnconfirmedArmAsync(Guid sessionId, DateTime normalizedGeneration, CancellationToken ct);

    /// <summary>The session's lowest-sequence active maintenance slot, tracked; null when none.</summary>
    Task<SessionQueuedMessage?> FindActiveSlotAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The id of an active maintenance slot (untracked); <see cref="Guid.Empty"/> when none.</summary>
    Task<Guid> FindActiveSlotIdAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's highest queue sequence; null when it has none.</summary>
    Task<long?> ReadMaxQueueSequenceAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// Adds and saves a reservation row. False when the save failed (the active-slot unique index raced); the row
    /// stays in the tracker, as before.
    /// </summary>
    Task<bool> TryAddReservationAsync(SessionQueuedMessage row, CancellationToken ct);

    /// <summary>The queue row, tracked; null when it is gone.</summary>
    Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid messageId, CancellationToken ct);

    /// <summary>The session row, untracked; null when it is gone.</summary>
    Task<AgentSession?> ReadSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The transcript working read, tagged with <paramref name="caller"/> as the static working read is.</summary>
    Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct);

    /// <summary>The agent whose persistent session this is (untracked); null when none.</summary>
    Task<Guid?> FindPersistentAgentIdAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Whether the agent whose persistent session this is has a chat channel.</summary>
    Task<bool> IsChannelBoundAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Stages an incident for the unit of work's next save.</summary>
    void AddIncident(AgentIncident incident);
}
