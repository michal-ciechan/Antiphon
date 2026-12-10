using System.Data.Common;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.TestHelpers.WallRerouteFixture;

namespace Antiphon.Tests.Application;

// Injected SQLSTATE on the pre-claim FOR UPDATE. Real Postgres stores the retry row.
// The clock is the grant clock; the test never sleeps the 5-second product backoff.
[Category("Integration")]
public class AdmissionClass53RetryTests
{
    [Test]
    public async Task Postgres_53300_retries_then_admits() => await RetryThenAdmitAsync("53300");

    [Test]
    public async Task Postgres_53400_retries_then_admits() => await RetryThenAdmitAsync("53400");

    [Test]
    public async Task Postgres_53300_surfaces_after_three_attempts() => await SurfacesAfterThreeAsync("53300");

    [Test]
    public async Task Postgres_53400_surfaces_after_three_attempts() => await SurfacesAfterThreeAsync("53400");

    [Test]
    public async Task Postgres_23505_fails_on_the_first_fault() => await FailsOnFirstFaultAsync("23505");

    [Test]
    public async Task Postgres_53200_fails_on_the_first_fault() => await FailsOnFirstFaultAsync("53200");

    [Test]
    public async Task Postgres_08006_still_retries_once() => await RetriesOnceAsync("08006");

    [Test]
    [Arguments("55P03")]
    [Arguments("40P01")]
    [Arguments("40001")]
    [Arguments("57014")]
    [Arguments("57P01")]
    [Arguments("57P02")]
    [Arguments("57P03")]
    public async Task Named_lock_state_still_retries_once(string sqlState) => await RetriesOnceAsync(sqlState);

    [Test]
    public async Task Timeout_exception_still_retries_once()
    {
        await using var arranged = await AdmissionCase.OpenAsync();
        var fault = new Class53Fault(arranged.Task.Id, timeout: true);
        await arranged.TickAsync(fault);
        fault.ClaimAttempts.ShouldBe(1);
        var retry = await arranged.RetryAsync();
        retry.Attempts.ShouldBe(1);
        retry.TerminalReason.ShouldBeNull();
        (await arranged.StoredAsync()).Status.ShouldBe(AgentTaskStatus.Queued);
    }

    [Test]
    public async Task Postgres_53300_after_claim_commit_is_not_retried()
    {
        await using var arranged = await AdmissionCase.OpenAsync();
        // A live warm session is reused and returns before the post-claim attachment read.
        await arranged.DeclineWarmReuseAsync();
        var fault = new Class53Fault(arranged.Task.Id, "53300", afterCommit: true);
        await arranged.TickAsync(fault);
        fault.Throws.ShouldBe(1);
        fault.ClaimLockSeen.ShouldBeTrue();
        fault.RetryInserts.ShouldBe(0);
        var stored = await arranged.StoredAsync();
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched);
        var sessionId = stored.AgentSessionId.ShouldNotBeNull();

