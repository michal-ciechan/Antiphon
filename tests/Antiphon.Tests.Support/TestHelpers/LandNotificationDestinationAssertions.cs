using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

internal static class LandNotificationDestinationAssertions
{
    internal static async Task AssertDestinationAsync(string state)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var now = clock.GetUtcNow().UtcDateTime;
        var destination = Guid.NewGuid();
        var reply = state == "none" ? AgentTaskReplyTo.None : AgentTaskReplyTo.Session;
        var taskId = Guid.NewGuid();
        var request = new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = taskId, ReplyTo = reply, ParentSessionId = destination,
        };
        var terminal = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId, LandRequestId = request.Id, At = now,
            Type = AgentTaskEventType.LandRefused, Detail = "fixture refusal",
        };
        var note = LandNotificationPayload.Create(request, terminal, LandNotificationKind.Outcome);
        SessionStatus? status = state switch
        {
            "stopped" => SessionStatus.Stopped,
            "failed" => SessionStatus.Failed,
            _ => null,
        };
        var database = new InMemoryDatabase();
        var rows = database.Table(new InMemoryRows<AgentTaskLandNotification>(n => n.Id), n => n.Id);
        rows.Insert(note);
        var uow = database.OpenUnitOfWork();
        var store = new DestinationStore(rows, destination, status, now, uow);
        var flushes = new CompletionNoteFlushQueue();
        // These cases refuse before reaching the queue writer or the session runtime.
        var service = new AgentTaskLandNotificationService(store, uow, null!, flushes, null!, clock);

        await service.ReconcileAsync(note.Id, default);

        var saved = rows.FirstOrDefault(n => n.Id == note.Id).ShouldNotBeNull();
        saved.ParentSessionId.ShouldBe(destination);
        saved.ConfirmedAt.ShouldBeNull();
        saved.QueueMessageId.ShouldBeNull();
        saved.State.ShouldBe(state == "none" ? LandNotificationState.NotRequired : LandNotificationState.DestinationUnavailable);
        if (state != "none")
        {
            saved.LastErrorCode.ShouldBe("destination_" + (status is null ? "unavailable" : state));
            saved.NextAttemptAt.ShouldBe(now.AddMinutes(5));
        }
    }

    private sealed class DestinationStore : ILandNotificationStore
    {
        private readonly InMemoryRows<AgentTaskLandNotification> _rows;
        private readonly Guid _sessionId;
        private readonly SessionStatus? _status;
        private readonly DateTime _now;
        private AgentTaskLandNotification? _tracked;

        public DestinationStore(InMemoryRows<AgentTaskLandNotification> rows, Guid sessionId, SessionStatus? status,
            DateTime now, InMemoryUnitOfWork work)
        {
            _rows = rows;
            _sessionId = sessionId;
            _status = status;
            _now = now;
            work.Participate(() => _rows.Update(_tracked!), () => _tracked = null);
        }

        public Task<AgentTaskLandNotification> LoadNoteAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_tracked = _rows.FirstOrDefault(n => n.Id == id).ShouldNotBeNull());

        public Task<LandSessionScan?> SessionScanByIdAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(id == _sessionId && _status is { } status ? new LandSessionScan(status, _now) : null);

        public Task<SessionStatus> SessionStatusByIdAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(id == _sessionId ? _status!.Value : throw new InvalidOperationException());

        public Task<SessionQueuedMessage?> MessageBySourceNotificationAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<SessionQueuedMessage?>(null);

        public Task<ReceiptPrompt?> FindReceiptAsync(Guid session, AgentTaskLandNotification note, SessionQueuedMessage row,
            string expected, int tolerance, CancellationToken ct) => throw new NotSupportedException();
        public Task<DateTime> SessionStartedAtByIdAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<DateTime?> SessionStartedAtOrDefaultByIdAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentSession?> SessionFolderByIdAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<CurrentTaskEnd?> CurrentEndAsync(Guid notificationId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid?> StandingSuccessorAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> SameStandingAgentAsync(Guid first, Guid second, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid> RootTaskIdByIdAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionQueuedMessage> MessageByIdAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionQueuedMessage?> MessageOrDefaultByIdAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<SpillNoteMember>> ListSpillMembersAsync(Guid session, string wire, CancellationToken ct) => throw new NotSupportedException();
        public Task StampCompletionAsync(Guid taskId, string digest, DateTime at, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTaskStatus?> TaskStatusAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool?> RequestPendingAsync(Guid requestId, CancellationToken ct) => throw new NotSupportedException();
    }
}
