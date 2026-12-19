using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface ICallerWakeStore
{
    Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct);
    Task<AgentSession?> FindStandingSessionAsync(Guid sessionId, string hash, CancellationToken ct);
    Task<AgentSession?> FindTaskSessionAsync(Guid agentId, string hash, CancellationToken ct);
    Task<bool> IsStandingOrchestratorAsync(Guid agentId, string bundle, AgentTaskRole specialistRole, CancellationToken ct);
    Task<long> LastSequenceAsync(Guid sessionId, CancellationToken ct);
    Task<bool> HasTurnEndAsync(Guid sessionId, DateTime started, CancellationToken ct);
    Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct);
    /// <summary>The 16 oldest owed reports settled at or after <paramref name="horizon"/>, and how many other owed reports exist.</summary>
    Task<OwedReportPage> ListOwedReportsAsync(DateTime cutoff, DateTime horizon, Guid sessionId, CancellationToken ct);
    Task<KeepSixOrchestrator?> FindReminderAsync(Guid agentId, Guid sessionId, DateTime now, DateTime cutoff,
        string noteHeader, CancellationToken ct);
    Task<int> ClaimReminderAsync(Guid agentId, Guid sessionId, DateTime now, DateTime cutoff, string noteHeader,
        Guid? outstandingMessageId, long revision, long observed, CancellationToken ct);
    Task<bool> HasTranscriptAfterAsync(Guid sessionId, long observed, CancellationToken ct);
    Task<bool> IsCurrentSessionAsync(Guid sessionId, DateTime started, CancellationToken ct);
}

/// <summary>CARD-2382. <paramref name="Unlisted"/> counts every owed report not in <paramref name="Ids"/>, aged ones included.</summary>
public sealed record OwedReportPage(IReadOnlyList<Guid> Ids, int Unlisted);
