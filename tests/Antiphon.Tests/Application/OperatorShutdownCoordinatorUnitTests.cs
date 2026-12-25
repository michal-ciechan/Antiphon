using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using System.Data;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="OperatorShutdownCoordinator"/>'s launch records over an in-memory <see cref="IOperatorShutdownStore"/>
/// (CARD-1729 Phase 9): the interrupted-launch events and their one save, the starting-launch count, and a host with
/// no store. OperatorShutdownCoordinatorTests keeps the drain cases; PhoneHomeRestartResumeTests keeps the restart
/// case on PostgreSQL; Phase9OperatorShutdownStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class OperatorShutdownCoordinatorUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Each_dispatched_task_on_a_starting_session_gets_a_warning_and_one_save()
    {
        var world = new World();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var (t1, t2, t3) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        world.Store.Sessions.AddRange([new StartingSession(a, "server2"), new StartingSession(b, " ")]);
        world.Store.Launches.AddRange([new DispatchedLaunch(t1, a), new DispatchedLaunch(t2, b), new DispatchedLaunch(t3, a)]);

        var recorded = await world.Coordinator.RecordInterruptedLaunchesAsync(world.Store, world.Work, "restart-apphost", default);

        recorded.ShouldBe([a, b]);
        world.Store.AskedLaunchesFor.ShouldBe([a, b]);
        world.Work.Saves.ShouldBe(1);
        world.Store.Events.Select(e => e.AgentTaskId).ShouldBe([t1, t2, t3]);
        world.Store.Events.ShouldAllBe(e => e.Type == AgentTaskEventType.Warning && e.At == Now.UtcDateTime);
        world.Store.Events[0].Detail.ShouldBe(
            "launch interrupted by an operator shutdown (reason=restart-apphost) while Starting on runner 'server2'; "
            + "the restart reconciler re-attaches it if the runner holds it, or fails it with a restart reason");
        world.Store.Events[1].Detail!.ShouldContain("on runner 'local'");
    }

    [Test]
    public async Task No_starting_session_or_no_dispatched_task_writes_nothing()
    {
        var world = new World();
        (await world.Coordinator.RecordInterruptedLaunchesAsync(world.Store, world.Work, null, default)).ShouldBeEmpty();
        world.Store.AskedLaunchesFor.ShouldBeNull("no session, so no task read");

        world.Store.Sessions.Add(new StartingSession(Guid.NewGuid(), null));
        (await world.Coordinator.RecordInterruptedLaunchesAsync(world.Store, world.Work, null, default)).ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0);
        world.Store.Events.ShouldBeEmpty();
    }

    [Test]
    public async Task The_count_reads_the_store_from_a_scope_and_a_missing_store_or_a_fault_counts_zero()
    {
        var world = new World();
        (await world.Coordinator.CountStartingLaunchesAsync(default)).ShouldBe(0, "no starting session");
        world.Store.AskedCountFor.ShouldBeNull();

        var session = Guid.NewGuid();
        world.Store.Sessions.Add(new StartingSession(session, null));
        world.Store.Count = 1;
        (await world.Coordinator.CountStartingLaunchesAsync(default)).ShouldBe(1);
        world.Store.AskedCountFor.ShouldBe([session]);

        world.Store.Fail = true;
        (await world.Coordinator.CountStartingLaunchesAsync(default)).ShouldBe(0);

        (await new World(registerStore: false).Coordinator.CountStartingLaunchesAsync(default)).ShouldBe(0);
    }

    [Test]
    public async Task Stop_records_through_the_scope_store_and_still_stops_without_one()
    {
        var world = new World();
        var session = Guid.NewGuid();
        world.Store.Sessions.Add(new StartingSession(session, "r"));
        world.Store.Launches.Add(new DispatchedLaunch(Guid.NewGuid(), session));

        await world.Coordinator.StopAsync("test");

        world.Store.Events.ShouldHaveSingleItem();
        world.Work.Saves.ShouldBe(1);
        world.Lifetime.Stops.ShouldBe(1);

        var bare = new World(registerStore: false);
        await bare.Coordinator.StopAsync("test");
        bare.Lifetime.Stops.ShouldBe(1);
        bare.Store.Events.ShouldBeEmpty();
    }

    private sealed class World
    {
        public FakeStore Store { get; } = new();
        public CountingWork Work { get; } = new();
        public StopLifetime Lifetime { get; } = new();
        public OperatorShutdownCoordinator Coordinator { get; }

        public World(bool registerStore = true)
        {
            var services = new ServiceCollection();
            if (registerStore)
            {
                services.AddSingleton<IOperatorShutdownStore>(Store);
                services.AddSingleton<IUnitOfWork>(Work);
            }
            Coordinator = new OperatorShutdownCoordinator(new IdleDrain(), Lifetime,
                Options.Create(new OperatorSettings { ShutdownDrainSeconds = 0 }),
                NullLogger<OperatorShutdownCoordinator>.Instance,
                services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new FakeTimeProvider(Now));
        }
    }

    private sealed class FakeStore : IOperatorShutdownStore
    {
        public List<StartingSession> Sessions { get; } = [];
        public List<DispatchedLaunch> Launches { get; } = [];
        public List<AgentTaskEvent> Events { get; } = [];
        public int Count { get; set; }
        public bool Fail { get; set; }
        public List<Guid>? AskedCountFor { get; private set; }
        public Guid[]? AskedLaunchesFor { get; private set; }

        public Task<List<Guid>> ListStartingSessionIdsAsync(CancellationToken ct) =>
            Fail ? throw new InvalidOperationException("down") : Task.FromResult(Sessions.Select(s => s.Id).ToList());

        public Task<int> CountDispatchedSessionsAsync(List<Guid> sessionIds, CancellationToken ct)
        {
            AskedCountFor = sessionIds;
            return Task.FromResult(Count);
        }

        public Task<List<StartingSession>> ListStartingSessionsAsync(CancellationToken ct) => Task.FromResult(Sessions.ToList());

        public Task<List<DispatchedLaunch>> ListDispatchedLaunchesAsync(Guid[] sessionIds, CancellationToken ct)
        {
            AskedLaunchesFor = sessionIds;
            return Task.FromResult(Launches.Where(l => sessionIds.Contains(l.SessionId)).ToList());
        }

        public void AddEvent(AgentTaskEvent taskEvent) => Events.Add(taskEvent);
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
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();
    }

    private sealed class IdleDrain : ILaunchDrain
    {
        public Task WaitForIdleAsync(TimeSpan timeout, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StopLifetime : IHostApplicationLifetime
    {
        public int Stops { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stops++;
    }
}
