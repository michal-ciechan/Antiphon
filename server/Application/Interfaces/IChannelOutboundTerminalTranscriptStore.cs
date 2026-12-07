using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>ChannelOutboundTerminalTranscript</c>'s terminal proof, on the
/// caller's context (the channel reply dispatcher's scope).
/// </summary>
public interface IChannelOutboundTerminalTranscriptStore
{
    /// <summary>The session, untracked, or null (a single-row read).</summary>
    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The session's stored transcript rows whose uuid is one of <paramref name="uuids"/> or whose sequence is one of
    /// <paramref name="sequences"/>, untracked, unordered.
    /// </summary>
    Task<List<TranscriptEntry>> ListStoredEntriesAsync(Guid sessionId, string[] uuids, long[] sequences, CancellationToken ct);

    /// <summary>Whether the session is still Stopped or Failed with <paramref name="startedAt"/> as its generation.</summary>
    Task<bool> IsStillTerminalAsync(Guid sessionId, DateTime startedAt, CancellationToken ct);
}
