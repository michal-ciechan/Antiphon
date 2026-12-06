using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the bulk reads behind <c>StandingBootAttentionProjection</c>, all untracked. The boot
/// predicate's per-candidate reads stay on <see cref="IBootReplyStore"/>. "Live" is Starting, Running or Stopping
/// (<c>StandingBootWatchObservation.LiveStatuses</c>); an open task is Queued, Dispatched, Working or Blocked.
/// </summary>
public interface IStandingBootAttentionStore
{
    /// <summary>Every agent sharing a persistent pointer with an AlwaysOn agent (one read).</summary>
    Task<List<StandingBootPointerRow>> ListStandingPointersAsync(CancellationToken ct);

    /// <summary>The live sessions among <paramref name="sessionIds"/>.</summary>
    Task<List<AgentSession>> ListLiveSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    /// <summary>The distinct sessions among <paramref name="sessionIds"/> an open task owns.</summary>
    Task<List<Guid>> ListOpenTaskSessionIdsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    /// <summary>
    /// The LivenessProbeFailed receipts on <paramref name="sessionIds"/> whose reason starts with
    /// <see cref="StandingBootReceiptKey.Prefix"/>.
    /// </summary>
    Task<List<StandingBootReceiptRow>> ListReceiptsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    /// <summary>The live sessions holding a LivenessProbeFailed receipt whose reason starts with <see cref="StandingBootReceiptKey.Prefix"/>.</summary>
    Task<List<AgentSession>> ListLiveSessionsWithReceiptsAsync(CancellationToken ct);
}

/// <summary>
/// The versioned standing boot receipt prefix (<c>StandingBootWatchPolicy.KeyPrefix</c>). A constant, so the receipt
/// reads keep it as a literal in their SQL, as the projection's own queries did.
/// </summary>
public static class StandingBootReceiptKey
{
    public const string Prefix = "standingBoot:v1;";
}

public sealed record StandingBootPointerRow(Guid Id, string Name, bool AlwaysOn, string? PersistentSessionId);

public sealed record StandingBootReceiptRow(Guid Id, Guid SessionId, string FailureReason);
