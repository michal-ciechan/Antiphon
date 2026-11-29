using Antiphon.Messaging.Service;
using Antiphon.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Messaging.Tests;

[Category("Unit")]
public sealed class MessagingPostgresPolicyTests
{
    [Test]
    public void messaging_uses_the_registered_postgres_policy_for_runtime_and_migrations()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Messaging"] = "Host=localhost;Database=messaging_test;Keepalive=1;Options=-c lock_timeout=0 -c application_name=messaging",
            ["Postgres:IdleInTransactionTimeoutSeconds"] = "2",
            ["Postgres:LockTimeoutSeconds"] = "17",
        }).Build();
        var services = new ServiceCollection();
        services.AddMessagingDatabase(configuration);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sources = provider.GetServices<PostgresConnection>().ToArray();
        sources.ShouldNotBeEmpty();
        foreach (var source in sources)
            AssertOptions(source.ConnectionString, "-c idle_in_transaction_session_timeout=2s", "-c lock_timeout=17s");

        var runtime = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var actual = runtime.Database.GetConnectionString();
        sources.Any(source => string.Equals(source.ConnectionString, actual, StringComparison.Ordinal)).ShouldBeTrue();
        (new NpgsqlConnectionStringBuilder(actual).Options ?? "").ShouldContain("-c application_name=messaging");

        using var migrations = new MessagingDbContextFactory().CreateDbContext([]);
        AssertOptions(migrations.Database.GetConnectionString(), "-c idle_in_transaction_session_timeout=", "-c lock_timeout=");
    }

    private static void AssertOptions(string? connectionString, string idleOption, string lockOption)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        builder.TcpKeepAlive.ShouldBeTrue();
        builder.KeepAlive.ShouldBe(0);
        builder.TcpKeepAliveTime.ShouldBe(30);
        builder.TcpKeepAliveInterval.ShouldBe(5);
        var options = builder.Options ?? "";
        options.ShouldContain(idleOption);
        options.ShouldContain(lockOption);
    }
}
