using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>DelegateCheckProbe</c>, on the scope's context. Every read is
/// untracked. <see cref="Deadlines"/>, <see cref="BootReplies"/>, <see cref="ContextUsage"/>, <see cref="Workspaces"/>,
/// <see cref="Work"/> and <see cref="RowLocks"/> are the stores, unit of work and row locks over that same context that
/// the probe's deadline, boot-turn, context-usage and ref-only workspace reads were built on before.
/// </summary>
public interface IDelegateCheckProbeStore
{
    /// <summary>The newest Check event time of the task, or null (a MAX).</summary>
    Task<DateTime?> FindPreviousCheckAtAsync(Guid taskId, CancellationToken ct);

    /// <summary>The card's identifier and alias, or null (first row).</summary>
    Task<DelegateCheckCardRow?> FindCardAsync(Guid cardId, CancellationToken ct);

    /// <summary>The session's diagnostic projection, or null (first row).</summary>
    Task<ContextDiagnosticSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>How many transcript rows the session has.</summary>
    Task<int> CountTranscriptAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The newest transcript row's CreatedAt, or null (a MAX).</summary>
    Task<DateTime?> FindLastTranscriptAtAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The transcript working read for the session, tagged with <paramref name="caller"/>.</summary>
    Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct);

    /// <summary>How many transcript rows the tail reads; a SQL literal.</summary>
    const int TranscriptTailSize = 10;

    /// <summary>The session's newest <see cref="TranscriptTailSize"/> transcript rows, newest sequence first.</summary>
    Task<List<DelegateCheckTranscriptRow>> ListTranscriptTailAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's Pending queued messages, unordered.</summary>
    Task<List<DelegateCheckPendingRow>> ListPendingMessagesAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's incidents, newest first.</summary>
    Task<List<DelegateCheckIncidentRow>> ListIncidentsAsync(Guid sessionId, CancellationToken ct);

    ITaskDeadlineStore Deadlines { get; }

    IBootReplyStore BootReplies { get; }

    ISessionContextUsageStore ContextUsage { get; }

    ITaskWorkspaceContextStore Workspaces { get; }

    IUnitOfWork Work { get; }

    IRowLocks RowLocks { get; }
}

public sealed record DelegateCheckCardRow(string Identifier, string? Alias);

public sealed record DelegateCheckTranscriptRow(long Sequence, string Kind, string? Text, string? ToolName,
    DateTime? Timestamp, string? ToolInput, bool? ToolIsError);

public sealed record DelegateCheckPendingRow(long Sequence, Domain.Enums.QueuedMessageOrigin Origin, DateTime CreatedAt,
    string Body, int DeliveryAttempts, DateTime? LastDeliveryStartedAt);

public sealed record DelegateCheckIncidentRow(Domain.Enums.AgentIncidentKind Kind, Domain.Enums.AlertSeverity Severity,
    string Message, DateTime CreatedAt);
