using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked reads behind <c>DiagnosticsBundleService</c>'s Report-bug zip. The incident
/// and transcript pages keep their literal bounds (50 and 200).
/// </summary>
public interface IDiagnosticsBundleStore
{
    /// <summary>The non-empty local repository paths of every project.</summary>
    Task<List<string>> ListProjectDirectoriesAsync(CancellationToken ct);

    /// <summary>The agent's working directory, or null (first row).</summary>
    Task<string?> FindAgentWorkingDirectoryAsync(Guid agentId, CancellationToken ct);

    /// <summary>The session, or null (first row).</summary>
    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The transcript working read for the session, tagged with <paramref name="caller"/>.</summary>
    Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct);

    /// <summary>The session's queued messages in sequence order.</summary>
    Task<List<SessionQueuedMessage>> ListQueuedMessagesAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The 50 newest incidents of the session, or of <paramref name="agentId"/> when given.</summary>
    Task<List<DiagnosticsIncidentRow>> ListIncidentsAsync(Guid sessionId, Guid? agentId, CancellationToken ct);

    /// <summary>The 200 newest transcript entries' kinds, newest first.</summary>
    Task<List<DiagnosticsTranscriptKindRow>> ListTranscriptKindsAsync(Guid sessionId, CancellationToken ct);
}

/// <summary>One incident as session.json carries it (the same members, names and order as the projection it replaced).</summary>
public sealed record DiagnosticsIncidentRow(
    Guid Id, Guid? AgentId, Guid? SessionId, string Kind, string Severity, string Message,
    int? ExitCode, int? ExitSignal, string? FailureReason, DateTime CreatedAt);

/// <summary>One transcript-kinds.jsonl line (the same members, names and order as the projection it replaced).</summary>
public sealed record DiagnosticsTranscriptKindRow(long Seq, DateTime? Ts, string Kind, string? Role, int Len);
