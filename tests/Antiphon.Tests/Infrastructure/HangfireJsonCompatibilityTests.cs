using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Hangfire;
using Hangfire.AspNetCore;
using Hangfire.Common;
using Hangfire.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[NotInParallel] // CreateStorage configures Hangfire's process-wide storage.
public sealed class HangfireJsonCompatibilityTests
{
    // PostgreSQL job.invocationdata and job.arguments captured with Hangfire.Core 1.8.25,
    // Hangfire.PostgreSql 1.21.1 and Json.NET 11.0.1. Keep the assembly-qualified names
    // and nested JSON strings independent of the serializer running this test.
    private const string StoredJobs = """
        [
          [
            {
              "Type": "Antiphon.Server.Infrastructure.Agents.SessionRunner.RunnerSlotReconcileJob, Antiphon.Server, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
              "Method": "ExecuteAsync",
              "Arguments": "[null]",
              "ParameterTypes": "[\"System.Threading.CancellationToken, System.Private.CoreLib, Version=9.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e\"]"
            },
            [
              null
            ]
          ],
          [
            {
              "Type": "Antiphon.Server.Infrastructure.Agents.SessionRunner.RunnerRetireJob, Antiphon.Server, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
              "Method": "RunAsync",
              "Arguments": "[null]",
              "ParameterTypes": "[\"System.Threading.CancellationToken, System.Private.CoreLib, Version=9.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e\"]"
            },
            [
              null
            ]
          ],
          [
            {
              "Type": "Antiphon.Tests.Infrastructure.HangfireJsonCompatibilityTests, Antiphon.Tests, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
              "Method": "ReadArguments",
              "Arguments": "[\"2026-12-30T23:58:59.1230000Z\",\"3\",null]",
              "ParameterTypes": "[\"System.DateTime, System.Private.CoreLib, Version=9.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e\",\"Antiphon.Server.Domain.Enums.AgentTaskRole, Antiphon.Server.Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null\",\"System.String, System.Private.CoreLib, Version=9.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e\"]"
            },
            [
              "2026-12-30T23:58:59.1230000Z",
              "3",
              null
            ]
          ]
        ]
        """;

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
        client.Enqueue<RunnerSlotReconcileJob>(job => job.ExecuteAsync(CancellationToken.None));
        client.Enqueue<RunnerRetireJob>(job => job.RunAsync(CancellationToken.None));
        // Production jobs take only CancellationToken. Also exercise typed arguments on the same storage path.
        var when = new DateTime(2026, 12, 30, 23, 58, 59, 123, DateTimeKind.Utc);
        client.Enqueue(() => ReadArguments(when, AgentTaskRole.Review, null));

        await using var db = new NpgsqlConnection(database.ConnectionString);
        await db.OpenAsync();
        // Rollback requires the complete JSONB values the old performer consumed.
        await using var writes = new NpgsqlCommand("""
            SELECT jsonb_agg(jsonb_build_array(invocationdata, arguments) ORDER BY id) = @jobs::jsonb
            FROM hangfire_card2900.job
            """, db);
        writes.Parameters.AddWithValue("jobs", StoredJobs);
        (await writes.ExecuteScalarAsync()).ShouldBe(true);

        // Replay the independent capture, including both copies of the arguments.
        await using var replay = new NpgsqlCommand("""
            WITH inserted AS (
                INSERT INTO hangfire_card2900.job (invocationdata, arguments, createdat, statename)
                SELECT item->0, item->1, NOW() AT TIME ZONE 'UTC', 'Enqueued'
                FROM jsonb_array_elements(@jobs::jsonb) WITH ORDINALITY AS jobs(item, position)
                ORDER BY position
                RETURNING id
            )
            SELECT array_agg(id::text ORDER BY id) FROM inserted
            """, db);
        replay.Parameters.AddWithValue("jobs", StoredJobs);
        var ids = (await replay.ExecuteScalarAsync()).ShouldBeOfType<string[]>();
        ids.Length.ShouldBe(3);

        var clock = new FakeTimeProvider(new DateTimeOffset(when));
        await using var state = database.CreateDbContext();
        state.SessionRunnerStates.Add(new SessionRunnerState
        {
            RunnerId = "runner-a", Draining = true, RetireWhenIdle = true,
            DrainedAt = clock.GetUtcNow().AddDays(-1)
        });
        await state.SaveChangesAsync();
        state.ChangeTracker.Clear();

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<ISessionRunnerDirectory, ConcurrencyRunnerDirectory>()
            .AddScoped(_ => database.CreateDbContext())
            .AddScoped<IRunnerSlotStore, RunnerSlotStore>()
            .AddScoped<IRunnerRetireStore, RunnerRetireStore>()
            .AddScoped<IUnitOfWork, EfUnitOfWork>()
            .BuildServiceProvider();
        var performer = new BackgroundJobPerformer(new JobFilterAttributeFilterProvider(),
            new AspNetCoreJobActivator(services.GetRequiredService<IServiceScopeFactory>()));
        using var reader = storage.GetConnection();

        object Perform(string id, Type expectedType)
        {
            var data = reader.GetJobData(id);
            data.LoadException.ShouldBeNull();
            data.Job.Type.ShouldBe(expectedType);
            var job = new BackgroundJob(id, data.Job, data.CreatedAt);
            return performer.Perform(new PerformContext(storage, reader, job, new JobCancellationToken(false)));
        }

        Perform(ids[0], typeof(RunnerSlotReconcileJob)).ShouldBe(0);
        Perform(ids[1], typeof(RunnerRetireJob)).ShouldBe(0);
        (await state.SessionRunnerStates.SingleAsync(r => r.RunnerId == "runner-a"))
            .IdleObservedAt.ShouldBe(clock.GetUtcNow());
        Perform(ids[2], typeof(HangfireJsonCompatibilityTests)).ShouldBe((when, AgentTaskRole.Review, (string?)null));
    }

    public static (DateTime, AgentTaskRole, string?) ReadArguments(DateTime when, AgentTaskRole role, string? note) =>
        (when, role, note);
}
