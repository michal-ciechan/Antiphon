using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="ITaskSupervisionNoticeStore"/>. Notices loaded tracked keep one
/// instance per row (the context's identity map); <see cref="InMemoryUnitOfWork.SaveAsync"/> inserts the staged ones
/// and writes the tracked edits, and <see cref="InMemoryUnitOfWork.Discard"/> forgets both. Late report discovery is
/// not modelled: as the <see cref="ILateFailedReportDiscovery"/>, <see cref="DiscoverAsync"/> records the call and runs
/// <see cref="OnDiscover"/>.
/// </summary>
internal sealed class InMemoryTaskSupervisionNoticeStore : ITaskSupervisionNoticeStore, ILateFailedReportDiscovery
{
    private readonly Dictionary<Guid, TaskSupervisionNotice> _tracked = [];
    private readonly List<TaskSupervisionNotice> _added = [];

    public InMemoryTaskSupervisionNoticeStore()
    {
        var database = new InMemoryDatabase();
        Notices = database.Table(new InMemoryRows<TaskSupervisionNotice>(n => n.Id), n => n.Id);
        UnitOfWork = database.OpenUnitOfWork();
        UnitOfWork.Participate(Flush, Discard);
    }

    public InMemoryRows<TaskSupervisionNotice> Notices { get; }
    public InMemoryUnitOfWork UnitOfWork { get; }
    public List<AgentTask> Tasks { get; } = [];
    public List<AgentTaskEvent> Events { get; } = [];
    public List<AgentSession> Sessions { get; } = [];
    public List<SessionQueuedMessage> Messages { get; } = [];
    public List<TranscriptEntry> Transcript { get; } = [];
    public List<Guid> Discovered { get; } = [];
    public Action<AgentTask, TaskSupervisionNotice>? OnDiscover { get; set; }
    public DateTime? RuntimeActionFenceGeneration { get; set; }

    public Task<bool> HasFailureNoticeAsync(Guid taskId, int attempt, Guid sourceEventId, CancellationToken ct) =>
        Task.FromResult(_added.Concat(_tracked.Values).Concat(Notices.Snapshot()).Any(n => n.TaskId == taskId
            && n.Attempt == attempt && n.SourceEventId == sourceEventId
            && n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate));

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(Sessions.SingleOrDefault(s => s.Id == sessionId));

    public Task<DateTime?> FindCeilingParentGenerationAsync(Guid taskId, int attempt, Guid? parentSessionId,
        CancellationToken ct) =>
        Task.FromResult(Notices.Snapshot()
            .Where(n => n.TaskId == taskId && n.Attempt == attempt
                && n.Purpose == TaskSupervisionNoticePurpose.CeilingParent && n.ParentSessionId == parentSessionId)
            .OrderByDescending(n => n.CreatedAt).Select(n => n.ParentStartedAt).FirstOrDefault());

    public Task<long?> MaxTranscriptSequenceAsync(Guid sessionId, bool historical, DateTime failedAt, CancellationToken ct) =>
        Task.FromResult(Transcript
            .Where(t => t.AgentSessionId == sessionId && (!historical || t.Timestamp != null && t.Timestamp <= failedAt))
            .Max(t => (long?)t.Sequence));

    public void Add(TaskSupervisionNotice notice) => _added.Add(notice);

    public Task<List<TaskSupervisionNotice>> ListDueAsync(Guid? taskId, DateTime now, int take, CancellationToken ct) =>
        Task.FromResult(Notices.Snapshot()
            .Where(n => n.State == TaskSupervisionNoticeState.Pending && n.NextAttemptAt <= now
                || n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate && n.ReportForwardedAt == null
                    && n.ReportWatchClosedAt == null && n.State != TaskSupervisionNoticeState.Superseded
                    && (n.NextReportScanAt == null || n.NextReportScanAt <= now))
            .Where(n => taskId is null || n.TaskId == taskId)
            .OrderBy(n => n.State == TaskSupervisionNoticeState.Pending ? n.NextAttemptAt : n.NextReportScanAt ?? n.CreatedAt)
            .ThenBy(n => n.Id).Take(take).ToList());

    public Task<List<AgentTask>> ListFailedWithoutNoticeAsync(Guid? taskId, int take, CancellationToken ct)
    {
        var stored = Notices.Snapshot();
        return Task.FromResult(Tasks
            .Where(t => t.Status == AgentTaskStatus.Failed
                && !stored.Any(n => n.TaskId == t.Id && n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate)
                && Events.Any(e => e.AgentTaskId == t.Id && e.Type == AgentTaskEventType.Failed))
            .Where(t => taskId is null || t.Id == taskId)
            .OrderBy(t => t.Id).Take(take).ToList());
    }

    public Task<AgentTaskEvent> LatestFailedEventAsync(Guid taskId, CancellationToken ct) =>
        Task.FromResult(Events.Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Failed)
            .OrderByDescending(e => e.At).First());

    public IReadOnlyList<TaskSupervisionNotice> TrackedNotices() => _tracked.Values.Concat(_added).ToList();

    public Task<TaskSupervisionNotice> LoadTrackedAsync(Guid id, CancellationToken ct)
    {
        if (_tracked.TryGetValue(id, out var tracked))
            return Task.FromResult(tracked);
        var row = Notices.FirstOrDefault(n => n.Id == id) ?? throw new InvalidOperationException("Sequence contains no elements");
        _tracked[id] = row;
        return Task.FromResult(row);
    }

    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Tasks.SingleOrDefault(t => t.Id == id));

    public Task<SessionQueuedMessage?> FindNoticeMessageAsync(Guid noticeId, CancellationToken ct) =>
        Task.FromResult(Messages.SingleOrDefault(m => m.SourceTaskSupervisionNoticeId == noticeId));

    public Task<List<TranscriptEntry>> ListPromptsAsync(Guid? recipientSessionId, long floor, DateTime since, int take,
        CancellationToken ct) =>
        Task.FromResult(Transcript.Where(t => t.AgentSessionId == recipientSessionId
                && t.Kind == TranscriptKinds.UserPrompt && t.Sequence > floor && t.CreatedAt >= since)
            .OrderBy(t => t.Sequence).Take(take).ToList());

    public Task<bool> SessionExistsAsync(Guid? sessionId, CancellationToken ct) =>
        Task.FromResult(Sessions.Any(s => s.Id == sessionId));

    public Task<bool> SessionGenerationCurrentAsync(Guid sessionId, DateTime generation, CancellationToken ct) =>
        Task.FromResult(Sessions.Any(s => s.Id == sessionId && s.StartedAt == generation));

    public Task<bool> HasNewerTaskAsync(Guid taskId, DateTime createdAt, Guid sessionId, Guid? agentId,
        CancellationToken ct) =>
        Task.FromResult(Tasks.Any(t => t.Id != taskId && t.CreatedAt > createdAt
            && (t.AgentSessionId == sessionId || agentId != null && t.AgentId == agentId)));

    public Task DiscoverAsync(AgentTask task, TaskSupervisionNotice failure, DateTime now, CancellationToken ct)
    {
        Discovered.Add(failure.Id);
        OnDiscover?.Invoke(task, failure);
        return Task.CompletedTask;
    }

    private void Flush()
    {
        foreach (var notice in _added)
        {
            Notices.Insert(notice);
            _tracked[notice.Id] = notice;
        }
        _added.Clear();
        foreach (var notice in _tracked.Values)
            Notices.Update(notice);
    }

    private void Discard()
    {
        _tracked.Clear();
        _added.Clear();
    }
}
