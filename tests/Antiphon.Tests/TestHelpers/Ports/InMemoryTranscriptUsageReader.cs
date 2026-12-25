using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="ITranscriptUsageReader"/> over <see cref="Entries"/>, with the EF reader's
/// rules: only billable usage is read. An untimed usage entry always counts, a timed one counts inside
/// (<c>after</c>, <c>until</c>], each <c>ApiCallId</c> counts once (its maximum), and entries without one count each.
/// The EF reader's Postgres test runs the same cases.
/// </summary>
internal sealed class InMemoryTranscriptUsageReader : ITranscriptUsageReader
{
    public InMemoryRows<TranscriptEntry> Entries { get; } = new(entry => entry.Id);

    public Task<TranscriptTokenUsage> ForSessionAsync(
        Guid sessionId, DateTime? afterUtc, DateTime untilUtc, CancellationToken ct)
    {
        var rows = Entries.Snapshot().Where(t => t.AgentSessionId == sessionId
            && t.InputTokens != null
            && t.Kind != TranscriptKinds.CompactBoundary
            && (t.Timestamp == null || ((afterUtc == null || t.Timestamp > afterUtc) && t.Timestamp <= untilUtc)))
            .ToList();
        var perCall = rows.Where(t => t.ApiCallId != null).GroupBy(t => t.ApiCallId)
            .Select(g => (In: g.Max(t => t.InputTokens) ?? 0, Read: g.Max(t => t.CacheReadTokens) ?? 0,
                Write: g.Max(t => t.CacheCreationTokens) ?? 0, Out: g.Max(t => t.OutputTokens) ?? 0))
            .ToList();
        var loose = rows.Where(t => t.ApiCallId == null).ToList();
        return Task.FromResult(new TranscriptTokenUsage(
            perCall.Sum(c => (long)c.In) + loose.Sum(t => (long)(t.InputTokens ?? 0)),
            perCall.Sum(c => (long)c.Read) + loose.Sum(t => (long)(t.CacheReadTokens ?? 0)),
            perCall.Sum(c => (long)c.Write) + loose.Sum(t => (long)(t.CacheCreationTokens ?? 0)),
            perCall.Sum(c => (long)c.Out) + loose.Sum(t => (long)(t.OutputTokens ?? 0))));
    }
}
