using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IBootReplyStore"/> for the boot predicate's two reads. A session
/// in <see cref="Answered"/> has a qualifying model reply since any clock; <see cref="Prompts"/> are returned when at
/// or after the clock, in sequence order, as <c>BootReplyStore</c> filters them. <see cref="Reads"/> counts every call.
/// </summary>
internal sealed class InMemoryBootReplyStore : IBootReplyStore
{
    public HashSet<Guid> Answered { get; } = [];
    public Dictionary<Guid, List<BootReplyPrompt>> Prompts { get; } = [];
    public List<AgentSession> Sessions { get; } = [];
    public int Reads { get; private set; }

    public Task<IReadOnlySet<Guid>> FindAnsweredAsync(
        IReadOnlyCollection<(Guid SessionId, DateTime Clock)> sessions, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult<IReadOnlySet<Guid>>(sessions.Select(s => s.SessionId).Where(Answered.Contains).ToHashSet());
    }

    public Task<bool> GrokRulesUnsettledAsync(Guid sessionId, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(false);
    }

    public Task<AgentSession?> FindTrackedSessionAsync(Guid sessionId, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(Sessions.SingleOrDefault(s => s.Id == sessionId));
    }

    public Task<IReadOnlyList<BootReplyPrompt>> ReadPromptsAsync(Guid sessionId, DateTime clock, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult<IReadOnlyList<BootReplyPrompt>>((Prompts.GetValueOrDefault(sessionId) ?? [])
            .Where(p => p.At >= clock).OrderBy(p => p.Sequence).ToList());
    }

    public Task<IReadOnlyList<BootReplyRow>> ReadTailAsync(Guid sessionId, long sequence, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult<IReadOnlyList<BootReplyRow>>([]);
    }

    public void Prompt(Guid sessionId, long sequence, DateTime at, string kind = "UserPrompt", string text = "Do the work.")
    {
        if (!Prompts.TryGetValue(sessionId, out var list))
            Prompts[sessionId] = list = [];
        list.Add(new BootReplyPrompt(sequence, kind, text, at, at));
    }
}
