using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the untracked reads behind <c>SessionTranscriptTraceService</c>.</summary>
public interface ISessionTranscriptTraceStore
{
    /// <summary>The session's trace header columns; null when no such session exists.</summary>
    Task<SessionTraceHeader?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The first <paramref name="take"/> stored transcript rows in sequence order, as reviewer rows; a row's text is
    /// included only when <paramref name="includeText"/>.
    /// </summary>
    Task<List<ReviewerTranscriptRow>> ListRowsAsync(Guid sessionId, int take, bool includeText, CancellationToken ct);
}

public sealed record SessionTraceHeader(
    Guid Id, string DefinitionName, AgentKind AgentKind, SessionStatus Status, DateTime StartedAt, DateTime CreatedAt,
    DateTime? EndedAt, string? EffectiveModelId);
