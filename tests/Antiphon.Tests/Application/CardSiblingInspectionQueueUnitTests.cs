using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CardSiblingInspectionQueue"/>'s worker over an in-memory <see cref="ICardSiblingInspectionQueueStore"/>
/// resolved from the scope it opens (CARD-1729 Phase 9): a task that is no longer queued completes with no result after
/// one read; a read that throws completes with the <c>git_inspection_error</c> guard and an unknown pending state. The
/// git-backed scheduling stays in DispatcherSiblingInspectionSchedulingTests on PostgreSQL;
/// Phase9CardSiblingInspectionQueueStoreTests covers the query.
/// </summary>
[Category("Unit")]
public sealed class CardSiblingInspectionQueueUnitTests
{
    [Test]
    public async Task A_task_no_longer_queued_completes_without_a_result_after_one_read()
    {
        var task = new AgentTask { Id = Guid.NewGuid(), Status = AgentTaskStatus.Dispatched, RepoPath = Path.GetTempPath() };
        var store = new FakeStore { Task = task };
        await using var provider = Provider(store);
        await using var queue = Queue(provider);
        queue.Start();
        var intent = CardSiblingInspectionIntent.From(task, "master");

        queue.TryEnqueue(intent).ShouldBeTrue();
        await queue.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));

        queue.Peek(intent).ShouldBeNull();
        store.Reads.ShouldBe([task.Id]);
    }

    [Test]
    public async Task A_failed_read_completes_with_the_inspection_error_guard()
    {
        var task = new AgentTask { Id = Guid.NewGuid(), Status = AgentTaskStatus.Queued, RepoPath = Path.GetTempPath() };
        var store = new FakeStore { Task = task, Fail = true };
        await using var provider = Provider(store);
        await using var queue = Queue(provider);
        queue.Start();
        var intent = CardSiblingInspectionIntent.From(task, "master");

        queue.TryEnqueue(intent).ShouldBeTrue();
        await queue.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));

        var guard = queue.Peek(intent).ShouldNotBeNull();
        guard.Reason.ShouldBe("git_inspection_error");
        guard.PendingKnown.ShouldBeFalse();
    }

    private static ServiceProvider Provider(FakeStore store)
    {
        var services = new ServiceCollection();
        services.AddScoped<ICardSiblingInspectionQueueStore>(_ => store);
        services.AddScoped(_ => new CardSiblingInspectionService(new NoInspectionStore(), null!,
            Options.Create(new GitSettings()), TimeProvider.System, new GitProcessGate()));
        return services.BuildServiceProvider();
    }

    private static CardSiblingInspectionQueue Queue(ServiceProvider provider) => new(
        provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<CardSiblingInspectionQueue>.Instance);

    private sealed class FakeStore : ICardSiblingInspectionQueueStore
    {
        public AgentTask? Task { get; init; }
        public bool Fail { get; init; }
        public List<Guid> Reads { get; } = [];

        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct)
        {
            lock (Reads) Reads.Add(taskId);
            if (Fail) throw new InvalidOperationException("read failed");
            return System.Threading.Tasks.Task.FromResult(Task?.Id == taskId ? Task : null);
        }
    }

    private sealed class NoInspectionStore : ICardSiblingInspectionStore
    {
        public ICardSiblingInventoryStore Inventory => throw new InvalidOperationException("no inventory read expected");
        public Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken ct) =>
            throw new InvalidOperationException("no project read expected");
        public Task<string?> FindCardIdentifierAsync(Guid? cardId, CancellationToken ct) =>
            throw new InvalidOperationException("no card read expected");
    }
}
