using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>Single-writer response tests seed one nudge; page rotation and durable auditing use Postgres.</summary>
internal sealed class InMemoryExpectationResponseStore : IExpectationResponseStore
{
    public const string Digest = "response-test";
    public InMemoryDatabase Database { get; } = new();
    public InMemoryRows<ExpectationNudge> Nudges { get; }
    public Dictionary<Guid, DateTime> SessionStarts { get; } = [];
    public List<TranscriptEntry> Transcript { get; } = [];

    public InMemoryExpectationResponseStore() =>
        Nudges = Database.Table(new InMemoryRows<ExpectationNudge>(n => n.Id), n => n.Id);

    public Task<string> ResolveDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing, CancellationToken ct) =>
        Task.FromResult(Digest);

    public Task<List<ExpectationNudge>> ReadRotatedPageAsync(string directiveId, bool published, DateTime now, int pageSize, CancellationToken ct)
    {
        var nudges = Nudges.Snapshot().Where(n => n.DirectiveId == directiveId && n.AnsweredAt == null);
        return Task.FromResult(nudges.Where(n => published
            ? n.OperatorOutboxState == ExpectationOperatorOutboxState.Published
            : n.OperatorOutboxState is not (ExpectationOperatorOutboxState.Published or ExpectationOperatorOutboxState.Suppressed))
            .Take(pageSize).ToList());
    }

    public Task<DateTime?> FindSessionStartAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(SessionStarts.TryGetValue(sessionId, out var start) ? (DateTime?)start : null);

    public Task<List<TranscriptEntry>> ReadPromptsAsync(Guid sessionId, long after, CancellationToken ct) =>
        Task.FromResult(After(sessionId, after).Where(t => t.Kind == TranscriptKinds.UserPrompt).ToList());

    public Task<long?> FindNextPromptAsync(Guid sessionId, long after, CancellationToken ct) =>
        Task.FromResult(After(sessionId, after).Where(t => t.Kind is TranscriptKinds.UserPrompt or TranscriptKinds.QueuedUserPrompt)
            .Select(t => (long?)t.Sequence).FirstOrDefault());

    public Task<List<TranscriptEntry>> ReadAnswersAsync(Guid sessionId, long after, long? before, CancellationToken ct) =>
        Task.FromResult(After(sessionId, after).Where(t => t.Kind == TranscriptKinds.AssistantText
            && (before == null || t.Sequence < before)).ToList());

    public Task<int> TryRecordAnswerAsync(Guid nudgeId, long sequence, DateTime at, CancellationToken ct) =>
        Task.FromResult(Nudges.UpdateWhere(n => n.Id == nudgeId && n.AnsweredAt == null, n =>
        {
            n.AnsweredAt = at;
            n.AnsweredSequence = sequence;
            if (n.OperatorOutboxState != ExpectationOperatorOutboxState.Published)
                n.OperatorOutboxState = ExpectationOperatorOutboxState.Suppressed;
        }));

    public Task<ExpectationResponsePublication> ReadPublicationAsync(Guid nudgeId, CancellationToken ct)
    {
        var nudge = Nudges.Snapshot().Single(n => n.Id == nudgeId);
        return Task.FromResult(new ExpectationResponsePublication(nudge.OperatorOutboxState, nudge.OperatorPublicationOrdinal));
    }

    public Task AddAuditAsync(Guid nudgeId, string detail, string author, TimeProvider time, CancellationToken ct) =>
        Task.CompletedTask;

    private IEnumerable<TranscriptEntry> After(Guid sessionId, long after) =>
        Transcript.Where(t => t.AgentSessionId == sessionId && t.Sequence > after).OrderBy(t => t.Sequence);
}
