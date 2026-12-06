using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The provider-wait binding over an in-memory <see cref="ITaskProviderWaitStore"/> (CARD-1729 Phase 9). Observation,
/// caching and the binding races stay on PostgreSQL in <see cref="PermissionWaitTests"/>.
/// </summary>
[Category("Unit")]
public sealed class TaskProviderWaitReaderUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_running_Claude_task_binds_its_attempt_generation_and_normalized_runner()
    {
        var store = new Store();
        var (task, session) = store.Seed();
        session.RunnerId = "desktop";
        await using var provider = Provider(store);

        var binding = (await Reader(provider).BindingAsync(task.Id, default)).ShouldNotBeNull();

        binding.ShouldBe(new TaskProviderWaitBinding(task.Id, task.Attempt, session.Id, task.DispatchedAt!.Value,
            session.StartedAt, "", null));
        binding.Matches(task, session).ShouldBeTrue();
    }

    [Test]
    [Arguments("codex task")]
    [Arguments("canceled task")]
    [Arguments("no dispatch")]
    [Arguments("codex session")]
    [Arguments("stopped session")]
    [Arguments("missing session")]
    [Arguments("remote without store")]
    public async Task Unusable_bindings_read_as_none(string shape)
    {
        var store = new Store();
        var (task, session) = store.Seed();
        switch (shape)
        {
            case "codex task": task.AgentKind = AgentKind.Codex; break;
            case "canceled task": task.Status = AgentTaskStatus.Canceled; break;
            case "no dispatch": task.DispatchedAt = null; break;
            case "codex session": session.AgentKind = AgentKind.Codex; break;
            case "stopped session": session.Status = SessionStatus.Stopped; break;
            case "missing session": store.Sessions.Clear(); break;
            case "remote without store": session.RunnerId = "fixture-runner"; session.RunnerStoreId = Guid.Empty; break;
        }
        await using var provider = Provider(store);

        (await Reader(provider).BindingAsync(task.Id, default)).ShouldBeNull(shape);
    }

    private static ServiceProvider Provider(Store store) =>
        new ServiceCollection().AddSingleton<ITaskProviderWaitStore>(store).BuildServiceProvider();

    private static TaskProviderWaitReader Reader(ServiceProvider provider) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), runtime: null!, TimeProvider.System);

    private sealed class Store : ITaskProviderWaitStore
    {
        public List<AgentTask> Tasks { get; } = [];
        public List<AgentSession> Sessions { get; } = [];

        public (AgentTask Task, AgentSession Session) Seed()
        {
            var session = new AgentSession
            {
                Id = Guid.NewGuid(), AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running, StartedAt = Now.AddHours(-1),
            };
            var id = Guid.NewGuid();
            var task = new AgentTask
            {
                Id = id, RootTaskId = id, Attempt = 3, AgentKind = AgentKind.ClaudeCode, Status = AgentTaskStatus.Working,
                AgentSessionId = session.Id, DispatchedAt = Now.AddMinutes(-10),
            };
            Tasks.Add(task);
            Sessions.Add(session);
            return (task, session);
        }

        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(Tasks.SingleOrDefault(t => t.Id == taskId));

        public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(Sessions.SingleOrDefault(s => s.Id == sessionId));
    }
}
