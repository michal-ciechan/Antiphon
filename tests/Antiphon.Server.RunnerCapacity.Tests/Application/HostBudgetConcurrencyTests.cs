using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1729 Phase 9, round (d) slice: the real Postgres behaviour behind <see cref="HostBudgetService.UpsertAsync"/>.
/// Two writers on separate contexts serialize on the advisory lock inside their transactions, so neither loses the
/// other's revision and the first-ever row is inserted once (without the lock, both would read no row and the second
/// insert would hit the primary key).
/// </summary>
[Category("Integration")]
public sealed class HostBudgetConcurrencyTests
{
    [Test]
    public async Task Concurrent_writers_serialize_on_the_budget_lock()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var holder = new AppDbContext(options);
        await using var first = new AppDbContext(options);
        await using var second = new AppDbContext(options);

        // Hold the lock so both writers queue behind it, then release it and let them race.
        var holderUnit = new EfUnitOfWork(holder);
        var held = await holderUnit.BeginAsync(CancellationToken.None);
        await new EfAdvisoryLocks(holder).AcquireAsync(HostBudgetService.BudgetLock, CancellationToken.None);
        var writes = new[]
        {
            Service(first).UpsertAsync("local", 3, "first", CancellationToken.None),
            Service(second).UpsertAsync("local", 2, "second", CancellationToken.None),
        };
        await Task.Delay(300);
        writes.ShouldAllBe(w => !w.IsCompleted, "both writers wait for the advisory lock");
        await held.CommitAsync(CancellationToken.None);
        await held.DisposeAsync();
        var results = await Task.WhenAll(writes);

        results.Select(r => r.Revision).Order().ToArray().ShouldBe(new[] { 1, 2 });
        await using var verify = new AppDbContext(options);
        (await verify.HostBudgets.AsNoTracking().SingleAsync(b => b.HostId == "local")).Revision.ShouldBe(2);
        (await verify.AgentIncidents.AsNoTracking().CountAsync(i => i.Message.Contains("budget"))).ShouldBe(2);
    }

    private static HostBudgetService Service(AppDbContext db) =>
        new(new HostBudgetStore(db), new EfUnitOfWork(db), new EfAdvisoryLocks(db), new Directory(),
            Options.Create(new DelegationSettings { MaxConcurrentTasks = 4 }), TimeProvider.System);

    private sealed class Directory : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local => null!;
        public ISessionRunnerClient Resolve(string? runnerId) => null!;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => Task.FromResult<RunnerInventory>(new RunnerInventory.Available([]));
        public IReadOnlyList<string> KnownRunnerIds => ["local"];
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public int? DeclaredCapacity(string runnerId) => null;
    }
}
