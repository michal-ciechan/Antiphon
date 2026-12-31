using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Hangfire;
using Hangfire.AspNetCore;
using Hangfire.Common;
using Hangfire.Server;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[NotInParallel] // CreateStorage configures Hangfire's process-wide storage.
public sealed class HangfireJsonCompatibilityTests
{
    [Test]
    public void Hangfire_uses_patched_JsonNet()
    {
        var file = FileVersionInfo.GetVersionInfo(typeof(Newtonsoft.Json.JsonConvert).Assembly.Location);
        new Version(file.FileMajorPart, file.FileMinorPart, file.FileBuildPart)
            .ShouldBeGreaterThanOrEqualTo(new Version(13, 0, 4));
    }

    [Test]
    public async Task Stored_jobs_run_across_upgrade_and_rollback()
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var storage = HangfireConfiguration.CreateStorage(new HangfireSettings
        {
            Storage = HangfireSettings.PostgreSqlStorageName,
            SchemaName = "hangfire_card2900"
        }, database.ConnectionString);

        var client = new BackgroundJobClient(storage);
        var reconcile = client.Enqueue<RunnerSlotReconcileJob>(job => job.ExecuteAsync(CancellationToken.None));
        var retire = client.Enqueue<RunnerRetireJob>(job => job.RunAsync(CancellationToken.None));
        // Production jobs take only CancellationToken. Also exercise typed arguments on the same storage path.
        var when = new DateTime(2026, 12, 30, 23, 58, 59, 123, DateTimeKind.Utc);
        var typed = client.Enqueue(() => ReadArguments(when, AgentTaskRole.Review, null));

        await using var db = new NpgsqlConnection(database.ConnectionString);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT jsonb_agg(jsonb_build_array(invocationdata, arguments) ORDER BY id)::text
            FROM hangfire_card2900.job
            """, db);
        Console.WriteLine(await command.ExecuteScalarAsync());

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ISessionRunnerDirectory, ConcurrencyRunnerDirectory>()
            .AddScoped(_ => database.CreateDbContext())
            .AddScoped<IRunnerSlotStore, RunnerSlotStore>()
            .AddScoped<IRunnerRetireStore, RunnerRetireStore>()
            .AddScoped<IUnitOfWork, EfUnitOfWork>()
            .BuildServiceProvider();
        var performer = new BackgroundJobPerformer(new JobFilterAttributeFilterProvider(),
            new AspNetCoreJobActivator(services.GetRequiredService<IServiceScopeFactory>()));
        using var reader = storage.GetConnection();

        object Perform(string id)
        {
            var data = reader.GetJobData(id);
            data.LoadException.ShouldBeNull();
            var job = new BackgroundJob(id, data.Job, data.CreatedAt);
            return performer.Perform(new PerformContext(storage, reader, job, new JobCancellationToken(false)));
        }

        Perform(reconcile).ShouldBe(0);
        Perform(retire).ShouldBe(0);
        Perform(typed).ShouldBe((when, AgentTaskRole.Review, (string?)null));
    }

    public static (DateTime, AgentTaskRole, string?) ReadArguments(DateTime when, AgentTaskRole role, string? note) =>
        (when, role, note);
}
