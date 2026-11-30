using System.Runtime.ExceptionServices;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class SessionRuntimeActionDiscoveryTests
{
    [Test]
    public async Task Idle_discovery_runs_its_backstop_without_canceling_the_signal_wait()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE SessionRuntimeActions (AgentSessionId TEXT, DueAt TEXT)";
            await create.ExecuteNonQueryAsync();
        }

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
        await using var provider = services.BuildServiceProvider();
        var scopes = new CountingScopeFactory(provider.GetRequiredService<IServiceScopeFactory>());
        var time = new FakeTimeProvider();
        var coordinator = new SessionRuntimeActionCoordinator(scopes, time,
            NullLogger<SessionRuntimeActionCoordinator>.Instance);
        using var stop = new CancellationTokenSource();
        var recording = new AsyncLocal<bool>();
        int throws = 0;
        EventHandler<FirstChanceExceptionEventArgs> observe = (_, args) =>
        {
            if (recording.Value && args.Exception is OperationCanceledException)
                Interlocked.Increment(ref throws);
        };
        AppDomain.CurrentDomain.FirstChanceException += observe;
        recording.Value = true;
        var run = coordinator.RunAsync(stop.Token);
        try
        {
            for (int step = 0; scopes.Created < 4 && step < 100; step++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(10);
            }
            scopes.Created.ShouldBeGreaterThanOrEqualTo(4, "the idle worker still executes its discovery query");
            Volatile.Read(ref throws).ShouldBe(0, "the backstop and a pending signal can coexist");
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= observe;
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private sealed class CountingScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _created;
        public int Created => Volatile.Read(ref _created);

        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref _created);
            return inner.CreateScope();
        }
    }
}
