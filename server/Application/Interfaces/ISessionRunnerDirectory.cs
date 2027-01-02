using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

public sealed record SessionRunnerOwner(string RunnerId, Guid RunnerStoreId, string RunnerCwd);

/// <summary>CARD-0710. One catalogue row. <see cref="Platform"/> is windows, linux, or null.</summary>
public sealed record RunnerDescriptor(
    string RunnerId,
    string DisplayName,
    string? Platform,
    DateTimeOffset? PlatformObservedAt,
    bool Available,
    bool DispatchEligible,
    bool Stale,
    int? Capacity,
    RunnerCapabilitiesDto? Capabilities)
{
    /// <summary>Only the current eligible phone-home connection can supply this observation.</summary>
    public WorkspaceSlotPoolSummary? WorkspaceSlotPool { get; init; }
}

/// <summary>Only a current successful observation exposes sessions. A failed or expired list keeps its age.</summary>
public sealed record DesktopSessionObservation(DateTimeOffset? ObservedAt, IReadOnlyList<SessionRunnerSessionDto>? Sessions);

public abstract record RunnerInventory
{
    public sealed record Available(IReadOnlyList<SessionRunnerSessionDto> Sessions) : RunnerInventory;
    public sealed record Unavailable(string Reason) : RunnerInventory;
}

/// <summary>
/// Exact inventory text the phone-home directory emits when the peer is not connected.
/// <see cref="Antiphon.Server.Application.Services.SeatOccupancySampler"/> maps this value to
/// the audit category <c>unavailable: phone-home</c>. Any other wording falls through to <c>error</c>.
/// </summary>
public static class RunnerInventoryReasons
{
    public const string PhoneHomeUnavailable = "phone-home runner unavailable";
}

public abstract record SessionRunnerBinding
{
    public sealed record Missing : SessionRunnerBinding
    {
        public static readonly Missing Instance = new();
    }

    public sealed record Local : SessionRunnerBinding
    {
        public static readonly Local Instance = new();
    }

    public sealed record Remote(SessionRunnerOwner Owner) : SessionRunnerBinding;
}

/// <summary>Local page evidence is not a runner RPC. A client without an observer supplies no evidence.</summary>
public interface IDesktopSessionObservations
{
    DesktopSessionObservation? ObservedSessions => null;
}

public interface ISessionRunnerDirectory : IDesktopSessionObservations
{
    ISessionRunnerClient Local { get; }

    /// <summary>Page reads never call the runner. Commands and admission use the direct methods below.</summary>
    RunnerDescriptor? ObservedDesktop => null;
    Task PollDesktopSessionsAsync(CancellationToken ct) => Task.CompletedTask;
    ISessionRunnerClient Resolve(string? runnerId);

    /// <summary>Observations can skip an unavailable runner. Commands keep the typed refusal from <see cref="Resolve"/>.</summary>
    IRunnerHostPollClient? TryResolveForPolling(string? runnerId) => Resolve(runnerId);

    /// <summary>
    /// Applies a synchronous poll update inside the connection's publication fence.
    /// An epoch-free client has no remote connection to replace.
    /// </summary>
    bool TryApplyHostPollResult(string runnerId, long? epoch, Action apply)
    {
        if (epoch is not null)
            return false;
        apply();
        return true;
    }

    /// <summary>Periodic catalogue reads may wait between failed probes. Explicit reads use <see cref="DescribeAsync"/>.</summary>
    Task<RunnerDescriptor?> DescribeForPollingAsync(string? runnerId, CancellationToken ct) =>
        DescribeAsync(runnerId, ct);

    /// <summary>
    /// CARD-0727 D-7. <see cref="Resolve"/> plus a refusal when the slot is draining or retired.
    /// Existing-session calls stay on <see cref="Resolve"/>. The default body is <see cref="Resolve"/>
    /// so a directory that has not learned the gate keeps today's behaviour.
    /// </summary>
    ISessionRunnerClient ResolveForNewWork(string? runnerId) => Resolve(runnerId);

    /// <summary>CARD-0727 D-6. The mirrored drain row, or null when this directory has none.</summary>
    RunnerState? DrainState(string? runnerId) => null;
    Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct);
    Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct);
    Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct);
    IReadOnlyList<string> KnownRunnerIds { get; }

    /// <summary>
    /// CARD-0710. Store identity of <paramref name="runnerId"/> only. A desktop id and an unknown
    /// id are null. Never the first connected runner.
    /// </summary>
    Guid? GetLiveStoreId(string? runnerId);

    /// <summary>CARD-0710. Current descriptor, or null when this directory does not know the id.</summary>
    Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) =>
        Task.FromResult<RunnerDescriptor?>(null);

    /// <summary>
    /// CARD-0653: seats the connected runner declared, or null when this directory cannot say.
    /// A null answer does not hold; an unavailable runner is a separate gate.
    /// </summary>
    int? DeclaredCapacity(string runnerId) => null;

    /// <summary>CARD-0654. Push a bounded, durable capacity to a live runner.</summary>
    Task<PhoneHomeSetCapacityResponse> SetDeclaredCapacityAsync(
        string runnerId, int capacity, string reason, CancellationToken ct) =>
        throw new NotSupportedException("This runner directory cannot change capacity.");

    /// <summary>
    /// CARD-0679 D-10: sessions a connected remote runner holds live, from the connection's cached
    /// inventory. Never an RPC; empty when no remote runner is connected and recovered.
    /// </summary>
    IReadOnlyCollection<Guid> LiveRemoteSessionIds() => [];

    /// <summary>Overdue transitions reported by current runner heartbeats. No RPC or database reads.</summary>
    IReadOnlyList<(string RunnerId, Guid StoreId, WorkspaceSlotTransition Transition)> LiveWorkspaceSlotTransitions() => [];

    /// <summary>
    /// CARD-0679 (review 87af1bf6): remote sessions whose liveness is unknown, neither confirmed
    /// live nor confirmed gone: the last recovered connection's inventory entries that nothing has
    /// confirmed within the stale bound, and all of them while that connection is recovering,
    /// lease-expired or closed and no newer connection's catch-up List has answered. Only such a
    /// List (from a connected runner) or an exit/kill confirms a session gone. Never an RPC.
    /// Before any connection has answered in this process (<see cref="RemoteInventoryPending"/>),
    /// the sessions the desktop's own record binds to that runner and has not seen end (review
    /// f87b49a7), so a gate that tests membership sees them too.
    /// </summary>
    IReadOnlyCollection<Guid> UnknownRemoteSessionIds() => [];

    /// <summary>
    /// CARD-0679 (review 87af1bf6): true while <paramref name="runnerId"/> is a remote runner no
    /// connection has yet answered for in this process (a desktop restart before the runner is
    /// back): every session bound to it is unknown, since nothing has listed them either way.
    /// </summary>
    bool RemoteInventoryPending(string? runnerId) => false;
}
