using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1729 Phase 9: each <see cref="RunnerRetireJob"/> pass resolves its store and unit of work from its own scope.
/// The retire decisions are RunnerRetireServiceUnitTests; the phone-home job cycles stay in RunnerRetireJobTests.
/// </summary>
[Category("Unit")]
public sealed class RunnerRetireJobUnitTests
{
    [Test]
    public async Task Each_pass_resolves_a_fresh_store_and_unit_of_work_from_its_own_scope()
    {
        var stores = new List<Store>();
        var works = new List<Work>();
        var services = new ServiceCollection();
        services.AddScoped<IRunnerRetireStore>(_ => { var store = new Store(); stores.Add(store); return store; });
        services.AddScoped<IUnitOfWork>(_ => { var work = new Work(); works.Add(work); return work; });
        await using var provider = services.BuildServiceProvider();
        var job = new RunnerRetireJob(provider.GetRequiredService<IServiceScopeFactory>(), new Directory(),
            Options.Create(new PhoneHomeRunnerSettings()), TimeProvider.System, NullLogger<RunnerRetireJob>.Instance);

        (await job.RunAsync(default)).ShouldBe(0);
        (await job.RunAsync(default)).ShouldBe(0);

        stores.Count.ShouldBe(2);
        stores.ShouldAllBe(store => store.Listed == 1);
        works.Count.ShouldBe(2);
    }

    private sealed class Store : IRunnerRetireStore
    {
        public int Listed { get; private set; }

        public Task<List<SessionRunnerState>> ListRetiringAsync(CancellationToken ct)
        {
            Listed++;
            return Task.FromResult(new List<SessionRunnerState>());
        }

        public Task<bool> HasBoundSessionAsync(string runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ListQueuedUnboundTaskIdsAsync(string runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerState?> FindStateAsync(string runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AgentSession>> ListBoundSessionsAsync(string runnerId, CancellationToken ct) => throw new NotSupportedException();
        public void AddIncident(AgentIncident incident) => throw new NotSupportedException();
        public Task<List<RunnerResetSessionRow>> ListResetSessionsAsync(string runnerId, IReadOnlyCollection<Guid> listedIds, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<(List<AgentTask> Tasks, List<AgentSession> Sessions)> LockResetRowsAsync(
            SessionRunnerState state, Guid[] taskIds, Guid[] sessionIds, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Work : IUnitOfWork
    {
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();
    }

    private sealed class Directory : ISessionRunnerDirectory
    {
        public IReadOnlyList<string> KnownRunnerIds => [];
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public int? DeclaredCapacity(string runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
    }
}
