using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #98 schedule adapter over an in-memory <see cref="IScheduledDelegatesStore"/> (CARD-1729 Phase 9).
/// Phase9ScheduledDelegatesStoreTests covers the open-task read; the real AgentTaskService fire stays in
/// ScheduleCardActionTests.
/// </summary>
[Category("Unit")]
public sealed class ScheduledDelegatesUnitTests
{
    [Test]
    public async Task IsOpen_answers_from_the_store_for_the_named_task_only()
    {
        var open = Guid.NewGuid();
        var store = new Store { Open = { open } };
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var delegates = new ScheduledDelegates(provider.GetRequiredService<IServiceScopeFactory>(), store);

        (await delegates.IsOpenAsync(open, default)).ShouldBeTrue();
        (await delegates.IsOpenAsync(Guid.NewGuid(), default)).ShouldBeFalse();
        store.Asked.Count.ShouldBe(2);
        store.Asked[0].ShouldBe(open);
    }

    [Test]
    public void The_stored_request_json_round_trips_enums_as_names()
    {
        var request = new CreateAgentTaskRequest("scheduled goal", Title: "scheduled", Role: AgentTaskRole.Code,
            Workspace: WorkspaceMode.Worktree);

        var json = JsonSerializer.Serialize(request, ScheduledDelegates.Json);

        json.ShouldContain("\"Code\"");
        json.ShouldContain("\"Worktree\"");
        var back = JsonSerializer.Deserialize<CreateAgentTaskRequest>(json, ScheduledDelegates.Json)!;
        back.Role.ShouldBe(AgentTaskRole.Code);
        back.Workspace.ShouldBe(WorkspaceMode.Worktree);
        back.Goal.ShouldBe("scheduled goal");
    }

    private sealed class Store : IScheduledDelegatesStore
    {
        public HashSet<Guid> Open { get; } = [];
        public List<Guid> Asked { get; } = [];

        public Task<bool> IsTaskOpenAsync(Guid taskId, CancellationToken ct)
        {
            Asked.Add(taskId);
            return Task.FromResult(Open.Contains(taskId));
        }
    }
}
