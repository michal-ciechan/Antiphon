using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>One agent row as the instructions population reads it.</summary>
public sealed record OrchestratorInstructionsAgentRow(
    Guid Id,
    bool IsPoolDelegate,
    AgentTaskRole? StandingSpecialistRole,
    string? PersistentSessionId,
    PolicyRefreshMode? PolicyRefreshMode);

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>OrchestratorInstructionsService</c>: the fleet row, the
/// recipient population, the pending notices and the incidents. Tracked rows are saved through the scope's
/// <see cref="IUnitOfWork"/>.
/// </summary>
public interface IOrchestratorInstructionsStore
{
    /// <summary>The note header of an instructions notice (constants, so the filters stay SQL literals).</summary>
    const string NoteHeader = "[orchestrator-instructions]";

    /// <summary><c>InstructionBundles.Orchestrator</c>, which Core and Persistence cannot see; a unit case pins it.</summary>
    const string OrchestratorBundleKey = "orchestrator";

    /// <summary>The fleet row, untracked, or null.</summary>
    Task<OrchestratorInstructionsState?> ReadStateAsync(CancellationToken ct);

    /// <summary>The fleet row, tracked, or null.</summary>
    Task<OrchestratorInstructionsState?> FindStateAsync(CancellationToken ct);

    void AddState(OrchestratorInstructionsState row);

    void AddIncident(AgentIncident incident);

    /// <summary>The ids of the agents that carry the orchestrator bundle (untracked).</summary>
    Task<List<Guid>> ListOrchestratorBundleAgentIdsAsync(CancellationToken ct);

    /// <summary>Every agent's population columns (untracked).</summary>
    Task<List<OrchestratorInstructionsAgentRow>> ListAgentsAsync(CancellationToken ct);

    /// <summary>The Dispatched and Working tasks (untracked).</summary>
    Task<List<OrchestratorInstructionsTask>> ListActiveTasksAsync(CancellationToken ct);

    /// <summary>The named sessions' recipient columns (untracked).</summary>
    Task<List<OrchestratorInstructionsSession>> ListSessionsAsync(Guid[] sessionIds, CancellationToken ct);

    /// <summary>The chosen sessions, tracked, so their stamped version is saved.</summary>
    Task<List<AgentSession>> ListTrackedSessionsAsync(IReadOnlyList<Guid> sessionIds, CancellationToken ct);

    /// <summary>The session's Pending instructions notices, tracked, so they can be canceled.</summary>
    Task<List<SessionQueuedMessage>> ListPendingNoticesAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The first agent whose persistent session id is <paramref name="sessionText"/> (untracked), or null.</summary>
    Task<Guid?> FindAgentIdBySessionTextAsync(string sessionText, CancellationToken ct);
}
