using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ICardThreadStore
{
    Task<Card?> FindCardAsync(Guid cardId, CancellationToken ct);
    Task<List<AgentTask>> FindCandidatesAsync(string first, string? second, string? third, CancellationToken ct);
    Task<List<AgentTask>> LoadFamilyAsync(IReadOnlyList<Guid> rootIds, CancellationToken ct);
    Task<List<CardThreadCheckEvent>> LoadChecksAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct);
}

public sealed record CardThreadCheckEvent(Guid AgentTaskId, string? Detail, DateTime At);
