using Antiphon.Postgres;
using Antiphon.Server.Composition;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed partial class PostgresSnapshotWatchdogTests
{
    [Test]
    [Arguments(false, "", false)]
    [Arguments(true, "", false)]
    [Arguments(true, "offline-test-backups", true)]
    public void Host_registers_the_watchdog_only_with_an_explicit_backup_directory(bool set, string value, bool expected)
    {
        const string key = "PostgresSnapshotWatchdog:BackupDirectory";
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        if (set)
            builder.Configuration[key] = value;
        else
            builder.Configuration[key].ShouldBeNull();

        builder.AddAntiphonHost(null, new PostgresConnectionSettings());

        builder.Services.Any(registration => registration.ServiceType == typeof(IHostedService) &&
            registration.ImplementationType?.Name == "PostgresSnapshotWatchdog")
            .ShouldBe(expected);
    }
}
