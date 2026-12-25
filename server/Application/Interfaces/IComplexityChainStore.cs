using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IComplexityChainStore
{
    internal const int WriteAttempts = 3;

    Task<ComplexityChain?> FindActiveAsync(AgentTaskRole? role, TaskComplexity complexity, TimeProvider time, CancellationToken ct);
    Task<IReadOnlyList<ComplexityChain>> ListActiveRoleCellsAsync(TimeProvider time, CancellationToken ct);
    Task<ComplexityChainAgentLabel?> FindAgentLabelAsync(Guid id, CancellationToken ct);
    void Add(ComplexityChain chain);
    Task<ChainWriteConflict?> TrySaveChainAsync(CancellationToken ct);
}

public sealed record ComplexityChainAgentLabel(string Name, AgentKind Kind);

/// <summary>A stale write or competing active-chain insert. Retains the original error for the HTTP conflict.</summary>
public sealed record ChainWriteConflict(Exception Cause);
