using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class OutputDistillationRequestUnitTests
{
    [Test]
    public async Task disabled_writes_no_ledger_row()
    {
        var store = new RequestStore(enabled: false);
        var task = store.Seed(new string('a', 1500));

        await store.Service.RequestAsync(task.Id, null, default);

        store.Records.Snapshot().ShouldBeEmpty();
    }

    [Test]
    public async Task short_and_long_reports_are_skipped_with_reasons()
    {
        var store = new RequestStore(enabled: true);
        var shorter = store.Seed(new string('a', 200));
        var longer = store.Seed(new string('b', 21_000));

        await store.Service.RequestAsync(shorter.Id, null, default);
        await store.Service.RequestAsync(longer.Id, null, default);

        var records = store.Records.Snapshot();
        records.Single(r => r.TaskId == shorter.Id).Outcome.ShouldBe(DistillationOutcome.SkippedShort);
        records.Single(r => r.TaskId == longer.Id).Outcome.ShouldBe(DistillationOutcome.SkippedLong);
    }

    private sealed class RequestStore : IOutputDistillationStore
    {
        private readonly InMemoryRows<AgentTask> _tasks = new(task => task.Id);
        private readonly List<OutputDistillationRecord> _pending = [];
        public InMemoryRows<OutputDistillationRecord> Records { get; } = new(record => record.Id);
        public OutputDistillationService Service { get; }

        public RequestStore(bool enabled)
        {
            var unit = new InMemoryDatabase().OpenUnitOfWork();
            unit.Participate(() =>
            {
                foreach (var record in _pending)
                    Records.Insert(record);
                _pending.Clear();
            }, _pending.Clear);
            var settings = Options.Create(new DelegationSettings
            {
                OutputDistillerEnabled = enabled, DistillMinChars = 1200, DistillMaxRawChars = 20_000,
            });
            Service = new OutputDistillationService(this, unit, new InMemorySetBasedWriter(unit.Database),
                null!, settings, TimeProvider.System, NullLogger<OutputDistillationService>.Instance, null!);
        }

        public AgentTask Seed(string report)
        {
            var task = new AgentTask
            {
                Id = Guid.NewGuid(), Role = AgentTaskRole.Code, Kind = AgentTaskKind.Worker,
                Status = AgentTaskStatus.Succeeded, ReplyTo = AgentTaskReplyTo.Session, Result = report,
            };
            _tasks.Insert(task);
            return task;
        }

        public Task<AgentTask?> FindSourceAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_tasks.FirstOrDefault(task => task.Id == id));

        public void AddRecord(OutputDistillationRecord record) => _pending.Add(record);

        public Task<DistillationRunState?> FindRunStateAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<OutputDistillationRecord?> FindLatestAsync(Guid taskId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<OutputDistillationRecord>> ListAsync(
            DateTime? sinceUtc, DistillationOutcome? outcome, DistillationFeedback? feedback, int? take, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<Dictionary<Guid, AgentTask>> FindTasksAsync(IReadOnlyList<Guid> ids, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<Guid?> ReleaseHoldAsync(Guid messageId, CancellationToken ct) => throw new NotSupportedException();
        public void AddEvent(AgentTaskEvent taskEvent) => throw new NotSupportedException();
    }
}
