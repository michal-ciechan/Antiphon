using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentTaskInputService"/> over an in-memory <see cref="IAgentTaskInputStore"/> (CARD-1729 Phase 9): a
/// token for another task is refused before any read, a missing input is null, and an input recorded for another
/// session is refused. AgentTaskInputFallbackTests and AgentTaskInputSpillTests cover the reads on PostgreSQL and
/// Phase9AgentTaskInputStoreTests the query.
/// </summary>
[Category("Unit")]
public sealed class AgentTaskInputServiceUnitTests
{
    [Test]
    public async Task Another_tasks_token_is_refused_before_any_read()
    {
        var store = new FakeStore(null);
        var caller = Caller(Guid.NewGuid(), Guid.NewGuid());

        await Should.ThrowAsync<ForbiddenException>(() =>
            new AgentTaskInputService(store).ReadAsync(Guid.NewGuid(), Guid.NewGuid(), caller, default));

        store.Reads.ShouldBeEmpty();
    }

    [Test]
    public async Task A_missing_input_is_null_and_another_sessions_input_is_refused()
    {
        var taskId = Guid.NewGuid();
        var recipient = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var caller = Caller(taskId, recipient);

        (await new AgentTaskInputService(new FakeStore(null)).ReadAsync(taskId, eventId, caller, default)).ShouldBeNull();
        (await new AgentTaskInputService(new FakeStore(new AgentTaskInputRow(recipient, "body")))
            .ReadAsync(taskId, eventId, caller, default)).ShouldBe("body");
        var store = new FakeStore(new AgentTaskInputRow(Guid.NewGuid(), "body"));
        await Should.ThrowAsync<ForbiddenException>(() =>
            new AgentTaskInputService(store).ReadAsync(taskId, eventId, caller, default));
        store.Reads.ShouldBe([(taskId, eventId)]);
    }

    private static AgentTaskService.Caller Caller(Guid taskId, Guid sessionId) =>
        new(new AgentTask { Id = taskId, AgentSessionId = sessionId }, sessionId, Path.GetTempPath());

    private sealed class FakeStore(AgentTaskInputRow? row) : IAgentTaskInputStore
    {
        public List<(Guid TaskId, Guid EventId)> Reads { get; } = [];

        public Task<AgentTaskInputRow?> FindInputAsync(Guid taskId, Guid eventId, CancellationToken ct)
        {
            Reads.Add((taskId, eventId));
            return Task.FromResult(row);
        }
    }
}
