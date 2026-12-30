using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

// CARD-1729 Phase 9: the recipient selector's rows live in Core so IOrchestratorInstructionsStore can return them.

/// <summary>One standing agent as the recipient selector sees it. No entity, no database.</summary>
public sealed record OrchestratorInstructionsAgent(
    Guid Id,
    bool CarriesOrchestratorBundle,
    bool IsPoolDelegate,
    bool IsSpecialist,
    Guid? PersistentSessionId,
    PolicyRefreshMode? PolicyRefreshMode);

/// <summary>
/// One session row. <paramref name="InstructionsVersion"/> null means the column was never stamped.
/// <paramref name="LastActiveAt"/> is the newest of its transcript rows, start and resume (null: unknown).
/// </summary>
public sealed record OrchestratorInstructionsSession(
    Guid Id,
    Guid? AgentId,
    SessionStatus Status,
    SessionBackend Backend,
    Guid? CardId,
    string? InstructionsVersion,
    DateTime? LastActiveAt = null);

/// <summary>One task row that may name a session.</summary>
public sealed record OrchestratorInstructionsTask(
    AgentTaskKind Kind,
    AgentTaskStatus Status,
    Guid? SessionId);
