using System.Globalization;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>CARD-2737. The running test server carries <see cref="TestDbServerSettings.Tuned"/>.</summary>
[Category("Integration")]
public sealed class TestDbServerSettingsTests
{
    [Test]
    public async Task Server_keeps_nothing_durable_and_takes_the_connection_ceiling()
    {
        var ready = await TestDbFixture.Lifecycle.EnsureReadyAsync();
        await using var connection = new NpgsqlConnection(ready.MaintenanceConnectionString);
        await connection.OpenAsync();
        foreach (var (name, expected) in new[]
                 {
                     ("fsync", "off"),
                     ("synchronous_commit", "off"),
                     ("full_page_writes", "off"),
                     ("max_connections", TestDbServerSettings.MaxConnections.ToString(CultureInfo.InvariantCulture)),
                 })
        {
            await using var show = new NpgsqlCommand("SHOW " + name, connection);
            ((string?)await show.ExecuteScalarAsync()).ShouldBe(expected, name);
        }
    }
}
