using System.Diagnostics.CodeAnalysis;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// The Herdr session-backend boundary (owner decision 2026-12-01): the only way non-Herdr server
/// code reaches Herdr behaviour, so the integration can move into its own project. Slice 3 covers
/// kind/backend pairing, the supervision hold, and failure evidence; later slices extend it
/// (launch options, placement, attach, disposal, delivery, reconciliation, status, labels).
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
}
