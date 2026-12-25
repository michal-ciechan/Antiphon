using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="AgentTaskReviewGateway"/> over an in-memory <see cref="IReviewTaskGatewayStore"/> resolved from each scope
/// (CARD-1729 Phase 9): a task reads back as its state, a run's reconcile reads that run's superseded reviewers, and the
/// fleet sweep reads up to its start time and resumes after the last task of a full batch. Phase9ReviewTaskGatewayStoreTests
/// covers the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentTaskReviewGatewayUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_task_reads_back_as_its_state()
    {
        var store = new FakeStore();
        var id = Guid.NewGuid();
        store.Rows[id] = new ReviewTaskRow(id, AgentTaskStatus.Succeeded, "report", null, null, AgentKind.ClaudeCode, AgentModelLevel.High,
            "opus", 12, 3, 0.5m, Now, Now.AddMinutes(1), Now.AddSeconds(5), 40);
        using var provider = Provider(store);

        var state = await Gateway(provider).ReadAsync(id, default);

        state.ShouldBe(new ReviewTaskState(id, AgentTaskStatus.Succeeded, "report", null, null, AgentKind.ClaudeCode, AgentModelLevel.High,
            "opus", 12, 3, 0.5m, Now, Now.AddMinutes(1), Now.AddSeconds(5), 40));
        (await Gateway(provider).ReadAsync(Guid.NewGuid(), default)).ShouldBeNull();
    }

    [Test]
    public async Task A_run_reconcile_reads_its_run_and_the_sweep_resumes_after_a_full_batch()
    {
        var store = new FakeStore();
        var full = Enumerable.Range(0, IReviewTaskGatewayStore.RetirementBatchSize)
            .Select(i => new ReviewRetirementPosition(Now.AddMinutes(-i), Guid.NewGuid())).ToList();
        store.Batches.Enqueue([]);
        store.Batches.Enqueue(full);
        store.Batches.Enqueue([]);
        using var provider = Provider(store);
        var gateway = Gateway(provider);
        var runId = Guid.NewGuid();

        await gateway.ReconcileSupersededAsync(runId, default);
        await gateway.ReconcileSupersededAsync(null, default);
        await gateway.ReconcileSupersededAsync(null, default);

        store.Calls.ShouldBe([(runId, null, null), (null, Now, null), (null, Now, full[^1])]);
    }

    private static ServiceProvider Provider(FakeStore store) =>
        new ServiceCollection().AddScoped<IReviewTaskGatewayStore>(_ => store).BuildServiceProvider();

    private static AgentTaskReviewGateway Gateway(ServiceProvider provider) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), null!, new FakeTimeProvider(Now), NullLogger<AgentTaskReviewGateway>.Instance);

    private sealed class FakeStore : IReviewTaskGatewayStore
    {
        public Dictionary<Guid, ReviewTaskRow> Rows { get; } = [];
        public Queue<List<ReviewRetirementPosition>> Batches { get; } = new();
        public List<(Guid?, DateTime?, ReviewRetirementPosition?)> Calls { get; } = [];

        public Task<ReviewTaskRow?> ReadAsync(Guid taskId, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(taskId));

        public Task<List<ReviewRetirementPosition>> SupersededReviewersAsync(Guid? runId, DateTime? sweepThrough, ReviewRetirementPosition? sweepAfter,
            CancellationToken ct)
        {
            Calls.Add((runId, sweepThrough, sweepAfter));
            return Task.FromResult(Batches.Dequeue());
        }
    }
}
