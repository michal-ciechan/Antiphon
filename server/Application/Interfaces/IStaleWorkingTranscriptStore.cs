using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>StaleWorkingTranscriptRecovery</c>'s discovery and reconciliation,
/// untracked and tagged as before (<c>stale-working.discovery</c>, <c>stale-working.reconcile</c>, and the shared
/// untagged-caller Working read <c>session-state.fallback</c>).
/// </summary>
public interface IStaleWorkingTranscriptStore
{
    /// <summary>
    /// One page, in id order after <paramref name="after"/>, of Running sessions with an accepted start on the local
    /// runner (no runner, a blank runner id or the local id; no runner store, no runner cwd).
    /// </summary>
    Task<List<StaleWorkingOwnerRow>> ListLocalRunningPageAsync(Guid? after, int pageSize, CancellationToken ct);

    /// <summary>The rows of <paramref name="sessionIds"/>, at most <paramref name="pageSize"/>, in no stated order.</summary>
    Task<List<StaleWorkingOwnerRow>> ListOwnersAsync(Guid[] sessionIds, int pageSize, CancellationToken ct);

    /// <summary>The shared transcript Working read for <paramref name="sessionIds"/> (empty when none are asked).</summary>
    Task<IReadOnlyDictionary<Guid, bool>> ReadWorkingAsync(Guid[] sessionIds, CancellationToken ct);
}

public sealed record StaleWorkingOwnerRow(
    Guid Id, DateTime StartedAt, SessionStatus Status, string? RunnerId, Guid? RunnerStoreId, string? RunnerCwd);
