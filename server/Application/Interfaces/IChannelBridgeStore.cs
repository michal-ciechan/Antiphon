using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads, writes, locks and raw SQL behind <c>ChannelBridgeService</c> (both partial
/// files), on the context of the scope each bridge step opens. Reads are untracked unless named tracked; "pending" inbound
/// rows are the deliverable ones (an agent, an envelope, no queue owner). The wake claim, the inbound row lock, the
/// withheld-incident scan SQL, its lock and statement timeouts and the failure-incident insert stay raw SQL here.
/// <see cref="Work"/> is the unit of work over the same context.
/// </summary>
public interface IChannelBridgeStore
{
    /// <summary>The page size of the wake worker's head, member and owned-session reads; a SQL literal.</summary>
    const int WakePageSize = 64;

    IUnitOfWork Work { get; }

    // ---- inbound journal ---------------------------------------------------------------------------------------

    /// <summary>The journal row for the provider's native message id in the conversation, or null.</summary>
    Task<ChannelInbound?> FindInboundByNativeIdAsync(string provider, string conversationId, string nativeMessageId,
        CancellationToken ct);

    /// <summary>The journal row, or null (a single-row read).</summary>
    Task<ChannelInbound?> FindInboundAsync(Guid inboundId, CancellationToken ct);

    /// <summary>Tracks a new journal row; <see cref="Work"/> saves it.</summary>
    void AddInbound(ChannelInbound inbound);

    /// <summary>
    /// The pending agents' heads (each agent's lowest pending acceptance sequence), above <paramref name="afterHead"/> when
    /// set (no filter when null), in head order, at most <see cref="WakePageSize"/>.
    /// </summary>
    Task<List<ChannelInboundHeadRow>> ListPendingHeadsAsync(long? afterHead, CancellationToken ct);

    /// <summary>
    /// The agent's pending rows above <paramref name="afterSequence"/> when set (no filter when null), in acceptance order,
    /// at most <see cref="WakePageSize"/>.
    /// </summary>
    Task<List<ChannelInboundMemberRow>> ListPendingMembersAsync(Guid agentId, long? afterSequence, CancellationToken ct);

    /// <summary>
    /// The distinct sessions among the oldest <see cref="WakePageSize"/> Pending queue rows that came from a channel inbound
    /// on a Running session.
    /// </summary>
    Task<List<Guid>> ListOwnedRunningSessionIdsAsync(CancellationToken ct);

    /// <summary>The oldest (by acceptance) pending row accepted at or before <paramref name="cutoff"/>, or null.</summary>
    Task<ChannelInbound?> FindOldestStalledInboundAsync(DateTime cutoff, CancellationToken ct);

    /// <summary>The agent's pending rows with a channel among <paramref name="inboundIds"/>, in acceptance order.</summary>
    Task<List<ChannelInbound>> ListDeliverableAsync(Guid agentId, IReadOnlyList<Guid> inboundIds, CancellationToken ct);

    /// <summary>The agent's oldest <see cref="WakePageSize"/> pending rows with a channel, in acceptance order.</summary>
    Task<List<ChannelInbound>> ListOldestDeliverableAsync(Guid agentId, CancellationToken ct);

    /// <summary>
    /// <c>SELECT * FROM "ChannelInbounds" WHERE "Id" = … FOR UPDATE</c> in the caller's transaction: the row, tracked
    /// (throws when missing).
    /// </summary>
    Task<ChannelInbound> LockInboundAsync(Guid inboundId, CancellationToken ct);

    /// <summary>The journal row id for the native message id (throws unless exactly one). Reads with no cancellation.</summary>
    Task<Guid> GetInboundIdByNativeIdAsync(string provider, string conversationId, string nativeMessageId);

    /// <summary>The row's queue owner (throws when missing). Reads with no cancellation.</summary>
    Task<Guid?> GetQueueMessageIdAsync(Guid inboundId);

    // ---- wake claim --------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>pg_try_advisory_lock</c> on the agent's key, held on an opened connection until the returned claim is disposed
    /// (<c>pg_advisory_unlock</c>, then the connection closes); null when another instance holds it.
    /// </summary>
    Task<IAsyncDisposable?> TryClaimAgentWakeAsync(Guid agentId, CancellationToken ct);

    // ---- catalog, agents, supervision, sessions and incidents --------------------------------------------------

    /// <summary>The channel (throws unless exactly one).</summary>
    Task<ChatChannel> GetChannelAsync(Guid? channelId, CancellationToken ct);

    /// <summary>The agent, or null.</summary>
    Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct);

    /// <summary>The agent's working directory, or null. Reads with no cancellation.</summary>
    Task<string?> FindAgentWorkingDirectoryAsync(Guid agentId);

    /// <summary>The agent's supervision row, or null (a single-row read).</summary>
    Task<AgentSupervisionState?> FindSupervisionAsync(Guid agentId, CancellationToken ct);

    /// <summary>The agent's Herdr failure hold time, or null (no row or no hold).</summary>
    Task<DateTime?> FindHerdrFailureHeldAtAsync(Guid agentId, CancellationToken ct);

    /// <summary>The session's status, or null when the session is missing.</summary>
    Task<SessionStatus?> FindSessionStatusAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Whether the agent has a ChannelReplyLost incident for <paramref name="failureReason"/> created at or after <paramref name="since"/>.</summary>
    Task<bool> HasReplyLostIncidentSinceAsync(Guid agentId, string failureReason, DateTime since, CancellationToken ct);

    /// <summary>Tracks a new incident; <see cref="Work"/> saves it.</summary>
    void AddIncident(AgentIncident incident);

    // ---- withheld-input incidents ------------------------------------------------------------------------------

    /// <summary><c>SET LOCAL lock_timeout = '100ms'; SET LOCAL statement_timeout = '2s'</c> in the caller's transaction.</summary>
    Task SetWithheldScanTimeoutsAsync(CancellationToken ct);

    /// <summary>
    /// The withheld-incident scan's queue page (<c>FOR UPDATE OF q SKIP LOCKED</c>), after the (FirstWithheldAt, Id)
    /// cursor when <paramref name="after"/> is set.
    /// </summary>
    Task<List<ChannelWithheldQueueHeadRow>> ListWithheldQueuePageAsync(DateTime agedAt, int pageSize, DateTime? after,
        Guid afterId, CancellationToken ct);

    /// <summary>The eligible inbound rows of the page's queue rows (<c>FOR UPDATE OF q, i SKIP LOCKED</c>).</summary>
    Task<List<ChannelWithheldCandidateRow>> ListWithheldCandidatesAsync(DateTime agedAt, int pageSize, Guid[] queueIds,
        CancellationToken ct);

    /// <summary>The shared Working read for the sessions, tagged with <paramref name="caller"/>.</summary>
    Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(Guid[] sessionIds, string caller, CancellationToken ct);

    /// <summary>Stamps InputWithheldIncidentAt on the rows (a set-based update).</summary>
    Task StampInputWithheldIncidentAsync(Guid[] inboundIds, DateTime now, CancellationToken ct);

    /// <summary>
    /// Inserts the ChannelWithheldScanFailed incident with this id, <c>ON CONFLICT ("Id") DO NOTHING</c>, so an uncertain
    /// commit cannot duplicate it.
    /// </summary>
    Task InsertWithheldScanFailureIncidentAsync(Guid id, int kind, int severity, string message, DateTime now,
        CancellationToken ct);
}

public sealed record ChannelInboundHeadRow(Guid AgentId, long Head);

public sealed record ChannelInboundMemberRow(Guid Id, long AcceptanceSequence);

public sealed record ChannelWithheldQueueHeadRow(Guid Id, DateTime FirstWithheldAt);

public sealed record ChannelWithheldCandidateRow(Guid InboundId, Guid AgentId, Guid SessionId, string Provider,
    string ConversationId, string NativeMessageId, string? LastWithholdReason);
