using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): a scripted <see cref="ITaskDeadlineStore"/>. Each read returns the answer the test set,
/// so the policy's clock arithmetic and verdict choice run without a transcript: the Working read and the boot-reply
/// probe are inputs here, not computed from rows. Keep tests of those reads on PostgreSQL.
/// </summary>
internal sealed class InMemoryTaskDeadlineStore : ITaskDeadlineStore
{
    private readonly ScriptedBootReplies _boot = new();

    public bool GrokRulesUnsettled { get; set; }
    public TaskDeadlineLaunch? Launch { get; set; }
    public DateTime? CodexTokenCountAt { get; set; }
    public TaskDeadlineTranscriptEntry? LastEntry { get; set; }
    public bool Working { get; set; }

    /// <summary>Whether the boot-reply probe finds a model reply since the launch clock (no boot turn when true).</summary>
    public bool BootAnswered { get => _boot.Answered; set => _boot.Answered = value; }

    /// <summary>How many transcript or session reads ran after the Grok gate.</summary>
    public int Reads { get; private set; }

    public IBootReplyStore BootReplies => _boot;

    public List<TaskDeadlineEvent> BlockEvents { get; } = [];

    public Task<List<TaskDeadlineEvent>> ListBlockIntervalsAsync(Guid[] ids, DateTime now, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(BlockEvents.Where(e => ids.Contains(e.TaskId) && e.At <= now)
            .OrderBy(e => e.At).ThenBy(e => e.Id).ToList());
    }

    public Task<bool> GrokRulesUnsettledAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(GrokRulesUnsettled);

    public Task<TaskDeadlineLaunch?> LoadLaunchAsync(Guid sessionId, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(Launch);
    }

    public Task<DateTime?> LoadCodexTokenCountAsync(Guid sessionId, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(CodexTokenCountAt);
    }

    public Task<TaskDeadlineTranscriptEntry?> LoadLastEntryAsync(Guid sessionId, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(LastEntry);
    }

    public Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(Working);
    }

    private sealed class ScriptedBootReplies : IBootReplyStore
    {
        public bool Answered { get; set; } = true;

        public Task<IReadOnlySet<Guid>> FindAnsweredAsync(
            IReadOnlyCollection<(Guid SessionId, DateTime Clock)> sessions, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<Guid>>(Answered ? sessions.Select(s => s.SessionId).ToHashSet() : new HashSet<Guid>());

        public Task<bool> GrokRulesUnsettledAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(false);

        public Task<AgentSession?> FindTrackedSessionAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<AgentSession?>(null);

        public Task<IReadOnlyList<BootReplyPrompt>> ReadPromptsAsync(Guid sessionId, DateTime clock, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BootReplyPrompt>>([]);

        public Task<IReadOnlyList<BootReplyRow>> ReadTailAsync(Guid sessionId, long sequence, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BootReplyRow>>([]);
    }
}
