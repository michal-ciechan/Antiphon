using System.Collections.Concurrent;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Herdr extraction slice 8: the runtime is the Herdr backend's host. Each member forwards to the runtime
/// member <c>HerdrRunnerBackend</c> and the Herdr hosted services called before the project split, so
/// order, locks and effects are unchanged. The public members (<see cref="PaneSetChanged"/>,
/// <see cref="Subscribe"/>, <see cref="Get"/>, <see cref="GetTranscript(Guid)"/> and the three Herdr
/// routes) implement <see cref="IHerdrRunnerHost"/> directly. The two session factories sit beside the
/// RunnerSession factories they wrap in SessionRunnerRuntime.RunnerSession.cs.
/// </summary>
public sealed partial class SessionRunnerRuntime : IHerdrRunnerHost<SessionRunnerRuntime.RunnerSession>
{
    IHerdrRunnerBackend IHerdrRunnerHost.Herdr => Herdr;

    void IHerdrRunnerHost.NotifyPaneSetChanged() => NotifyPaneSetChanged();

    IReadOnlyList<LiveHerdrPane> IHerdrRunnerHost.LiveHerdrPanes() => LiveHerdrPanes();

    ConcurrentDictionary<Guid, RunnerSession> IHerdrRunnerHost<RunnerSession>.SessionTable => SessionTable;

    RunnerStartupDiagnostics IHerdrRunnerHost<RunnerSession>.Startup => Startup;

    bool IHerdrRunnerHost<RunnerSession>.RetainsUnconfirmedOrphanStops =>
        OperatingSystem.IsLinux() && !BackendPlatformIsWindows;

    IRunnerWorkspaceOwnership? IHerdrRunnerHost<RunnerSession>.WorkspaceUseGate => WorkspaceUseGate;

    Func<Task>? IHerdrRunnerHost<RunnerSession>.BeforePendingHerdrPublicationAsync => BeforePendingHerdrPublicationAsync;

    RunnerSession IHerdrRunnerHost<RunnerSession>.NewRunnerSession(Guid sessionId) => NewRunnerSession(sessionId);

    void IHerdrRunnerHost<RunnerSession>.RecordCreationAttemptUnderGate(Guid sessionId, DateTime? acceptedStartedAt) =>
        RecordCreationAttemptUnderGate(sessionId, acceptedStartedAt);

    Task IHerdrRunnerHost<RunnerSession>.CreationEffectAsync(Guid sessionId, string path) => CreationEffectAsync(sessionId, path);

    void IHerdrRunnerHost<RunnerSession>.RecordAdoptedAttempt(Guid sessionId, DateTime? acceptedStartedAt) =>
        RecordAdoptedAttempt(sessionId, acceptedStartedAt);

    bool IHerdrRunnerHost<RunnerSession>.KillPidBestEffort(int pid, Guid sessionId, DateTime generation, ProcessStopTarget target,
        DateTime? expectedStart, LinuxProcessIdentity? linuxIdentity) =>
        KillPidBestEffort(pid, StopIntents, sessionId, generation, target, expectedStart, linuxIdentity, _logger);

    void IHerdrRunnerHost<RunnerSession>.DeleteFileBestEffort(string path) => TryDeleteFile(path);
}
