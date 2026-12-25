using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class OutboundConversionTaskPolicyTests
{
    [Test]
    public async Task Request_uses_the_pinned_worker_and_replay_does_not_create_another_task()
    {
        var root = Directory.CreateTempSubdirectory("conversion-request-");
        try
        {
            var requestPath = Path.Combine(root.FullName, "request.json");
            await File.WriteAllTextAsync(requestPath, "{}");
            var board = new Board { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() };
            var converter = new Agent { Id = Guid.NewGuid(), Board = board, BoardId = board.Id,
                WorkingDirectory = root.FullName, Kind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.High };
            var delivery = new ChannelOutboundDelivery { Id = Guid.NewGuid(), ProjectId = board.ProjectId,
                ConverterAgentId = converter.Id, InputPath = Path.Combine(root.FullName, "reply.json"),
                SourceTaskId = Guid.NewGuid(), PromptText = "Use the local converter tool.",
                DeadlineAt = DateTime.UnixEpoch.AddMinutes(2) };
            var task = new AgentTask { Id = Guid.NewGuid() };
            var work = new InMemoryDatabase().OpenUnitOfWork();
            var store = new StoreFake(converter, task);
            var calls = 0;
            var runner = new OutboundConversionTaskRunner(store, work, (request, caller, _) =>
            {
                calls++;
                work.InTransaction.ShouldBeTrue();
                store.Fences.ShouldBe(1);
                request.Kind.ShouldBe(AgentTaskKind.Worker);
                request.Role.ShouldBe(AgentTaskRole.Custom);
                request.AgentId.ShouldBe(converter.Id);
                request.AgentKind.ShouldBe(converter.Kind);
                request.ModelLevel.ShouldBe(converter.ModelLevel);
                request.Workspace.ShouldBe(WorkspaceMode.Shared);
                request.WorkingDirectory.ShouldBe(root.FullName);
                request.AutoContinue.ShouldBe(false);
                request.CommitOnSettle.ShouldBe("Never");
                request.Goal.ShouldContain(requestPath);
                request.Goal.ShouldContain("Do not dispatch child tasks or send to a channel");
                request.Goal.ShouldContain(delivery.PromptText);
                request.Goal.ShouldNotContain(delivery.SourceTaskId!.Value.ToString("D"));
                caller.Task.ShouldBeNull();
                caller.SessionId.ShouldBeNull();
                caller.ProjectId.ShouldBe(delivery.ProjectId);
                caller.BoardId.ShouldBe(board.Id);
                return Task.FromResult(new AgentTaskCreatedDto(task.Id, "worker", default, converter.ModelLevel));
            });

            (await runner.CreateAsync(delivery, default)).ShouldBe(task.Id);
            (await runner.CreateAsync(delivery, default)).ShouldBe(task.Id);
            calls.ShouldBe(1);
            store.Fences.ShouldBe(1);
            work.InTransaction.ShouldBeFalse();
            task.OutboundDeliveryId.ShouldBe(delivery.Id);
            task.ExecutionDeadlineAt.ShouldBe(delivery.DeadlineAt);
            task.MaxAttempts.ShouldBe(1);
            delivery.ConversionTaskId.ShouldBe(task.Id);
            delivery.State.ShouldBe(ChannelOutboundDeliveryState.Converting);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    // The real store and clock tests own the SQL predicate and version tracking.
    private sealed class StoreFake(Agent converter, AgentTask created) : IOutboundConversionTaskStore
    {
        public int Fences { get; private set; }

        public Task<Agent?> ReadConverterAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(id == converter.Id ? converter : null);

        public Task<bool> HasChannelAsync(Guid agentId, CancellationToken ct) => Task.FromResult(false);

        public Task FenceLeaseAsync(ChannelOutboundDelivery delivery, CancellationToken ct)
        {
            Fences++;
            delivery.Version++;
            return Task.CompletedTask;
        }

        public Task<AgentTask> ReadCreatedTaskAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(taskId == created.Id ? created : throw new InvalidOperationException());
    }
}
