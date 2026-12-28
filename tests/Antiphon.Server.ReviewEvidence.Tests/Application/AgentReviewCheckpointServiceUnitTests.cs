using System.Data;
using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentReviewCheckpointService"/> over an in-memory <see cref="IAgentReviewCheckpointStore"/> and unit of work
/// (CARD-1729 Phase 9): a capture at HEAD adds one checkpoint and saves once; a missing agent, or an explicit commit that does
/// not resolve, adds and saves nothing; the latest read is the store's. Phase9AgentReviewCheckpointStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentReviewCheckpointServiceUnitTests
{
    [Test]
    public async Task A_capture_at_head_adds_one_checkpoint_and_saves_it_once()
    {
        var agent = new Agent { Id = Guid.NewGuid(), Name = "a", Slug = "a", WorkingDirectory = Path.GetTempPath() };
        var store = new FakeStore([agent]);
        var work = new CountingWork();

        var checkpoint = await Service(store, work, head: "abc123").CaptureAsync(agent.Id, new string('r', 600), default);

        checkpoint.ShouldNotBeNull();
        (checkpoint.AgentId, checkpoint.CommitSha, checkpoint.Reason.Length).ShouldBe((agent.Id, "abc123", 500));
        store.Added.ShouldBe([checkpoint]);
        work.Saves.ShouldBe(1);
        (await Service(store, work, head: null).GetLatestAsync(agent.Id, default)).ShouldBeSameAs(checkpoint);
    }

    [Test]
    public async Task A_missing_agent_or_an_unresolved_commit_adds_and_saves_nothing()
    {
        var agent = new Agent { Id = Guid.NewGuid(), Name = "a", Slug = "a", WorkingDirectory = Path.GetTempPath() };
        var store = new FakeStore([agent]);
        var work = new CountingWork();

        (await Service(store, work, head: "abc").CaptureAsync(Guid.NewGuid(), "done", default)).ShouldBeNull();
        (await Service(store, work, head: "abc").CaptureAsync(agent.Id, "done", "nope", default)).ShouldBeNull();

        store.Added.ShouldBeEmpty();
        work.Saves.ShouldBe(0);
    }

    private static AgentReviewCheckpointService Service(FakeStore store, CountingWork work, string? head)
    {
        var git = DispatchProxy.Create<IGitWorkspace, GitProxy>();
        ((GitProxy)(object)git).Head = head;
        return new AgentReviewCheckpointService(store, work, git, NullLogger<AgentReviewCheckpointService>.Instance);
    }

    public class GitProxy : DispatchProxy
    {
        public string? Head { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IGitWorkspace.GetHeadShaAsync) => Task.FromResult(Head),
            nameof(IGitWorkspace.ResolveCommitAsync) => Task.FromResult<string?>(null),
            _ => throw new NotSupportedException(targetMethod?.Name),
        };
    }

    private sealed class FakeStore(List<Agent> agents) : IAgentReviewCheckpointStore
    {
        public List<AgentReviewCheckpoint> Added { get; } = [];

        public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) => Task.FromResult(agents.FirstOrDefault(a => a.Id == agentId));

        public void AddCheckpoint(AgentReviewCheckpoint checkpoint) => Added.Add(checkpoint);

        public Task<AgentReviewCheckpoint?> LatestAsync(Guid agentId, CancellationToken ct) =>
            Task.FromResult(Added.Where(c => c.AgentId == agentId).OrderByDescending(c => c.CreatedAt).FirstOrDefault());
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new InvalidOperationException("no transaction expected");
        public Task SaveAsync(CancellationToken ct) { Saves++; return Task.CompletedTask; }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("no TrySave expected");
        public void Discard() { }
    }
}
