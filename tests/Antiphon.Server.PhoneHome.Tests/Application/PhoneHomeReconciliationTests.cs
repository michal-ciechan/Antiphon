using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class PhoneHomeReconciliationTests
{
    private const string FencePending = "Waiting for the session runner to fence the canceled resume generation.";

    [Test]
    [Arguments(2)]
    [Arguments(4)]
    public async Task C2883_Repair_two_cancel_deadlines_rotate_pending_fences_and_let_refreshes_resume(int pending)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        for (var i = 0; i < pending; i++)
        {
            var cancel = await SeedAsync(db, "east", SessionStatus.Stopping);
            cancel.FailureReason = FencePending;
        }
        var other = await SeedAsync(db, "east", SessionStatus.Running);
        var attempts = new List<Guid>();
        var directory = new InventoryDirectory(new RunnerInventory.Available([]))
        {
            KnownRunnerIds = ["east"],
            Local = new EmptyClient
            {
                Cancel = id =>
                {
                    attempts.Add(id);
                    throw new TaskCanceledException("cancel deadline");
                },
            },
        };

        var state = new RunnerReachabilityState();
        await Build(db, directory, reachability: state).ScanAsync(default);
        attempts.Count.ShouldBe(2);
        await Build(db, directory, reachability: state).ScanAsync(default);
        attempts.Count.ShouldBe(4);
        attempts[2].ShouldNotBe(attempts[0]);
        attempts.Distinct().Count().ShouldBe(pending);
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == other.Id)).Status.ShouldBe(SessionStatus.Failed);
        (await db.AgentSessions.AsNoTracking().CountAsync(s => s.Status == SessionStatus.Stopping)).ShouldBe(pending);
    }

    [Test]
    public async Task C2883_Repair_a_silent_cancel_skips_only_its_generation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var cancel = await SeedAsync(db, "east", SessionStatus.Stopping);
        cancel.FailureReason = FencePending;
        var other = await SeedAsync(db, "east", SessionStatus.Running);
        var attempts = 0;
        var directory = new InventoryDirectory(new RunnerInventory.Available([]))
        {
            KnownRunnerIds = ["east"],
            Local = new EmptyClient
            {
                Cancel = id =>
                {
                    attempts++;
                    throw new PhoneHomeTransportException(PhoneHomeProblemTypes.RequestTimeout, "cancel deadline");
                },
            },
        };

        (await Build(db, directory).ScanAsync(default)).ShouldBe(1);
        attempts.ShouldBe(1);
        var rows = await db.AgentSessions.AsNoTracking().ToListAsync();
        rows.Single(s => s.Id == cancel.Id).Status.ShouldBe(SessionStatus.Stopping);
        rows.Single(s => s.Id == other.Id).Status.ShouldBe(SessionStatus.Failed);
    }

    [Test]
    public async Task C2883_Silent_local_list_spares_its_sessions_and_both_other_owners_still_close_phantoms()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var local = await SeedAsync(db, null, SessionStatus.Running);
        await SeedAsync(db, "east", SessionStatus.Running);
        await SeedAsync(db, "west", SessionStatus.Running);
        var silent = new SilentHandler();
        using var http = new HttpClient(silent);
        var runner = new SessionRunnerHttpClient(http, null!, Options.Create(
            new SessionRunnerSettings { BaseUrl = "http://127.0.0.1" }));
        var real = new PhoneHomeRunnerDirectory(runner, Options.Create(new PhoneHomeRunnerSettings()), null!, TimeProvider.System);
        var directory = new InventoryDirectory(new RunnerInventory.Available([]))
        {
            KnownRunnerIds = ["local", "east", "west"],
            Read = (owner, ct) => owner is null
                ? real.GetInventoryAsync(null, ct)
                : Task.FromResult<RunnerInventory>(new RunnerInventory.Available([])),
        };
        var service = Build(db, directory);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var closed = await service.ScanAsync(default);
        Console.WriteLine($"Three runners with one silent list took {timer.Elapsed.TotalSeconds:F3}s");
        silent.Calls.ShouldBe(1);
        closed.ShouldBe(2);
        var rows = await db.AgentSessions.AsNoTracking().ToListAsync();
        rows.Single(s => s.Id == local.Id).Status.ShouldBe(SessionStatus.Running);
        rows.Where(s => s.RunnerId != null).Select(s => s.Status).ShouldBe([SessionStatus.Failed, SessionStatus.Failed]);
    }

    [Test]
    [Arguments("recheck")]
    [Arguments("get")]
    [Arguments("stop")]
    public async Task C2883_Only_the_caller_can_stop_the_pass_during_a_remote_refresh(string fault)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await SeedAsync(db, "east", SessionStatus.Running);
        await SeedAsync(db, "east", SessionStatus.Running);
        var west = await SeedAsync(db, "west", SessionStatus.Running);
        using var stop = new CancellationTokenSource();
        var eastLists = 0;
        var westLists = 0;
        var eastGets = 0;
        var directory = new InventoryDirectory(new RunnerInventory.Available([]))
        {
            KnownRunnerIds = ["east", "west"],
            Read = (owner, _) =>
            {
                if (owner == "west") westLists++;
                else if (++eastLists > 1 && fault == "recheck")
                    return Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("timeout"));
                return Task.FromResult<RunnerInventory>(new RunnerInventory.Available([]));
            },
            Local = new FakeSessionRunnerClient
            {
                GetOverride = (id, ct) =>
                {
                    if (id == west.Id) throw new KeyNotFoundException();
                    eastGets++;
                    if (fault == "stop")
                    {
                        stop.Cancel();
                        ct.ThrowIfCancellationRequested();
                    }
                    throw new PhoneHomeTransportException(PhoneHomeProblemTypes.RequestTimeout, "silent");
                },
            },
        };

        var service = Build(db, directory);
        if (fault == "stop")
            await Should.ThrowAsync<OperationCanceledException>(() => service.ScanAsync(stop.Token));
        else
            (await service.ScanAsync(stop.Token)).ShouldBe(1);
        eastLists.ShouldBe(fault == "get" ? 3 : 2, "one initial list and one recheck per refresh");
        eastGets.ShouldBe(fault == "get" ? 2 : fault == "stop" ? 1 : 0);
        (westLists > 0).ShouldBe(fault != "stop");
        var rows = await db.AgentSessions.AsNoTracking().ToListAsync();
        rows.Where(s => s.RunnerId == "east").ShouldAllBe(s => s.Status == SessionStatus.Running && s.EndedAt == null);
        rows.Single(s => s.Id == west.Id).Status.ShouldBe(fault == "stop" ? SessionStatus.Running : SessionStatus.Failed);
    }

    /// <summary>A remote runner reports a fault of its own as runner_internal_error, which arrives here as a conflict.</summary>
    [Test]
    public async Task C2890_One_remote_session_that_fails_inside_its_runner_does_not_end_the_pass()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var ids = new List<Guid>();
        for (var i = 0; i < 4; i++)
            ids.Add((await SeedAsync(db, "east", SessionStatus.Running)).Id);
        var bad = ids.Min();
        var directory = new InventoryDirectory(new RunnerInventory.Available([]))
        {
            KnownRunnerIds = ["east"],
            Local = new FakeSessionRunnerClient
            {
                GetOverride = (id, _) => throw (id == bad
                    ? new ConflictException("InvalidOperationException: broken", PhoneHomeProblemTypes.RunnerInternalError)
                    : new KeyNotFoundException()),
            },
        };

        (await Build(db, directory).ScanAsync(default)).ShouldBe(3);

        var rows = await db.AgentSessions.AsNoTracking().ToListAsync();
        rows.Single(s => s.Id == bad).Status.ShouldBe(SessionStatus.Running, "a fault is no proof of absence");
        rows.Where(s => s.Id != bad).ShouldAllBe(s => s.Status == SessionStatus.Failed);
    }

    private sealed class SilentHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        }
    }

    [Test]
    public async Task Unavailable_owner_does_not_close_rows_or_block_local_scan()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var remote = await SeedAsync(db, "grok-linux", SessionStatus.Running);
        var originalRemoteStatus = remote.Status;
        var directory = new InventoryDirectory(new RunnerInventory.Unavailable("down"));
        var service = Build(db, directory);
        await service.ScanAsync(CancellationToken.None);
        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var row = await verify.AgentSessions.SingleAsync(s => s.Id == remote.Id);
        var remoteStatus = row.Status;
        remoteStatus.ShouldBe(originalRemoteStatus);
    }

    [Test]
    public async Task Every_pass_uses_only_its_owner_partition()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var other = await SeedAsync(db, "other-runner", SessionStatus.Running);
        var directory = new InventoryDirectory(new RunnerInventory.Available([]));
        var service = Build(db, directory);
        await service.ScanAsync(CancellationToken.None);
        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var otherOwnerChanges = await verify.AgentSessions.Where(s => s.Id == other.Id && s.Status != SessionStatus.Running).ToListAsync();
        otherOwnerChanges.ShouldBeEmpty();
    }

    [Test]
    public async Task Disconnect_after_list_blocks_absence_write()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var remote = await SeedAsync(db, "grok-linux", SessionStatus.Running);
        var flipping = new FlippingDirectory();
        var service = Build(db, flipping);
        await service.ScanAsync(CancellationToken.None);
        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var row = await verify.AgentSessions.SingleAsync(s => s.Id == remote.Id);
        row.Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task List_consumers_keep_remote_unknown_and_local_pids_separate()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var remote = await SeedAsync(db, "grok-linux", SessionStatus.Running);
        var local = new AgentSession
        {
            Id = Guid.NewGuid(),
            DefinitionName = "claude",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = @"C:\work",
            Cols = 80,
            Rows = 24,
            CreatedAt = DateTime.UtcNow,
            StartedAt = DateTime.UtcNow.AddMinutes(-10),
            LastSeenAt = DateTime.UtcNow,
        };
        db.AgentSessions.Add(local);
        await db.SaveChangesAsync();
        var overlappingPid = 4242;
        var census = new RecordingCensus([
            new ZombieOsProcess(overlappingPid, 4, "Antiphon.PtyHost.exe", @"C:\x\Antiphon.PtyHost.exe", "Antiphon.PtyHost.exe", @"C:\src", DateTimeOffset.UtcNow, 1, 0),
        ]);
        var runner = new EmptyClient();
        var service = new Antiphon.Server.Infrastructure.Agents.ZombieCensusService(
            census,
            runner,
            db,
            new System.IO.Abstractions.FileSystem(),
            TimeProvider.System,
            Microsoft.Extensions.Options.Options.Create(new Antiphon.Server.Application.Settings.ZombieCensusSettings
            {
                SessionLogPath = Path.Combine(Path.GetTempPath(), "c490-census"),
            }));
        var result = await service.RunAsync(CancellationToken.None);
        var localDecisionsAttributedToRemote = result.Rows
            .Where(r => r.SessionId == remote.Id)
            .Select(r => overlappingPid)
            .ToList();
        localDecisionsAttributedToRemote.ShouldBeEmpty();
        result.Rows.ShouldNotContain(r => r.SessionId == remote.Id);
    }

    [Test]
    public async Task A_cancellation_that_could_not_be_deferred_is_not_half_written_by_the_next_pass()
    {
        const string killDeferred = "Waiting for the deferred kill of a canceled launch.";
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var seed = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var pending = await SeedAsync(seed, "grok-linux", SessionStatus.Stopping);
        pending.FailureReason = FencePending;
        pending.LastSeenAt = DateTime.UtcNow.AddMinutes(-11);
        await seed.SaveChangesAsync();
        var lost = await SeedAsync(seed, "grok-linux", SessionStatus.Running);

        var fault = new ThrowOnceSaveInterceptor(when: context => context.ChangeTracker.Entries<AgentIncident>()
            .Any(e => e.State == EntityState.Added && e.Entity.SessionId == pending.Id));
        await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(
            TestDbFixture.CreateDbContextOptions(schema.ConnectionString)).AddInterceptors(fault).Options))
            await Build(db, new InventoryDirectory(new RunnerInventory.Available([]))).ScanAsync(CancellationToken.None);

        await using (var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            (await verify.AgentSessions.SingleAsync(s => s.Id == lost.Id)).Status.ShouldBe(SessionStatus.Failed, "the later pass saved");
            (await verify.AgentSessions.SingleAsync(s => s.Id == pending.Id)).FailureReason.ShouldBe(FencePending);
            (await verify.AgentIncidents.CountAsync(i => i.SessionId == pending.Id)).ShouldBe(0, "the deferral was rolled back whole");
        }

        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            await Build(db, new InventoryDirectory(new RunnerInventory.Available([]))).ScanAsync(CancellationToken.None);
        await using var after = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await after.AgentSessions.SingleAsync(s => s.Id == pending.Id)).FailureReason.ShouldBe(killDeferred);
        (await after.AgentIncidents.CountAsync(i => i.SessionId == pending.Id)).ShouldBe(1);
    }

    private static async Task<AgentSession> SeedAsync(AppDbContext db, string? runnerId, SessionStatus status)
    {
        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            DefinitionName = "grok",
            AgentKind = AgentKind.Grok,
            Status = status,
            Cwd = @"C:\work",
            Cols = 80,
            Rows = 24,
            CreatedAt = DateTime.UtcNow,
            StartedAt = DateTime.UtcNow.AddMinutes(-10),
            LastSeenAt = DateTime.UtcNow,
            RunnerId = runnerId,
            RunnerStoreId = runnerId is null ? null : Guid.NewGuid(),
            RunnerCwd = runnerId is null ? null : "/work",
        };
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync();
        return session;
    }

    internal static SessionReconciliationService Build(AppDbContext db, ISessionRunnerDirectory directory,
        TimeProvider? clock = null, ILaunchOwnership? ownership = null, RunnerReachabilityState? reachability = null) =>
        new(
            new SessionReconciliationStore(db), new EfUnitOfWork(db), new EfRowLocks(db),
            HerdrLane.ForContext(new HerdrLaneStore(db)),
            directory.Local,
            new NullBus(),
            new NullAlerts(),
            reachability ?? new RunnerReachabilityState(),
            new SessionReAdoptionState(),
            new SessionGenerationCompatState(),
            new NullCensus(),
            new PtyHostCensusAlertState(),
            Options.Create(new SessionReconciliationSettings { Enabled = true, StartingGraceMs = 0 }),
            clock ?? TimeProvider.System,
            NullLogger<SessionReconciliationService>.Instance,
            ownership: ownership,
            directory: directory);

    private sealed class InventoryDirectory(RunnerInventory inventory) : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local { get; init; } = new EmptyClient();
        public IReadOnlyList<string> KnownRunnerIds { get; init; } = ["local", "grok-linux"];
        public Func<string?, CancellationToken, Task<RunnerInventory>>? Read { get; init; }
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public ISessionRunnerClient Resolve(string? runnerId) => Local;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Read?.Invoke(runnerId, ct) ?? Task.FromResult(runnerId is null ? new RunnerInventory.Available([]) : inventory);
    }

    private sealed class FlippingDirectory : ISessionRunnerDirectory
    {
        private int _calls;
        public ISessionRunnerClient Local { get; } = new EmptyClient();
        public IReadOnlyList<string> KnownRunnerIds => ["grok-linux"];
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public ISessionRunnerClient Resolve(string? runnerId) => Local;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct)
        {
            _calls++;
            return Task.FromResult<RunnerInventory>(_calls == 1
                ? new RunnerInventory.Available([])
                : new RunnerInventory.Unavailable("disconnected"));
        }
    }

    private sealed class RecordingCensus(IReadOnlyList<ZombieOsProcess> processes) : IZombieProcessCensus
    {
        public Task<IReadOnlyList<ZombieOsProcess>> SnapshotAsync(CancellationToken cancellationToken) =>
            Task.FromResult(processes);
    }

    private sealed class EmptyClient : ISessionRunnerClient
    {
        public Func<Guid, bool>? Cancel { get; init; }
        public Task<bool> CancelLaunchGenerationAsync(Guid sessionId, DateTime generation, Guid runnerStoreId, CancellationToken ct) =>
            Task.FromResult(Cancel?.Invoke(sessionId) ?? false);

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new KeyNotFoundException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => Task.CompletedTask;
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => Empty();
        private static async IAsyncEnumerable<SessionRunnerEvent> Empty() { await Task.CompletedTask; yield break; }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }

    private sealed class NullBus : IEventBus
    {
        public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct) => Task.CompletedTask;
        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NullAlerts : IAlertService
    {
        public Task RaiseAsync(AlertRaise raise, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NullCensus : IPtyHostCensusProbe
    {
        public PtyHostCensus Take() => PtyHostCensus.Unavailable;
    }
}
