using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IBootReplyStore
{
    Task<IReadOnlySet<Guid>> FindAnsweredAsync(
        IReadOnlyCollection<(Guid SessionId, DateTime Clock)> sessions, CancellationToken ct);
    Task<bool> GrokRulesUnsettledAsync(Guid sessionId, CancellationToken ct);
    Task<AgentSession?> FindTrackedSessionAsync(Guid sessionId, CancellationToken ct);
    Task<IReadOnlyList<BootReplyPrompt>> ReadPromptsAsync(Guid sessionId, DateTime clock, CancellationToken ct);
    Task<IReadOnlyList<BootReplyRow>> ReadTailAsync(Guid sessionId, long sequence, CancellationToken ct);
}

public sealed record BootReplyPrompt(long Sequence, string Kind, string? Text, DateTime At, DateTime CreatedAt);

public sealed record BootReplyRow(long Sequence, string Kind);
