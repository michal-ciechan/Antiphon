using System.Diagnostics.CodeAnalysis;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// The Herdr session-backend boundary (owner decision 2026-12-01): the only way non-Herdr server
/// code reaches Herdr behaviour, so the integration can move into its own project. It covers
/// kind/backend pairing, the supervision hold, failure evidence, launch options, placement, the
/// reconciliation pending-alert clock and the status overlay; later slices extend it (attach,
/// disposal, delivery ceilings, labels).
/// <c>HerdrBoundaryGuardTests</c> rejects new direct references. Owner: docs/herdr-sessions.md.
/// </summary>
public interface IHerdrLane
{
    /// <summary>Conflict code a Start refusal carries while the Herdr supervision hold is set.</summary>
    const string HeldCode = "herdr_supervision_held";

    // Kind/backend pairing (CARD-0160 / CARD-0187).

    /// <summary>True when Herdr can host an agent of <paramref name="kind"/>.</summary>
    bool SupportsKind(AgentKind kind);

    /// <summary>The herdr agent-kind string for <paramref name="kind"/>; false for a refused kind.</summary>
    bool TryMapKind(AgentKind kind, [NotNullWhen(true)] out string? herdrKind);

    /// <summary>
    /// Refuses a Herdr backend for a kind Herdr does not host (409 <c>herdr_refused</c>); any
    /// other backend passes. Refusal, never a silent remap.
    /// </summary>
    void ValidateSessionBackendPairing(SessionBackend backend, AgentKind kind);

    // Supervision hold (CARD-0388): may this agent start?

    /// <summary>
    /// Consumes the agent's latest persisted attempt evidence under its row lock and returns the
    /// supervision state. <paramref name="reset"/> is the explicit operator retry.
    /// </summary>
    Task<AgentSupervisionState> ObserveSupervisionAsync(
        Guid agentId, bool reset, bool observeRunning, CancellationToken cancellationToken);

    /// <summary>The operator-facing refusal text for a held agent.</summary>
    string HeldMessage(string agentName, AgentSupervisionState state);

    /// <summary>The hold headline shown by Attention and the agent badge.</summary>
    string HeldHeadline(string agentName, AgentSupervisionState state, int failureLimit);

    // Failure evidence.

    /// <summary>Records typed hold evidence for a runner-reported exit reason.</summary>
    void RecordExitEvidence(AgentSession session, AgentExitReason exitReason);

    /// <summary>Records typed hold evidence for a launch that threw.</summary>
    void RecordLaunchFailureEvidence(AgentSession session, Exception failure);

    /// <summary>
    /// True when a resume launch failed because Herdr found no native conversation to resume
    /// (Grok or Claude); the caller turns it into a resume-target-missing outcome.
    /// </summary>
    bool IsNativeSessionMissing(Exception failure);

    // Launch options (CARD-0160 / CARD-0224 / CARD-0384).

    /// <summary>
    /// Workspace key, label, cwd, pane title and standing tab overrides for a Herdr launch, from
    /// the session's project scope and the agent's name.
    /// </summary>
    Task<HerdrLaunchOptions> ResolveLaunchOptionsAsync(
        AgentSession session, Agent? agent, CancellationToken cancellationToken);

    /// <summary>
    /// The options a queued Herdr launch sends to the runner: <see cref="ResolveLaunchOptionsAsync"/>
    /// plus the herdr agent kind, the agent slug, and the queued pane reuse and tab label.
    /// </summary>
    Task<HerdrLaunchOptions> ResolveRunnerLaunchOptionsAsync(
        AgentSession session, Agent? agent, HerdrLaunchOptions? queued, CancellationToken cancellationToken);

    /// <summary>
    /// CARD-0224 D3: a Fresh launch on a new row keeps targeting the previous session's pane.
    /// </summary>
    HerdrLaunchOptions ReusePaneOf(HerdrLaunchOptions? options, Guid previousSessionId);

    // Placement (CARD-0384).

    /// <summary>
    /// Loads the agent under the row lock that serializes manual placement edits with automatic
    /// label following. The caller owns the transaction; null when the agent does not exist.
    /// </summary>
    Task<Agent?> LoadForPlacementEditAsync(Guid agentId, CancellationToken cancellationToken);

    /// <summary>
    /// Refuses a named-tab launch the runner cannot place (409 <c>herdr_refused</c> when the runner
    /// does not advertise named-tab placement), then runs the runner's read-only placement check.
    /// No-op without a tab label.
    /// </summary>
    Task PreflightNamedPlacementAsync(
        ISessionRunnerClient runner, HerdrLaunchOptions? options, Guid sessionId, CancellationToken cancellationToken);

    // Reconciliation (CARD-0186 S3): the HerdrUnreachable pending-alert clock.

    /// <summary>Forgets every session no longer reporting Herdr Pending.</summary>
    void RetainPendingAlerts(IReadOnlySet<Guid> stillPending);

    /// <summary>
    /// True once the session has been pending longer than <paramref name="alertAfter"/> and has
    /// not been raised inside <paramref name="dedupWindow"/>. The clock survives across sweeps.
    /// </summary>
    bool TryRaisePendingAlert(Guid sessionId, DateTime nowUtc, TimeSpan alertAfter, TimeSpan dedupWindow);

    // Status overlay (CARD-0162).

    /// <summary>
    /// One corroboration pass over Running Herdr sessions. Detection only; returns how many new
    /// HerdrStatusDisagreement incidents it raised.
    /// </summary>
    Task<int> CorroborateStatusAsync(CancellationToken cancellationToken);
}
