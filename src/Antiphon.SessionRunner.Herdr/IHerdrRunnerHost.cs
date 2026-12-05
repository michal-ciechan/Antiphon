using System.Collections.Concurrent;
using System.Threading.Channels;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Herdr extraction slice 8: what the runner's Herdr backend needs from the session runtime, declared
/// here so this assembly never references the runner. <c>SessionRunnerRuntime</c> is the only
/// implementation; every member forwards to the runtime member the backend called before the split,
/// so the order, locks and effects are unchanged. DI resolves it to the runtime singleton
/// (<see cref="HerdrRunnerComposition.AddHerdrRunner{THost}"/>).
/// </summary>
internal interface IHerdrRunnerHost
{
    /// <summary>The runtime's Herdr backend.</summary>
    IHerdrRunnerBackend Herdr { get; }

    /// <summary>Raised when the set of live Herdr panes may have changed.</summary>
    event Action? PaneSetChanged;

    /// <summary>Raises <see cref="PaneSetChanged"/>.</summary>
    void NotifyPaneSetChanged();

    /// <summary>CARD-0162: live Herdr sessions with a known pane id.</summary>
    IReadOnlyList<LiveHerdrPane> LiveHerdrPanes();

    /// <summary>The runtime's event stream.</summary>
    ChannelReader<RunnerServerSentEvent> Subscribe(CancellationToken ct);

    /// <summary>The session's current DTO; throws when it is unknown.</summary>
    RunnerSessionDto Get(Guid sessionId);

    /// <summary>The session's transcript; throws when it is unknown.</summary>
    RunnerTranscriptDto GetTranscript(Guid sessionId);

    /// <summary>CARD-0384: POST /herdr/placement/check.</summary>
    Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct);

    /// <summary>CARD-0213: GET /herdr/panes/{paneId}.</summary>
    Task<HerdrPaneInspectDto> InspectHerdrPaneAsync(string paneId, CancellationToken ct);

    /// <summary>CARD-0213: POST /sessions/attach (workspace admission and the launch gate are the runtime's).</summary>
    Task<RunnerSessionDto> AttachHerdrAsync(HerdrAttachRequest request, CancellationToken ct);
}

/// <summary>
/// The session registry and creation bookkeeping the backend's launch, attach, adoption and retry
/// branches use, typed by the runtime's own session class so the registry stays the runtime's
/// <see cref="ConcurrentDictionary{TKey,TValue}"/> with its atomic TryAdd/TryUpdate/TryRemove.
/// </summary>
internal interface IHerdrRunnerHost<TSession> : IHerdrRunnerHost
    where TSession : class, IHerdrRunnerSession
{
    /// <summary>The runtime's session registry.</summary>
    ConcurrentDictionary<Guid, TSession> SessionTable { get; }

    /// <summary>Startup milestones.</summary>
    RunnerStartupDiagnostics Startup { get; }

    bool RetainsUnconfirmedOrphanStops { get; }

    /// <summary>The workspace use gate, when installed.</summary>
    IRunnerWorkspaceOwnership? WorkspaceUseGate { get; }

    /// <summary>Controlled pause for the pending-adoption publication race regression.</summary>
    Func<Task>? BeforePendingHerdrPublicationAsync { get; }

    /// <summary>A new session wired to the runtime's settings, events, claims, liveness probe and stop intents.</summary>
    TSession NewRunnerSession(Guid sessionId);

    /// <summary>CARD-0186: a session registered Pending from the sidecar in <paramref name="state"/> (slice 16: <see cref="HerdrSessionState.Pending"/>).</summary>
    TSession NewPendingHerdrSession(IHerdrRunnerSessionState state, string pendingReason);

    /// <summary>CARD-0186: a session registered Exited from the sidecar in <paramref name="state"/> (slice 16: <see cref="HerdrSessionState.Retired"/>).</summary>
    TSession NewAdoptedHerdrExitedSession(IHerdrRunnerSessionState state, string reason);

    /// <summary>CARD-1153: the creation marker, under the caller's launch gate.</summary>
    void RecordCreationAttemptUnderGate(Guid sessionId, DateTime? acceptedStartedAt);

    /// <summary>CARD-1153: the creation effect for <paramref name="path"/>.</summary>
    Task CreationEffectAsync(Guid sessionId, string path);

    /// <summary>CARD-1153: the creation marker for an adopted session.</summary>
    void RecordAdoptedAttempt(Guid sessionId, DateTime? acceptedStartedAt);

    /// <summary>The runtime's best-effort owned-process stop (stop intents and logger are the runtime's).</summary>
    bool KillPidBestEffort(int pid, Guid sessionId, DateTime generation, ProcessStopTarget target,
        DateTime? expectedStart, LinuxProcessIdentity? linuxIdentity);

    /// <summary>The runtime's best-effort file delete.</summary>
    void DeleteFileBestEffort(string path);
}

/// <summary>CARD-0162: a live Herdr session with a known pane id (pump subscription and verification).</summary>
internal readonly record struct LiveHerdrPane(Guid SessionId, string PaneId, IHerdrRunnerSession Session);
