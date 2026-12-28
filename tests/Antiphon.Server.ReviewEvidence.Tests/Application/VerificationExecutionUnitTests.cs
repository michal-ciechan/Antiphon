using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class VerificationExecutionUnitTests
{
    [Test]
    public async Task Launch_recovers_the_accepted_binding_and_stamps_intent_only_once()
    {
        var world = new LaunchWorld();
        var accepted = await world.Service.PrepareLaunchAsync(world.Session, world.Spec, default);
        accepted.VerificationBinding.ShouldBe(world.Binding);
        var firstIntent = world.Clock.GetUtcNow().UtcDateTime;
        world.Execution.RunnerCallIntentAt.ShouldBe(firstIntent);
        world.Execution.CustodyReason.ShouldBe(VerificationCustodyState.Starting.ToString());

        world.Clock.Advance(TimeSpan.FromMinutes(1));
        (await world.Service.PrepareLaunchAsync(world.Session, accepted, default)).ShouldBe(accepted);
        world.Execution.RunnerCallIntentAt.ShouldBe(firstIntent);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Wrong_execution_or_generation_cannot_stamp_intent(bool wrongGeneration)
    {
        var world = new LaunchWorld();
        var supplied = world.Spec with { VerificationBinding = world.Binding };
        if (wrongGeneration)
            world.Session.StartedAt = world.Session.StartedAt.AddSeconds(1);
        else
            supplied = supplied with { VerificationBinding = world.Binding with { ExecutionId = Guid.NewGuid() } };

        var error = await Should.ThrowAsync<ConflictException>(() =>
            world.Service.PrepareLaunchAsync(world.Session, supplied, default));
        error.Message.ShouldBe(wrongGeneration
            ? "verification_binding_required"
            : "verification_custody_identity_mismatch_or_sealed");
        world.Execution.RunnerCallIntentAt.ShouldBeNull();
    }

    private sealed class LaunchWorld : IVerificationExecutionStore
    {
        private readonly InMemoryRows<VerificationExecution> _executions;
        private readonly AgentTask _task;
        private readonly AgentSession _session;
        private readonly InMemoryUnitOfWork _unitOfWork;

        public LaunchWorld()
        {
            var db = new InMemoryDatabase();
            _unitOfWork = db.OpenUnitOfWork();
            _executions = db.Table(new InMemoryRows<VerificationExecution>(e => e.Id), e => e.Id);
            _session = new AgentSession
            {
                Id = Guid.NewGuid(), Status = SessionStatus.Starting,
                StartedAt = Clock.GetUtcNow().UtcDateTime, RunnerId = "fixture",
            };
            Session = InMemoryRows<AgentSession>.Copy(_session);
            var creation = new VerificationCreationCoordinates("/repo", "/repo/.git", "/snap",
                "/repo/.git/worktrees/snap", "verify", Guid.NewGuid());
            _task = new AgentTask
            {
                Id = Guid.NewGuid(), AgentSessionId = Session.Id, Status = AgentTaskStatus.Dispatched,
                SourceLandingOperationId = Guid.NewGuid(), SourceLandingSha = new string('a', 40),
                VerificationCreationJson = JsonSerializer.Serialize(creation), WorktreePath = creation.WorktreePath,
            };
            Binding = new VerificationExecutionBinding(Guid.NewGuid(),
                new(_task.Id, _task.SourceLandingOperationId.Value, _task.SourceLandingSha),
                new(Session.Id, Session.StartedAt), creation, VerificationCustodyBackends.WindowsJob, Guid.NewGuid());
            _executions.Insert(new VerificationExecution
            {
                Id = Binding.ExecutionId, TaskId = _task.Id, SessionId = Session.Id,
                AcceptedStartedAt = Session.StartedAt, BindingJson = JsonSerializer.Serialize(Binding),
            });
            Spec = new AgentLaunchSpec("fixture", AgentKind.ClaudeCode, "fixture", [],
                new Dictionary<string, string>(), creation.WorktreePath, 80, 24);
            // This launch is runner-side and already reserved. Neither admission nor desktop Git is called.
            Service = new VerificationExecutionService(this, _unitOfWork, new InMemorySetBasedWriter(db),
                null!, Clock, null!);
        }

        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero));
        public AgentSession Session { get; }
        public AgentLaunchSpec Spec { get; }
        public VerificationExecutionService Service { get; }
        public VerificationExecutionBinding Binding { get; }
        public VerificationExecution Execution => _executions.Snapshot().Single();

        public Task<bool> HasUnresolvedExecutionAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();

        public void AddExecution(VerificationExecution execution) => throw new NotSupportedException();

        public Task<List<VerificationExecution>> ReadAttemptsAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(_executions.Snapshot().Where(e => e.SessionId == sessionId).ToList());

        public Task<Guid?> FindSourcedTaskAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(sessionId == _task.AgentSessionId ? (Guid?)_task.Id : null);

        public Task<List<VerificationSnapshotPath>> ReadSnapshotPathsAsync(CancellationToken ct) =>
            Task.FromResult(new List<VerificationSnapshotPath> { new(_task.Id, _task.WorktreePath) });

        public Task<AgentTask> ReadLockedTaskAsync(Guid taskId, CancellationToken ct)
        {
            _unitOfWork.InTransaction.ShouldBeTrue();
            taskId.ShouldBe(_task.Id);
            return Task.FromResult(InMemoryRows<AgentTask>.Copy(_task));
        }

        public Task<AgentSession> ReadSessionAsync(Guid sessionId, CancellationToken ct)
        {
            sessionId.ShouldBe(_session.Id);
            return Task.FromResult(InMemoryRows<AgentSession>.Copy(_session));
        }
    }
}
