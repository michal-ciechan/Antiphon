using System.Data;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ReviewThreadService"/>'s thread bookkeeping over an in-memory <see cref="IReviewThreadStore"/>
/// (CARD-1729 Phase 9). A real dispatch (queue admission and the reply) stays in ReviewLoopTests and the
/// SessionRuntimeAction classes; Phase9ReviewThreadStoreTests covers the reads.
/// </summary>
[Category("Unit")]
public sealed class ReviewThreadServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Create_refuses_a_missing_agent_and_otherwise_saves_one_open_thread_with_the_first_comment()
    {
        var world = new World();
        (await world.Service.CreateAsync(Guid.NewGuid(), new("a.cs", 1, null, "hi", false), default)).ShouldBeNull();
        world.Store.Threads.ShouldBeEmpty();

        var agentId = world.Store.AddAgent(persistentSession: null);
        var dto = await world.Service.CreateAsync(agentId, new(@"src\a.cs", 7, "x = 1;", "why?", false), default);

        dto.ShouldNotBeNull();
        dto.Path.ShouldBe("src/a.cs");
        dto.Line.ShouldBe(7);
        dto.Status.ShouldBe("Open");
        dto.Comments.ShouldHaveSingleItem().Body.ShouldBe("why?");
        world.Work.Saves.ShouldBe(1);
        world.Events.PublishedEvents.ShouldContain(e => e.EventName == "ReviewThreadChanged");
    }

    [Test]
    public async Task A_comment_reopens_the_thread_and_resolve_closes_it_and_a_missing_thread_is_null()
    {
        var world = new World();
        var agentId = world.Store.AddAgent(persistentSession: null);
        var created = (await world.Service.CreateAsync(agentId, new("a.cs", 1, null, "first", false), default))!;

        (await world.Service.ResolveAsync(created.Id, default))!.Status.ShouldBe("Resolved");
        var reopened = await world.Service.AddCommentAsync(created.Id, new("second", false), default);

        reopened!.Status.ShouldBe("Open");
        reopened.Comments.Select(c => c.Body).ShouldBe(["first", "second"]);
        world.Work.Saves.ShouldBe(3);
        (await world.Service.AddCommentAsync(Guid.NewGuid(), new("x", false), default)).ShouldBeNull();
        (await world.Service.ResolveAsync(Guid.NewGuid(), default)).ShouldBeNull();
        world.Work.Saves.ShouldBe(3);
    }

    [Test]
    public async Task Dispatch_refuses_a_missing_thread_an_agent_without_a_session_and_a_session_that_is_not_running()
    {
        var world = new World();
        (await world.Service.DispatchAsync(Guid.NewGuid(), default)).ShouldBeFalse();

        var unbound = world.Store.AddAgent(persistentSession: null);
        var thread = (await world.Service.CreateAsync(unbound, new("a.cs", 1, null, "q", false), default))!;
        (await world.Service.DispatchAsync(thread.Id, default)).ShouldBeFalse();

        var sessionId = Guid.NewGuid();
        var bound = world.Store.AddAgent(persistentSession: sessionId.ToString("D"));
        var boundThread = (await world.Service.CreateAsync(bound, new("b.cs", 2, null, "q", false), default))!;
        (await world.Service.DispatchAsync(boundThread.Id, default)).ShouldBeFalse();
        world.Store.SessionsAsked.ShouldBe([sessionId]);
    }

    private sealed class World
    {
        public Store Store { get; } = new();
        public CountingWork Work { get; } = new();
        public MockEventBus Events { get; } = new();
        public ReviewThreadService Service { get; }

        // The queue, reply dispatcher and files service are only reached by a dispatch to a running session.
        public World() => Service = new ReviewThreadService(Store, Work, null!, null!, null!, Events,
            new FakeTimeProvider(Now), NullLogger<ReviewThreadService>.Instance);
    }

    private sealed class Store : IReviewThreadStore
    {
        public Dictionary<Guid, ReviewThread> Threads { get; } = [];
        public Dictionary<Guid, Agent> Agents { get; } = [];
        public List<Guid> SessionsAsked { get; } = [];

        public Guid AddAgent(string? persistentSession)
        {
            var agent = new Agent { Id = Guid.NewGuid(), PersistentSessionId = persistentSession };
            Agents[agent.Id] = agent;
            return agent.Id;
        }

        public Task<List<ReviewThread>> ListThreadsAsync(Guid agentId, string? path, CancellationToken ct) =>
            Task.FromResult(Threads.Values.Where(t => t.AgentId == agentId && (string.IsNullOrEmpty(path) || t.Path == path))
                .OrderByDescending(t => t.UpdatedAt).ToList());

        public Task<ReviewThread?> ReadThreadAsync(Guid threadId, CancellationToken ct) => Task.FromResult(Threads.GetValueOrDefault(threadId));

        public Task<ReviewThread?> FindThreadAsync(Guid threadId, CancellationToken ct) => Task.FromResult(Threads.GetValueOrDefault(threadId));

        public Task<ReviewThread?> FindThreadWithCommentsAsync(Guid threadId, CancellationToken ct) =>
            Task.FromResult(Threads.GetValueOrDefault(threadId));

        public void AddThread(ReviewThread thread) => Threads[thread.Id] = thread;

        public Task ReloadAsync(ReviewThread thread, CancellationToken ct) => Task.CompletedTask;

        public Task<Agent?> ReadAgentAsync(Guid agentId, CancellationToken ct) => Task.FromResult(Agents.GetValueOrDefault(agentId));

        public Task<bool> IsSessionRunningAsync(Guid sessionId, CancellationToken ct)
        {
            SessionsAsked.Add(sessionId);
            return Task.FromResult(false);
        }
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();
    }
}
