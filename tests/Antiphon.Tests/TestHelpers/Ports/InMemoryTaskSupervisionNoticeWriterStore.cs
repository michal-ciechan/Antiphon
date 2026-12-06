using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="ITaskSupervisionNoticeWriterStore"/>. <see cref="Staged"/> holds
/// what <see cref="Add"/> staged (the context's local view); <see cref="Notices"/> holds stored rows.
/// </summary>
internal sealed class InMemoryTaskSupervisionNoticeWriterStore : ITaskSupervisionNoticeWriterStore
{
    public List<TaskSupervisionNotice> Notices { get; } = [];
    public List<TaskSupervisionNotice> Staged { get; } = [];
    public List<AgentSession> Sessions { get; } = [];
    public List<TranscriptEntry> Transcript { get; } = [];
    public DateTime? RuntimeActionFenceGeneration { get; set; }

    public Task<bool> HasFailureNoticeAsync(Guid taskId, int attempt, Guid sourceEventId, CancellationToken ct) =>
        Task.FromResult(Staged.Concat(Notices).Any(n => n.TaskId == taskId && n.Attempt == attempt
            && n.SourceEventId == sourceEventId && n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate));

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(Sessions.SingleOrDefault(s => s.Id == sessionId));

    public Task<DateTime?> FindCeilingParentGenerationAsync(
        Guid taskId, int attempt, Guid? parentSessionId, CancellationToken ct) =>
        Task.FromResult(Notices
            .Where(n => n.TaskId == taskId && n.Attempt == attempt
                && n.Purpose == TaskSupervisionNoticePurpose.CeilingParent && n.ParentSessionId == parentSessionId)
            .OrderByDescending(n => n.CreatedAt).Select(n => n.ParentStartedAt).FirstOrDefault());

    public Task<long?> MaxTranscriptSequenceAsync(Guid sessionId, bool historical, DateTime failedAt, CancellationToken ct) =>
        Task.FromResult(Transcript
            .Where(t => t.AgentSessionId == sessionId && (!historical || t.Timestamp != null && t.Timestamp <= failedAt))
            .Max(t => (long?)t.Sequence));

    public void Add(TaskSupervisionNotice notice) => Staged.Add(notice);
}
