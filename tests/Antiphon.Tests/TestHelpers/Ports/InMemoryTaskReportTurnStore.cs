using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="ITaskReportTurnStore"/> over one session's transcript rows. It is
/// its own prompt-span store with no cache identity, so the prompt span always reads the rows directly (the cache
/// bypass); keep the cache and snapshot cases on PostgreSQL.
/// </summary>
internal sealed class InMemoryTaskReportTurnStore : ITaskReportTurnStore, ITranscriptPromptSpanStore
{
    public List<TranscriptEntry> Rows { get; } = [];
    public AgentKind? SessionKind { get; set; } = AgentKind.ClaudeCode;
    public List<Guid> RulesIds { get; } = [];

    public ITranscriptPromptSpanStore PromptSpans => this;

    public IUnitOfWork UnitOfWork { get; } = new InMemoryDatabase().OpenUnitOfWork();

    public Task<List<TaskReportBoundary>> ListTurnEndsAsync(Guid sessionId, long? ceiling, CancellationToken ct) =>
        Task.FromResult(Rows.Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd
                && (ceiling == null || t.Sequence <= ceiling))
            .OrderByDescending(t => t.Sequence)
            .Select(t => new TaskReportBoundary(t.Sequence, t.Kind, t.StopReason, t.ApiCallId)).ToList());

    public Task<List<string>> ListResponseTextsAsync(Guid sessionId, long after, long? before, string? apiCallId,
        CancellationToken ct) =>
        Task.FromResult(Texts(sessionId, after, before).Where(t => apiCallId is null || t.ApiCallId == apiCallId)
            .OrderBy(t => t.Sequence).Select(t => t.Text!).ToList());

    public Task<List<string>> ListAssistantTextsAsync(Guid sessionId, long after, long? before, CancellationToken ct) =>
        Task.FromResult(Texts(sessionId, after, before).Select(t => t.Text!).ToList());

    public Task<List<TaskReportToolCall>> ListToolCallsAsync(Guid sessionId, long floor, CancellationToken ct) =>
        Task.FromResult(Rows.Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.ToolCall
                && t.ApiCallId != null && t.Sequence > floor)
            .Select(t => new TaskReportToolCall(t.Sequence, t.ApiCallId!)).ToList());

    object? ITranscriptPromptSpanStore.CacheIdentity => null;

    Task<AgentKind?> ITranscriptPromptSpanStore.FindSessionKindAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(SessionKind);

    Task<List<Guid>> ITranscriptPromptSpanStore.ListRulesIdsAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(RulesIds.ToList());

    Task<List<StoredTranscriptPrompt>> ITranscriptPromptSpanStore.ReadRowsAsync(
        Guid sessionId, long? after, CancellationToken ct) =>
        Task.FromResult(Rows.Where(t => t.AgentSessionId == sessionId
                && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.QueuedUserPrompt)
                && (after is null || t.Sequence > after))
            .OrderBy(t => t.Sequence)
            .Select(t => new StoredTranscriptPrompt(t.Id, t.Sequence, t.Text, t.Timestamp, t.Kind)).ToList());

    Task<(PromptSpanStamp Stamp, long PrefixCount, Guid? AnchorId)> ITranscriptPromptSpanStore.ReadStampAsync(
        Guid sessionId, long? anchor, CancellationToken ct) =>
        throw new InvalidOperationException("This store has no cache identity.");

    private IEnumerable<TranscriptEntry> Texts(Guid sessionId, long after, long? before) =>
        Rows.Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.AssistantText && t.Text != null
            && t.Sequence > after && (before is null || t.Sequence < before));
}