        await arranged.TickAsync(interceptor: null);
        var again = await arranged.StoredAsync();
        again.Status.ShouldBe(AgentTaskStatus.Dispatched);
        again.AgentSessionId.ShouldBe(sessionId);
        (await arranged.RetryCountAsync()).ShouldBe(0);
    }

    private static async Task RetryThenAdmitAsync(string sqlState)
    {
        await using var arranged = await AdmissionCase.OpenAsync();
        var fault = new Class53Fault(arranged.Task.Id, sqlState);
        await arranged.TickAsync(fault);
        fault.ClaimAttempts.ShouldBe(1);
        var retry = await arranged.RetryAsync();
        retry.Attempts.ShouldBe(1);
        retry.TerminalReason.ShouldBeNull();
        (await arranged.StoredAsync()).Status.ShouldBe(AgentTaskStatus.Queued);

        await arranged.TickAsync(fault);
        fault.ClaimAttempts.ShouldBe(1);
        (await arranged.RetryAsync()).Attempts.ShouldBe(1);

        fault.Armed = false;
        var due = retry.NextAttemptAt - arranged.Time.GetUtcNow().UtcDateTime;
        if (due > TimeSpan.Zero)
            arranged.Time.Advance(due);
        await arranged.TickAsync(fault);
        (await arranged.StoredAsync()).Status.ShouldBe(AgentTaskStatus.Dispatched);
    }

    private static async Task SurfacesAfterThreeAsync(string sqlState)
    {
        await using var arranged = await AdmissionCase.OpenAsync();
        var fault = new Class53Fault(arranged.Task.Id, sqlState);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await arranged.TickAsync(fault);
            var retry = await arranged.RetryAsync();
            retry.Attempts.ShouldBe(attempt);
            if (attempt < 3)
            {
                retry.TerminalReason.ShouldBeNull();
                (await arranged.StoredAsync()).Status.ShouldBe(AgentTaskStatus.Queued);
                arranged.Time.Advance(TimeSpan.FromSeconds(5 * attempt));
            }
        }

        var failed = await arranged.StoredAsync();
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason.ShouldNotBeNull().ShouldContain("3 attempts");
    }

    private static async Task FailsOnFirstFaultAsync(string sqlState)
    {
        await using var arranged = await AdmissionCase.OpenAsync();
        var fault = new Class53Fault(arranged.Task.Id, sqlState);
        await arranged.TickAsync(fault);
        fault.ClaimAttempts.ShouldBe(1);
        var retry = await arranged.RetryAsync();
        retry.Attempts.ShouldBe(0);
        retry.TerminalReason.ShouldNotBeNull().ShouldContain(sqlState);
        (await arranged.StoredAsync()).Status.ShouldBe(AgentTaskStatus.Failed);
    }

    private static async Task RetriesOnceAsync(string sqlState)
    {
        await using var arranged = await AdmissionCase.OpenAsync();
        var fault = new Class53Fault(arranged.Task.Id, sqlState);
        await arranged.TickAsync(fault);
        fault.ClaimAttempts.ShouldBe(1);
        var retry = await arranged.RetryAsync();
        retry.Attempts.ShouldBe(1);
        retry.TerminalReason.ShouldBeNull();
        (await arranged.StoredAsync()).Status.ShouldBe(AgentTaskStatus.Queued);
    }

    private sealed class AdmissionCase : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private readonly TempWorkspace _workspace;
        private readonly ServiceProvider _grants;

        private AdmissionCase(IsolatedTestSchema schema, TempWorkspace workspace, ServiceProvider grants,
            FakeTimeProvider time, AgentTask task)
        {
            _schema = schema;
            _workspace = workspace;
            _grants = grants;
            Time = time;
            Task = task;
        }

        public FakeTimeProvider Time { get; }
        public AgentTask Task { get; }

        public static async Task<AdmissionCase> OpenAsync()
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var workspace = new TempWorkspace();
            var task = await SeedQueuedOpusAsync(schema, workspace.Path);
            var (service, time, grants) = CapacityRecoveryTestSupport.CreateService(schema);
            var opened = new AdmissionCase(schema, workspace, grants, time, task);
            await service.EnsureWaitAsync(CapacityRecoveryTestSupport.Registration(
                $"task:{task.Id:N}", CapacityWaitConsumerKind.QueuedTask, taskId: task.Id,
                holdAlreadyCleared: true), CancellationToken.None);
            (await service.GrantReadyAsync(CancellationToken.None)).ShouldBe(1);
            return opened;
        }

        public async Task DeclineWarmReuseAsync()
        {
            await using var db = CreateContext(_schema);
            await db.AgentTasks.Where(t => t.Id == Task.Id).ExecuteUpdateAsync(s =>
                s.SetProperty(t => t.LaunchEnvOverrideJson, "{\"ANTIPHON_CLASS53\":\"spawn\"}"));
        }

        public async Task TickAsync(IInterceptor? interceptor)
        {
            if (interceptor is Class53Fault fault)
                fault.PrepareTick();
            await using var provider = CreateDispatcherProvider(interceptor);
            await using var scope = provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(CancellationToken.None);
        }

        public async Task<AgentTaskAdmissionRetry> RetryAsync()
        {
            await using var db = CreateContext(_schema);
            return await db.AgentTaskAdmissionRetries.AsNoTracking().SingleAsync(r => r.TaskId == Task.Id);
        }

        public async Task<int> RetryCountAsync()
        {
            await using var db = CreateContext(_schema);
            return await db.AgentTaskAdmissionRetries.CountAsync(r => r.TaskId == Task.Id);
        }

        public async Task<AgentTask> StoredAsync()
        {
            await using var db = CreateContext(_schema);
            return await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == Task.Id);
        }

        public async ValueTask DisposeAsync()
        {
            await _grants.DisposeAsync();
            _workspace.Dispose();
            await _schema.DisposeAsync();
        }

        private ServiceProvider CreateDispatcherProvider(IInterceptor? interceptor) =>
            CapacityRecoveryTaskTests.CreateDispatcherProvider(_schema.ConnectionString, interceptor, Time,
                configure: services => services.AddSingleton(Options.Create(new SupervisionSettings
                {
                    CapacityRecovery = new CapacityRecoverySettings
                    {
                        Enabled = true,
                        AdmissionIntervalSeconds = 60,
                        JitterSeconds = 0,
                        MaxEpisodeAttempts = 3,
                    },
                })));
    }

    private sealed class Class53Fault : DbCommandInterceptor
    {
        private readonly Guid _taskId;
        private readonly string? _sqlState;
        private readonly bool _timeout;
        private readonly bool _afterCommit;
        private bool _thrownThisTick;

        public Class53Fault(Guid taskId, string? sqlState = null, bool timeout = false, bool afterCommit = false)
        {
            _taskId = taskId;
            _sqlState = sqlState;
            _timeout = timeout;
            _afterCommit = afterCommit;
        }

        public bool Armed { get; set; } = true;
        public int ClaimAttempts { get; private set; }
        public int Throws { get; private set; }
        public int RetryInserts { get; private set; }
        public bool ClaimLockSeen { get; private set; }

        public void PrepareTick() => _thrownThisTick = false;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        private void Observe(DbCommand command)
        {
            if (command.CommandText.Contains("INSERT INTO \"AgentTaskAdmissionRetries\""))
                RetryInserts++;
            if (IsClaim(command))
            {
                ClaimLockSeen = true;
                if (!_afterCommit && Armed && !_thrownThisTick)
                {
                    _thrownThisTick = true;
                    ClaimAttempts++;
                    if (_timeout)
                        throw new TimeoutException("injected-timeout");
                    throw new PostgresException("injected", "ERROR", "ERROR", _sqlState!);
                }

                return;
            }

            if (_afterCommit && ClaimLockSeen && Throws == 0
                && command.CommandText.Contains("AgentBundleAttachments"))
            {
                Throws++;
                throw new PostgresException("injected", "ERROR", "ERROR", _sqlState ?? "53300");
            }
        }

        private bool IsClaim(DbCommand command) =>
            command.Transaction is not null
            && command.CommandText.Contains("FOR UPDATE")
            && command.CommandText.Contains("\"ConcurrencyToken\"")
            && command.CommandText.Contains("\"Status\"")
            && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, _taskId));
    }

    private static async Task<AgentTask> SeedQueuedOpusAsync(IsolatedTestSchema schema, string directory)
    {
        var (agentId, _) = await ModelAvailabilityDispatcherTests.SeedWarmAgentAsync(
            schema.ConnectionString, directory, level: AgentModelLevel.High);
        return await ModelAvailabilityDispatcherTests.SeedQueuedTaskAsync(
            schema.ConnectionString, directory, agentId, AgentModelLevel.High, "capacity dispatch");
    }
}
