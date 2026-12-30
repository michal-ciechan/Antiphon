using System.Data;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1677 / CARD-1804 / CARD-1812 tick-lock and run bookkeeping over an in-memory
/// <see cref="IRunnerWorktreeRetentionStore"/> (CARD-1729 Phase 9). The mirror census, the runner round trips and the
/// real session advisory lock stay on PostgreSQL in C1677RetentionServerTests and C1677TempSweepServerTests;
/// Phase9RunnerWorktreeRetentionStoreTests covers the store's reads and lock statements.
/// </summary>
[Category("Unit")]
public sealed class RunnerWorktreeRetentionServiceUnitTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 6, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task A_tick_skips_without_a_run_while_another_process_holds_the_tick_lock()
    {
        var store = new Store { LockFree = false };
        var work = new Work();
        var logger = new ListLogger<RunnerWorktreeRetentionService>();
        var service = Build(store, work, logger: logger);

        (await service.RunTickAsync(default)).ShouldBeEmpty();

        store.Runs.ShouldBeEmpty();
        store.Calls.ShouldBe(["try-lock"]);
        work.Saves.ShouldBe(0);
        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains(RunnerWorktreeRetentionTickLock.Key));
    }

    [Test]
    public async Task An_ineligible_runner_finishes_its_run_with_one_held_row_and_the_lock_is_released()
    {
        var store = new Store();
        var work = new Work();
        var service = Build(store, work);

        var result = (await service.RunTickAsync(default)).ShouldHaveSingleItem();

        var run = store.Runs.ShouldHaveSingleItem();
        result.RunId.ShouldBe(run.Id);
        run.Scope.ShouldBe("runner-retention:server2");
        run.FinishedAt.ShouldBe(T0.UtcDateTime);
        var row = store.Candidates.ShouldHaveSingleItem();
        (row.Lane, row.Outcome, row.ReasonCode).ShouldBe((RunnerWorktreeRetentionService.LaneMirror, "Held", "runner_not_eligible"));
        work.Saves.ShouldBe(2, "the run is saved readable, then finished");
        store.Calls.ShouldBe(["try-lock", "unlock", "close"]);
    }

    [Test]
    public async Task A_failed_unlock_breaks_the_connection_logs_what_failed_and_still_closes_it()
    {
        var store = new Store { UnlockFails = true, BreakResult = ("kill refused", null) };
        var logger = new ListLogger<RunnerWorktreeRetentionService>();
        var service = Build(store, new Work(), logger: logger);

        await service.RunTickAsync(default);

        store.Calls.ShouldBe(["try-lock", "unlock", "break", "close"]);
        logger.Entries.ShouldContain(e => e.Message.Contains("lock release failed") && e.Message.Contains("unlock lost"));
        logger.Entries.ShouldContain(e => e.Message.Contains("lock break failed") && e.Message.Contains("kill refused"));
        logger.Entries.ShouldNotContain(e => e.Message.Contains("pool clear failed"));
    }

    [Test]
    public async Task An_unfinished_run_is_finished_with_one_deferred_row_and_a_finished_one_is_left_alone()
    {
        var store = new Store();
        var work = new Work();
        var settings = Settings();
        settings.Enabled = false;
        var service = Build(store, work, settings);
        var open = new WorktreeResidueRun { Id = Guid.NewGuid(), Scope = "runner-retention:server2", StartedAt = T0.UtcDateTime };
        var done = new WorktreeResidueRun
        {
            Id = Guid.NewGuid(), Scope = "runner-retention:server2", StartedAt = T0.UtcDateTime, FinishedAt = T0.UtcDateTime,
        };
        store.Runs.AddRange([open, done]);

        await service.FinishUnfinishedRunAsync(open.Id, "server2", reason: null);
        await service.FinishUnfinishedRunAsync(done.Id, "server2", reason: null);
        await service.FinishUnfinishedRunAsync(Guid.NewGuid(), "server2", reason: null);

        open.FinishedAt.ShouldBe(T0.UtcDateTime);
        open.Deferred.ShouldBe(1);
        store.Candidates.ShouldHaveSingleItem().ReasonCode.ShouldBe("tick_stopped_disabled");
        work.Saves.ShouldBe(1);
    }

    [Test]
    public async Task A_malformed_temp_disposition_is_refused_before_any_read()
    {
        var store = new Store();
        var service = Build(store, new Work());

        (await service.ReconcileTempDispositionAsync("server2", new TempSweepDisposition(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "id", "/tmp/../etc", "family", 1, "removed"), default)).ShouldBeFalse();

        store.Calls.ShouldBeEmpty();
    }

    [Test]
    [Timeout(10_000)]
    public async Task live_owner_query_sets_or_withholds_the_list()
    {
        var one = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var answers = new Queue<Func<Task<List<Guid>>>>();
        answers.Enqueue(() => Task.FromResult(new List<Guid> { one }));
        answers.Enqueue(() => Task.FromResult(new List<Guid>()));
        answers.Enqueue(() => Task.FromResult(Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid()).ToList()));
        answers.Enqueue(() => Task.FromException<List<Guid>>(new InvalidOperationException("live owners down")));

        var requests = new List<PhoneHomeTempSweepRequest>();
        var store = new Store
        {
            AnswerCensus = true,
            LiveOwners = (_, _) => answers.Dequeue()(),
        };
        var logger = new ListLogger<RunnerWorktreeRetentionService>();
        var directory = new Directory { Client = new SweepClient(request =>
        {
            requests.Add(request);
            return Task.FromResult(new PhoneHomeTempSweepResponse(request.Mode, [], []));
        }) };
        var settings = Settings();
        settings.TempSweep.Enabled = true;
        settings.TempSweep.EvidenceEnabled = true;
        var service = Build(store, new Work(), settings, logger, directory);

        await service.RunTickAsync(default);
        await service.RunTickAsync(default);
        await service.RunTickAsync(default);
        await service.RunTickAsync(default);

        requests.Count.ShouldBe(4);
        requests[0].Evidence.ShouldNotBeNull().LiveOwners.ShouldBe([one]);
        requests[1].Evidence.ShouldNotBeNull().LiveOwners.ShouldNotBeNull().ShouldBeEmpty();
        requests[2].Evidence.ShouldNotBeNull().LiveOwners.ShouldBeNull();
        requests[3].Evidence.ShouldNotBeNull().LiveOwners.ShouldBeNull();
        logger.Entries.ShouldContain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("live owners down"));
    }

    private static RunnerWorktreeRetentionSettings Settings() => new()
    {
        Enabled = true, Execute = false, Runners = ["server2"], PauseBetweenSeconds = 0,
    };

    private static RunnerWorktreeRetentionService Build(Store store, Work work, RunnerWorktreeRetentionSettings? settings = null,
        ListLogger<RunnerWorktreeRetentionService>? logger = null, Directory? directory = null)
    {
        var monitor = new Monitor(settings ?? Settings());
        var ticks = new RunnerWorktreeRetentionTicks(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            monitor, NullLogger<RunnerWorktreeRetentionTicks>.Instance);
        return new RunnerWorktreeRetentionService(store, work, directory ?? new Directory(), monitor, new FakeTimeProvider(T0),
            logger ?? new ListLogger<RunnerWorktreeRetentionService>(), ticks);
    }

    private sealed class Store : IRunnerWorktreeRetentionStore
    {
        public bool LockFree { get; init; } = true;
        public bool UnlockFails { get; init; }
        public bool AnswerCensus { get; init; }
        public Func<string, CancellationToken, Task<List<Guid>>>? LiveOwners { get; init; }
        public (string?, string?) BreakResult { get; init; }
        public List<string> Calls { get; } = [];
        public List<WorktreeResidueRun> Runs { get; } = [];
        public List<WorktreeResidueRunCandidate> Candidates { get; } = [];

        public Task<bool> TryLockTickAsync()
        {
            Calls.Add("try-lock");
            return Task.FromResult(LockFree);
        }

        public Task UnlockTickAsync()
        {
            Calls.Add("unlock");
            return UnlockFails ? Task.FromException(new InvalidOperationException("unlock lost")) : Task.CompletedTask;
        }

        public Task<(string? BreakFailure, string? ClearFailure)> BreakTickConnectionAsync()
        {
            Calls.Add("break");
            return Task.FromResult(BreakResult);
        }

        public Task CloseTickConnectionAsync()
        {
            Calls.Add("close");
            return Task.CompletedTask;
        }

        public Task<bool> TickLockHeldAsync() => throw new NotSupportedException();
        public Task<(int ProcessId, DateTime BackendStartedAt)?> ReadTickLockOwnerAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> TickLockHeldByAsync(int processId, DateTime backendStartedAt, CancellationToken ct) => throw new NotSupportedException();

        public void AddRun(WorktreeResidueRun run) => Runs.Add(run);

        public Task<WorktreeResidueRun?> FindRunAsync(Guid runId, CancellationToken ct)
        {
            Calls.Add("find-run");
            return Task.FromResult(Runs.SingleOrDefault(r => r.Id == runId));
        }

        public void AddCandidate(WorktreeResidueRunCandidate candidate) => Candidates.Add(candidate);
        public void AddCursor(WorktreeResidueCandidateCursor cursor) => throw new NotSupportedException();
        public Task<List<WorktreeResidueCandidateCursor>> ListCursorsAsync(List<string> keys, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorktreeResidueRunCandidate?> FindReceiptAsync(Guid runId, Guid batchId, string lane, string runnerId, string path,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask> GetTaskForUpdateAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public void AddTaskEvent(AgentTaskEvent taskEvent) => throw new NotSupportedException();
        public Task<List<AgentTask>> ListMirrorPopulationAsync(string runnerId, CancellationToken ct) =>
            AnswerCensus ? Task.FromResult(new List<AgentTask>()) : throw new NotSupportedException();
        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasPendingLandRequestAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasUnpaidSyncDebtAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsPathSharedAsync(Guid taskId, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ListEventSessionIdsAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> AnyLiveSessionAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<(Guid Id, Guid ConcurrencyToken)>> ListEvidenceOwnersAsync(string runnerId, DateTime cutoff, CancellationToken ct) =>
            AnswerCensus ? Task.FromResult(new List<(Guid Id, Guid ConcurrencyToken)>()) : throw new NotSupportedException();
        public Task<List<Guid>> ListLiveOwnerIdsAsync(string runnerId, CancellationToken ct) =>
            LiveOwners is { } answer ? answer(runnerId, ct) : throw new NotSupportedException();
        public Task<Guid?> FindEvidenceOwnerTokenAsync(string runnerId, DateTime cutoff, Guid taskId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> IsEvidenceOwnerAsync(string runnerId, DateTime cutoff, Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<(Guid Id, AgentTaskStatus Status)>> ListTasksByIdPrefixAsync(string prefix, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Work : IUnitOfWork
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
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();
        public void Discard() { }
    }

    private sealed class Monitor(RunnerWorktreeRetentionSettings value) : IOptionsMonitor<RunnerWorktreeRetentionSettings>
    {
        public RunnerWorktreeRetentionSettings CurrentValue => value;
        public RunnerWorktreeRetentionSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<RunnerWorktreeRetentionSettings, string?> listener) => null;
    }

    /// <summary>No runner resolves, so every runner is ineligible, unless <see cref="Client"/> is set.</summary>
    private sealed class Directory : ISessionRunnerDirectory
    {
        public IPhoneHomeRunnerClient? Client { get; init; }
        public IReadOnlyList<string> KnownRunnerIds => [];
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => Client ?? throw new InvalidOperationException("runner unavailable");
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) =>
            Client is null
                ? throw new NotSupportedException()
                : Task.FromResult<RunnerDescriptor?>(new(
                    runnerId ?? "server2", runnerId ?? "server2", "linux", null, true, true, false, null,
                    new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false, Features:
                    [
                        RunnerCapabilityFeatures.WorkspaceRetentionV1,
                        RunnerCapabilityFeatures.TempSweepV1,
                        RunnerCapabilityFeatures.EvidenceRetentionV1,
                    ])));
        public int? DeclaredCapacity(string runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
    }

    private sealed class SweepClient(Func<PhoneHomeTempSweepRequest, Task<PhoneHomeTempSweepResponse>> sweep) : IPhoneHomeRunnerClient
    {
        public Task<PhoneHomeTempSweepResponse> TempSweepAsync(PhoneHomeTempSweepRequest request, CancellationToken ct) => sweep(request);
        public Task<PhoneHomeWorkspaceRetentionInventoryResponse> GetWorkspaceRetentionInventoryAsync(CancellationToken ct) =>
            throw new InvalidOperationException("inventory unavailable");
        public Task<RunnerRetireResult> RetireAsync(bool force, string reason, CancellationToken ct) => throw new NotSupportedException();
        public Task<PhoneHomeWorkspaceMirrorResponse> MirrorWorkspaceAsync(PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PhoneHomeWorkspacePublishResponse> PublishWorkspaceAsync(PhoneHomeWorkspacePublishRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseWorkspaceSlotAsync(PhoneHomeWorkspaceSlotReleaseRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PhoneHomeWorkspaceRetainResponse> RetainWorkspaceAsync(PhoneHomeWorkspaceRetainRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PhoneHomeWorkspaceRemoveResponse> RemoveWorkspaceAsync(PhoneHomeWorkspaceRemoveRequest request, CancellationToken ct,
            Func<CancellationToken, ValueTask<string?>>? beforeSend = null) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }
}
