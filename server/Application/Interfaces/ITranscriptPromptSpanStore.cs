using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public sealed record StoredTranscriptPrompt(Guid Id, long Sequence, string? Text, DateTime? Timestamp, string Kind);

public readonly record struct PromptSpanStamp(long Count, Guid? FirstId, long? MaxSequence, Guid? TopId);

public interface ITranscriptPromptSpanStore
{
    /// <summary>An opaque equality key for the database, or null to bypass the shared cache.</summary>
    object? CacheIdentity { get; }

    Task<AgentKind?> FindSessionKindAsync(Guid sessionId, CancellationToken ct);
    Task<List<Guid>> ListRulesIdsAsync(Guid sessionId, CancellationToken ct);
    Task<List<StoredTranscriptPrompt>> ReadRowsAsync(Guid sessionId, long? after, CancellationToken ct);
    Task<(PromptSpanStamp Stamp, long PrefixCount, Guid? AnchorId)> ReadStampAsync(
        Guid sessionId, long? anchor, CancellationToken ct);
}
