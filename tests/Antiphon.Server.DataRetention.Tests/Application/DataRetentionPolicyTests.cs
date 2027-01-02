using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class DataRetentionPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public void C2896_Task_deletion_defaults_to_off() =>
        new RetentionSettings().TaskRetentionDays.ShouldBe(0);

    [Test]
    [Arguments("server/appsettings.json")]
    [Arguments("appsettings.json.example")]
    public void C2896_Shipped_task_window_is_zero(string path)
    {
        var config = new ConfigurationBuilder().SetBasePath(DockerStackDocuments.RepoRoot)
            .AddJsonFile(path).Build();
        config.GetValue<int?>("Retention:TaskRetentionDays").ShouldBe(0);
        config.GetSection("Retention").Get<RetentionSettings>()!.TaskRetentionMode.ShouldBe(TaskRetentionMode.Off);
    }

    [Test]
    public void C2896_Task_retention_mode_defaults_to_off_with_a_30_day_wait()
    {
        var settings = new RetentionSettings();
        settings.TaskRetentionMode.ShouldBe(TaskRetentionMode.Off);
        settings.TaskRetentionGraceDays.ShouldBe(30);
        settings.TaskRetentionSweepSeconds.ShouldBe(120);
        settings.TaskRetentionCommandSeconds.ShouldBe(300);
        settings.TaskRetentionLockTimeoutMilliseconds.ShouldBe(500);
        settings.TaskRetentionTransactionSeconds.ShouldBe(10);
        settings.TaskRetentionDeleteBatchTasks.ShouldBe(50);
        settings.TaskRetentionMaxTreeRows.ShouldBe(20_000);
        settings.TaskRetentionMaxTreeBytes.ShouldBe(16L * 1024 * 1024);
        settings.TaskRetentionMaxBatchBytes.ShouldBe(8L * 1024 * 1024);
        settings.TaskRetentionArchiveDays.ShouldBe(365);
    }

    [Test]
    [Arguments(TaskRetentionMode.Off, true)]
    [Arguments(TaskRetentionMode.DryRun, true)]
    [Arguments(TaskRetentionMode.Mark, true)]
    [Arguments(TaskRetentionMode.Delete, true)]
    public void C2896_Every_mode_is_accepted_since_restore_exists(TaskRetentionMode mode, bool valid)
    {
        var result = new RetentionSettingsValidator().Validate(null, new RetentionSettings { TaskRetentionMode = mode });
        result.Succeeded.ShouldBe(valid);
        if (!valid)
            result.FailureMessage.ShouldContain("CARD-2896");
    }

    [Test]
    public void C2896_A_mode_number_that_names_no_mode_is_refused() =>
        new RetentionSettingsValidator().Validate(null, new RetentionSettings { TaskRetentionMode = (TaskRetentionMode)7 })
            .FailureMessage.ShouldContain("TaskRetentionMode=7 is not a mode");

    [Test]
    public void C2896_A_negative_wait_is_refused() =>
        new RetentionSettingsValidator().Validate(null, new RetentionSettings { TaskRetentionGraceDays = -1 }).Failed.ShouldBeTrue();

    [Test]
    public void C2896_The_mode_binds_by_name_and_applies_live()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Retention:TaskRetentionMode"] = "DryRun", ["Retention:TaskRetentionGraceDays"] = "45",
        }).Build();
        var settings = config.GetSection("Retention").Get<RetentionSettings>()!;
        settings.TaskRetentionMode.ShouldBe(TaskRetentionMode.DryRun);
        settings.TaskRetentionGraceDays.ShouldBe(45);
        SettingKeys.IsLive("Retention:TaskRetentionMode").ShouldBeTrue();
        SettingKeys.IsLive("Retention:TaskRetentionDays").ShouldBeTrue();
        SettingKeys.IsLive("Retention:SweepHours").ShouldBeFalse("the sweep timer is built once");
    }

    [Test]
    [Arguments(0, TaskRetentionMode.Delete)]
    [Arguments(30, TaskRetentionMode.Mark)]
    [Arguments(30, TaskRetentionMode.Delete)]
    public async Task C2896_Startup_warns_once_only_for_a_positive_task_window_in_mode_delete(int days, TaskRetentionMode mode)
    {
        // Observe startup independently of the timer and any individual sweep.
        var settings = new RetentionSettings { TaskRetentionDays = days, TaskRetentionMode = mode, SweepHours = 0 };
        var logger = new ListLogger<DataRetentionHostedService>();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var host = new DataRetentionHostedService(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(settings), logger);
        await host.StartAsync(default);
        // With the timer disabled, ExecuteAsync returns after logging. StopAsync can cancel it before it starts.
        await host.ExecuteTask!;
        await host.StopAsync(default);

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        if (days == 0 || mode != TaskRetentionMode.Delete)
            warnings.ShouldBeEmpty();
        else
            warnings.ShouldHaveSingleItem().Message.ShouldContain("CARD-2896");
    }

    [Test]
    public async Task A_zero_session_window_skips_sessions()
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var store = new DisabledWindowStore(work);
        var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Stopped, LastSeenAt = Now.AddDays(-100) };
        store.Sessions.Insert(session);

        var result = await CreateService(store, work).RunOnceAsync(CancellationToken.None);

        result.Passes!.Single(p => p.Pass == "Sessions").Status.ShouldBe(DataRetentionPassStatus.Skipped);
        result.Sessions.ShouldBe(0);
        store.Sessions.Snapshot().ShouldHaveSingleItem().Id.ShouldBe(session.Id);
    }

    [Test]
    public async Task A_zero_task_window_skips_tasks()
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var store = new DisabledWindowStore(work);
        var id = Guid.NewGuid();
        store.Tasks.Insert(new AgentTask
        {
            Id = id, RootTaskId = id, Status = AgentTaskStatus.Succeeded,
            CreatedAt = Now.AddDays(-200), CompletedAt = Now.AddDays(-200),
        });

        var service = CreateService(store, work);
        // The store throws on every task retention call: a zero window must not reach it.
        (await service.RunTaskMarkPassAsync(default)).Written.ShouldBe(0);
        (await service.RunTaskDeletePassAsync(default)).Batches.ShouldBe(0);
        var result = await service.RunOnceAsync(CancellationToken.None);

        result.Passes!.Single(p => p.Pass == "TaskMarks").Status.ShouldBe(DataRetentionPassStatus.Skipped);
        result.Passes!.Single(p => p.Pass == "TaskDeletes").Status.ShouldBe(DataRetentionPassStatus.Skipped);
        result.Tasks.ShouldBe(0);
        store.Tasks.Snapshot().ShouldHaveSingleItem().Id.ShouldBe(id);
    }

    private static DataRetentionService CreateService(DisabledWindowStore store, InMemoryUnitOfWork work) =>
        new(store, work, Options.Create(new RetentionSettings
        {
            SessionRetentionDays = 0, TaskRetentionDays = 0, TranscriptRetentionDays = 0,
            QueuedMessageRetentionDays = 0, ChannelInboundPayloadGraceHours = 0,
            SubscriptionUsageRetentionDays = 0, WorktreeResidueHeldRowRetentionDays = 0, DuplicateQueueRowSessionsPerSweep = 0,
        }), Options.Create(new AuditSettings { RetentionDays = 0 }), new FakeTimeProvider(Now),
            NullLogger<DataRetentionService>.Instance, null!);

    private sealed class DisabledWindowStore(InMemoryUnitOfWork work) : IDataRetentionStore
    {
        public InMemoryRows<AgentSession> Sessions { get; } = work.Database.Table(new InMemoryRows<AgentSession>(s => s.Id), s => s.Id);
        public InMemoryRows<AgentTask> Tasks { get; } = work.Database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);

        public Task<List<WorkerArchiveRow>> SweepWorkersAsync(DateTime now, bool execute, int batchSize, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> BackfillWorkerTaskEndsAsync(CancellationToken ct) => Task.FromResult(0);
        public Task<int> RetainConfirmedPublicationIdentitiesAsync(CancellationToken ct) => Task.FromResult(0);
        public Task<int> DeleteTerminalCompactionRecoveriesAsync(DateTime cutoff, CheckCompactionRecoveryState[] unresolved, CancellationToken ct) => Task.FromResult(0);
        public Task<List<TaskRetentionReference>> ReadTaskRetentionRestrictHoldsAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TaskRetentionReference>> ReadTaskRetentionReferencesForAsync(IReadOnlyCollection<Guid> targets, DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<TaskRetentionDeleteBatchResult> DeleteTaskRetentionBatchAsync(TaskRetentionDeleteBatch batch, Func<TaskRetentionFreshBatch, CancellationToken, Task<IReadOnlyDictionary<Guid, TaskRetentionRefusal>>> check, CancellationToken ct) => throw new NotSupportedException();
        public Task SetTaskRetentionDeleteRefusalAsync(Guid root, string refusal, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadTaskRetentionMembersAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct) => throw new NotSupportedException();
        public Task<TaskRetentionStatistics> EnsureTaskRetentionStatisticsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<List<string>> ReadTaskRetentionUnplannedCascadesAsync(CancellationToken ct) => throw new NotSupportedException();
        public bool IsTaskRetentionConnectionFault(Exception error) => throw new NotSupportedException();
        public Task<List<TaskRetentionCommittedRoot>> ReadTaskRetentionCommittedRootsAsync(IReadOnlyCollection<Guid> roots, DateTime archivedAt, CancellationToken ct) => throw new NotSupportedException();
        public Task<TaskRetentionRestoreResult> RestoreTaskRetentionArchiveAsync(TaskRetentionRestoreRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TaskRetentionArchiveSummary>> ListTaskRetentionArchivesAsync(Guid? root, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadTaskRetentionRestoredRootsAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TaskRetentionArchiveSummary>> ReadExpiredTaskRetentionArchivesAsync(DateTime before, DateTime restoredBefore, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteTaskRetentionArchivesAsync(IReadOnlyCollection<Guid> ids, DateTime before, DateTime restoredBefore, CancellationToken ct) => throw new NotSupportedException();
        public IDisposable UseTaskRetentionCommandTimeout(int seconds) => throw new NotSupportedException();
        public Task<List<RetentionInboundCandidate>> ReadInboundPageAsync(long cursor, int pageSize, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionQueuedMessage?> FindQueueOwnerAsync(Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TranscriptEntry>> ReadPromptPageAsync(Guid sessionId, long sequence, int pageSize, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> ClearInboundEnvelopeAsync(Guid id, Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadSessionCandidatesAsync(DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteEligibleSessionAsync(Guid sessionId, DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadTranscriptCandidatesAsync(DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteEligibleTranscriptAsync(Guid sessionId, DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadQueueSessionCandidatesAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteEligibleQueueRowsAsync(Guid sessionId, DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteResolvedModalEpisodesAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public IDisposable UseCommandTimeout(TimeSpan timeout) => throw new NotSupportedException();
        public Task<List<TaskRetentionReference>> ReadTaskRetentionReferencesAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public string TaskReferenceInventoryVersion => throw new NotSupportedException();
        public Task<List<TaskRetentionTree>> ReadTaskRetentionTreesAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, Guid>> ReadTaskRootsAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadEligibleTaskRootsAsync(List<Guid> roots, DateTime cutoff, HashSet<Guid> outboundTaskIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TaskRetentionTreeFacts>> ReadTaskRetentionTreeFactsAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TaskRetentionMark>> ReadTaskRetentionMarksAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task WriteTaskRetentionMarksAsync(IReadOnlyCollection<TaskRetentionMark> marks, IReadOnlyCollection<Guid> removals, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteUsageSamplesAsync(DateTime cutoff, int size, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteQuotaObservationsAsync(DateTime cutoff, int size, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteResidueCandidatesAsync(DateTime cutoff, int size, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<string>> ReadPersistentSessionIdsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<List<DuplicateQueueCandidate>> ReadDuplicateQueueCandidatesAsync(IReadOnlyCollection<Guid> skip, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<long?> ReadLastSequenceAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<DuplicateQueueRows> ReadDuplicateQueueRowsAsync(Guid sessionId, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteDuplicateQueueRowsAsync(Guid sessionId, IReadOnlyCollection<DuplicateQueueCopy> copies, CancellationToken ct) => throw new NotSupportedException();
        public Task ReportDuplicateQueueRowsAsync(Guid sessionId, int rows, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkDuplicateQueueRowsCleanAsync(Guid sessionId, long cleanThroughSequence, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadOutboundSourceTaskIdsAsync(CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<ChannelOutboundDelivery> StreamProtectedDeliveries() => throw new NotSupportedException();
    }
}
