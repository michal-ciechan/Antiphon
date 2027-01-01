using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class LegacyCheckNotePublicationUnitTests
{
    [Test]
    public async Task Legacy_capture_retry_does_not_probe_again()
    {
        var fixture = new CaptureFixture();
        var probes = 0;
        Task Probe(CancellationToken ct)
        {
            probes++;
            return Task.CompletedTask;
        }

        var first = await fixture.CaptureOnceAsync(Probe);
        var second = await fixture.CaptureOnceAsync(Probe);

        probes.ShouldBe(1);
        first.ShouldNotBeNull();
        second!.Id.ShouldBe(first.Id);
        fixture.Store.Publications.Snapshot().ShouldHaveSingleItem().Id.ShouldBe(first.Id);
    }

    [Test]
    public async Task Legacy_capture_rejects_a_changed_execution()
    {
        var fixture = new CaptureFixture();
        fixture.Store.Tasks.Edit(fixture.Subject.Id, task => task.CheckCount = 2);

        var captured = await fixture.Publisher.CaptureAsync(fixture.Subject, 1, fixture.Dispatched, 1,
            fixture.Episode, fixture.SessionId, fixture.Dispatched, fixture.SessionId, fixture.RunId, null, default);

        captured.ShouldBeNull();
        fixture.Store.Publications.Snapshot().ShouldBeEmpty();
    }

    private sealed class CaptureFixture
    {
        public DateTime Dispatched { get; } = SessionGeneration.Normalize(DateTime.UtcNow);
        public Guid SessionId { get; } = Guid.NewGuid();
        public Guid RunId { get; } = Guid.NewGuid();
        public AgentTask Subject { get; }
        public CheckCompactionRecovery Episode { get; } = new() { Id = Guid.NewGuid(), PhysicalAgentId = Guid.NewGuid() };
        public CaptureStore Store { get; }
        public LegacyCheckNotePublicationService Publisher { get; }

        public CaptureFixture()
        {
            Subject = new AgentTask { Id = Guid.NewGuid(), CheckCount = 1, Attempt = 1, DispatchedAt = Dispatched };
            var unit = new InMemoryDatabase().OpenUnitOfWork();
            Store = new CaptureStore(unit);
            Store.Tasks.Insert(Subject);
            Publisher = new LegacyCheckNotePublicationService(Store, unit, TimeProvider.System);
        }

        public Task<LegacyCheckNotePublication?> CaptureOnceAsync(Func<CancellationToken, Task> probe) =>
            Publisher.CaptureOnceAsync(Subject, 1, Dispatched, 1, Episode, SessionId, Dispatched, SessionId, RunId,
                probe, default);
    }

    private sealed class CaptureStore : ILegacyCheckNotePublicationStore
    {
        private readonly List<LegacyCheckNotePublication> _pending = [];
        public InMemoryRows<AgentTask> Tasks { get; } = new(row => row.Id);
        public InMemoryRows<LegacyCheckNotePublication> Publications { get; } = new(row => row.Id);

        public CaptureStore(InMemoryUnitOfWork unit)
        {
            unit.Participate(() =>
            {
                foreach (var publication in _pending)
                    Publications.Insert(publication);
                _pending.Clear();
            }, _pending.Clear);
        }

        public Task<LegacyCheckNotePublication?> FindExecutionAsync(
            Guid checkedTaskId, int attempt, DateTime dispatchedAt, int checkNumber, CancellationToken ct) =>
            Task.FromResult(Publications.FirstOrDefault(p => p.CheckedTaskId == checkedTaskId
                && p.CheckedTaskAttempt == attempt && p.CheckedTaskDispatchedAt == dispatchedAt
                && p.CheckNumber == checkNumber));

        public Task ReloadTaskAsync(AgentTask task, CancellationToken ct)
        {
            var persisted = Tasks.FirstOrDefault(row => row.Id == task.Id)!;
            task.Attempt = persisted.Attempt;
            task.CheckCount = persisted.CheckCount;
            task.DispatchedAt = persisted.DispatchedAt;
            return Task.CompletedTask;
        }

        public void AddPublication(LegacyCheckNotePublication publication) => _pending.Add(publication);

        public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<CheckCompactionRecovery?> FindAwaitingRecoveryAsync(
            Guid recoveryId, Guid seat, Guid interpreterSession, DateTime generation, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<LegacyCheckNotePublication> GetPublicationAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<LegacyCheckNotePublication> GetPublicationSnapshotAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<LegacyCheckNotePublication?> FindPublicationAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> TaskExistsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task ReloadPublicationAsync(LegacyCheckNotePublication publication, CancellationToken ct) =>
            throw new NotSupportedException();
        public void AddEvent(AgentTaskEvent taskEvent) => throw new NotSupportedException();
        public void AddTask(AgentTask task) => throw new NotSupportedException();
        public void AddNotification(AgentTaskLandNotification notification) => throw new NotSupportedException();
        public Task<bool> TrySaveSelectionAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
