using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the candidate, transcript, dispatch, report and incident reads behind
/// <c>OrchestratorInvestigationSweepService</c>, and the incident it stages. Every read is untracked except
/// <see cref="FindRunIncidentAsync"/>; changes are saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IOrchestratorInvestigationSweepStore
{
    /// <summary>Distinct parent sessions of tasks created at or after <paramref name="cutoff"/>.</summary>
    Task<List<Guid>> ListDispatchingSessionIdsAsync(DateTime cutoff, CancellationToken ct);

    /// <summary>
    /// The persistent-session text of every agent attached to the orchestrator bundle (none read when no agent is
    /// attached).
    /// </summary>
    Task<List<string>> ListOrchestratorBundleSessionTextsAsync(CancellationToken ct);

    /// <summary>Distinct sessions of Orchestrator-kind tasks created at or after <paramref name="cutoff"/>.</summary>
    Task<List<Guid>> ListOrchestratorTaskSessionIdsAsync(DateTime cutoff, CancellationToken ct);

    /// <summary>The session's transcript entries above <paramref name="watermark"/>, by sequence.</summary>
    Task<List<OrchestratorInvestigationEntry>> ListEntriesAfterAsync(
        Guid sessionId, long watermark, CancellationToken ct);

    /// <summary>The 256 sequences at or below <paramref name="watermark"/>, by sequence.</summary>
    Task<List<OrchestratorInvestigationEntry>> ListLookbackEntriesAsync(
        Guid sessionId, long watermark, CancellationToken ct);

    /// <summary>Each child task's dispatch time (its creation time when it was never dispatched).</summary>
    Task<List<DateTime>> ListDispatchTimesAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The sent Delegation and Check queue rows' bodies and send times.</summary>
    Task<List<(string Body, DateTime SentAt)>> ListSentReportsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The FailureReason of every OrchestratorInvestigation incident on the session.</summary>
    Task<List<string?>> ListInvestigationReasonsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's OrchestratorInvestigation incident with this run key, tracked; null when absent.</summary>
    Task<AgentIncident?> FindRunIncidentAsync(Guid sessionId, string runStartKey, CancellationToken ct);

    /// <summary>Stages a new incident for the next save.</summary>
    void AddIncident(AgentIncident incident);
}

/// <summary>One transcript entry the investigation sweep classifies.</summary>
public readonly record struct OrchestratorInvestigationEntry(
    long Sequence,
    string Kind,
    DateTime? Timestamp,
    string? ToolName,
    string? ToolInput,
    string? ToolUseId,
    string? Text);
