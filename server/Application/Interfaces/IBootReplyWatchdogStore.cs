using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A boot prompt row's time and kind, as the generic diagnostic reads it (the anonymous projection's member names).</summary>
public sealed record BootReplyPromptRow
{
    public DateTime? At { get; init; }
    public string Kind { get; init; } = "";
}

/// <summary>
/// The standing boot writer's boot-prompt read over the writer's own context: the boot turn on the locked row, as
/// <c>BootReplyWatch.LoadBootTurnAsync</c> reads it through <paramref name="store"/>.
/// </summary>
internal delegate Task<(long PromptSequence, DateTime PromptAt)?> BootPromptReader(
    IBootReplyStore store, AgentSession session, DateTime launchClock, CancellationToken ct);

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>BootReplyWatchdogService</c> reads and writes in one sweep scope (CARD-0312, CARD-1156).
/// The live sessions are tracked (the generic diagnostic disarms its session and the caller saves it through the scope's unit of
/// work); every other read is untracked. Each read takes the session and the values under the names the sweep captured
/// (<c>session</c>, <c>sequence</c>, <c>prefix</c>, <c>key</c>), so the SQL and its parameter names are unchanged.
/// </summary>
internal interface IBootReplyWatchdogStore
{
    /// <summary>The boot-reply predicate's reads and the watch columns, over the scope's context.</summary>
    IBootReplyStore Replies { get; }

    /// <summary>The owning-agent lookup, over the scope's context.</summary>
    ISessionOwnerLookupStore Owners { get; }

    /// <summary>The context fullness reads, over the scope's context.</summary>
    ISessionContextUsageStore ContextUsage { get; }

    /// <summary>The Starting, Running and Stopping sessions, tracked.</summary>
    Task<List<AgentSession>> ListLiveAsync(CancellationToken ct);

    /// <summary>The agent rows whose persistent pointer names the session.</summary>
    Task<IReadOnlyList<StandingBootOwner>> ReadOwnersAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The strongest open task owning the session.</summary>
    Task<StandingBootTaskOwner> ReadTaskOwnerAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's liveness incident keys that start with <paramref name="prefix"/>.</summary>
    Task<List<string?>> ReadIncidentKeysAsync(AgentSession session, string prefix, CancellationToken ct);

    /// <summary>The session's transcript rows past <paramref name="sequence"/>, oldest first, as sequence and kind.</summary>
    Task<List<BootReplyRow>> ReadRowsAfterAsync(AgentSession session, long sequence, CancellationToken ct);

    /// <summary>Whether the session already has the liveness incident <paramref name="key"/>.</summary>
    Task<bool> IncidentExistsAsync(AgentSession session, string key, CancellationToken ct);

    /// <summary>The session's transcript row at <paramref name="sequence"/>: its time and kind, or null.</summary>
    Task<BootReplyPromptRow?> ReadPromptAsync(AgentSession session, long sequence, CancellationToken ct);

    /// <summary>The kinds of the first eight rows past <paramref name="sequence"/>, each as <c>kind@sequence</c>.</summary>
    Task<List<string>> ReadKindsAfterAsync(AgentSession session, long sequence, CancellationToken ct);

    void AddIncident(AgentIncident incident);

    /// <summary>The standing receipt writer's store over a fresh context on the scope's options (one per write).</summary>
    IStandingBootWarningStore OpenWarningStore(BootPromptReader readBootPrompt);
}
