using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class BlockedTaskParkingUnitTests
{
    [Test]
    public async Task C1065_ParkingPreservesEvidenceWithoutAReportOrSession()
    {
        var database = new InMemoryDatabase();
        var tasks = database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
        var parks = database.Table(new InMemoryRows<AgentTaskPark>(p => p.Id), p => p.Id);
        var task = new AgentTask { Id = Guid.NewGuid(), Status = AgentTaskStatus.Blocked, Attempt = 2,
            ConcurrencyToken = Guid.NewGuid(), WorktreePath = "checkout", FailureReason = "held" };
        var block = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Blocked, At = DateTime.UtcNow };
        tasks.Insert(task);
        var before = JsonSerializer.Serialize(task);

        BlockedTaskParkingService OpenService()
        {
            var work = database.OpenUnitOfWork();
            return new(new NoSessionStore(work, tasks, parks, block), work, new InMemoryRowLocks(work),
                new NoRefWorkspace(), TimeProvider.System,
                Options.Create(new BlockedTaskParkingOptions { Enabled = true }));
        }

        var id = (await OpenService().RegisterAsync(task.Id, task.Attempt, block.Id, task.ConcurrencyToken, default))
            .ShouldNotBeNull();
        var captured = parks.Snapshot().Single();
        foreach (var next in new[] { AgentTaskParkState.Held, AgentTaskParkState.Requested,
            AgentTaskParkState.Published, AgentTaskParkState.ReleasePending, AgentTaskParkState.Parked })
        {
            var current = parks.Snapshot().Single();
            (await OpenService().PersistStateAsync(id, current.Revision, current.State, next, "park_test", default)).ShouldBeTrue();
            var saved = parks.Snapshot().Single();
            saved.State.ShouldBe(next);
            saved.TaskId.ShouldBe(task.Id);
            saved.Attempt.ShouldBe(captured.Attempt);
            saved.BlockEventId.ShouldBe(block.Id);
            saved.TaskConcurrencyToken.ShouldBe(captured.TaskConcurrencyToken);
            saved.WorktreePath.ShouldBe(captured.WorktreePath);
            saved.CreatedAt.ShouldBe(captured.CreatedAt);
            saved.SessionId.ShouldBeNull();
            saved.ReportDigest.ShouldBeNull();
            saved.TranscriptSequence.ShouldBeNull();
            saved.CompletedAt.ShouldBeNull();
            saved.PublicationReceiptId.ShouldBeNull();
            saved.RunnerSeatReleaseId.ShouldBeNull();
            JsonSerializer.Serialize(tasks.Snapshot().Single()).ShouldBe(before);
        }
    }

    private sealed class NoSessionStore : IBlockedTaskParkingStore
    {
        private readonly InMemoryRows<AgentTask> _tasks;
        private readonly InMemoryRows<AgentTaskPark> _parks;
        private readonly AgentTaskEvent _block;
        private AgentTaskPark? _pending;

        public NoSessionStore(InMemoryUnitOfWork work, InMemoryRows<AgentTask> tasks,
            InMemoryRows<AgentTaskPark> parks, AgentTaskEvent block)
        {
            _tasks = tasks;
            _parks = parks;
            _block = block;
            work.Participate(() =>
            {
                if (_pending is not null) _parks.Insert(_pending);
                _pending = null;
            }, () => _pending = null);
        }

        public bool HasPendingChanges => _pending is not null;
        public Task<AgentTask?> ReadTaskAsync(Guid id, CancellationToken ct) => Task.FromResult(_tasks.FirstOrDefault(t => t.Id == id));
        public Task<AgentTaskPark?> ReadParkAsync(Guid id, CancellationToken ct) => Task.FromResult(_parks.FirstOrDefault(p => p.Id == id));
        public Task<AgentTaskPark?> ReadEpisodeAsync(Guid taskId, int attempt, Guid blockEventId, CancellationToken ct) =>
            Task.FromResult(_parks.FirstOrDefault(p => p.TaskId == taskId && p.Attempt == attempt && p.BlockEventId == blockEventId));
        public Task<AgentTaskEvent?> ReadLatestBlockAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(taskId == _block.AgentTaskId ? _block : null);
        public Task<AgentSession?> ReadSessionAsync(Guid? id, CancellationToken ct) =>
            id is null ? Task.FromResult<AgentSession?>(null) : throw new NotSupportedException();
        public Task<long?> ReadTranscriptFloorAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> ReadHandoffDigestAsync(AgentTask task, long? floor, CancellationToken ct) =>
            task.AgentSessionId is null && task.Result is null && floor is null
                ? Task.FromResult<string?>(null) : throw new NotSupportedException();
        public Task<IReadOnlyList<Guid>> NextLegacyPageAsync(int pageSize, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> TransitionAsync(Guid parkId, long revision, AgentTaskParkState expected, AgentTaskParkState next,
            string reasonCode, DateTime now, DateTime? due, CancellationToken ct) =>
            Task.FromResult(_parks.UpdateWhere(p => p.Id == parkId && p.Revision == revision && p.State == expected, p =>
            {
                p.State = next;
                p.HeldFromState = next == AgentTaskParkState.Held ? expected : null;
                p.ReasonCode = reasonCode;
                p.Revision++;
                p.UpdatedAt = now;
                p.NextAttemptAt = due;
                if (next == AgentTaskParkState.Published) p.PublishedAt = now;
                if (next == AgentTaskParkState.ReleasePending) p.ReleasePendingAt = now;
                if (next == AgentTaskParkState.Parked) p.ParkedAt = now;
            }));

        public void AddPark(AgentTaskPark park) => _pending = park;
        public Task StampHeldAttemptAsync(Guid parkId, long revision, DateTime? nextAttemptAt, string reasonCode,
            DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> StampDueHeldAttemptAsync(Guid parkId, long revision, DateTime? next,
            DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> UpdateCursorAsync(Guid taskId, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public void AddCursor(BlockedTaskParkReclaimCursor cursor) => throw new NotSupportedException();
    }

    private sealed class NoRefWorkspace : ICurrentTaskWorkspaceReader
    {
        public Task<TaskWorkspaceContext> ResolveCurrentAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();
    }
}
