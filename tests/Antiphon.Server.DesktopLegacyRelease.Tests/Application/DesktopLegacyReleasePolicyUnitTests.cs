using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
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
/// <see cref="DesktopLegacyReleasePolicyService"/>'s tick over an in-memory <see cref="IDesktopLegacyReleaseStore"/> and a
/// recording <see cref="IUnitOfWork"/> (CARD-1729 Phase 9): a disabled tick reads and saves nothing; a preview records
/// the run, reads the candidates, the batch facts (no task filter), the retry and pre-check cursors but no row cursors,
/// and writes and saves a Held row for a task a server fact holds; a scheduled tick leaves an unchanged Held row
/// unwritten (the CARD-1446 cursor rule) and only counts it. No git is reached: no candidate gets past the server facts.
/// C0824DesktopLegacyReleasePolicyTests and the other DesktopLegacyWorld classes keep the git-backed cases on PostgreSQL;
/// Phase9DesktopLegacyReleaseStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class DesktopLegacyReleasePolicyUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task A_disabled_tick_reads_and_saves_nothing()
    {
        var store = new FakeStore();
        var work = new RecordingWork();

        var result = await Service(store, work, new WorktreeLegacyReleaseSettings { Enabled = false }).RunTickAsync(default);

        result.Stopped.ShouldBe("disabled");
        store.Calls.ShouldBeEmpty();
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task A_preview_writes_a_held_row_for_a_live_owner_and_reads_no_row_cursors()
    {
        var store = new FakeStore();
        var task = Candidate(AgentTaskStatus.Working);
        store.Candidates.Add(task);
        var work = new RecordingWork();

        var result = await Service(store, work, new WorktreeLegacyReleaseSettings { Enabled = false })
            .RunTickAsync(default, preview: true);

        (result.Examined, result.Eligible, result.Stopped).ShouldBe((1, 0, null));
        store.Calls.ShouldBe(["add-run", "candidates", "land:", "debt:", "open", "live", "cursors:"
            + DesktopLegacyReleasePolicyService.RetryCursorKey(task.Id) + "," + DesktopLegacyReleasePolicyService.CheckCursorKey(task.Id),
            "active-releases", "add-row"]);
        var row = store.Rows.ShouldHaveSingleItem();
        (row.Outcome, row.ReasonCode, row.TaskId, row.Lane).ShouldBe(("Held", "live_owner", task.Id, DesktopLegacyReleasePolicyService.Lane));
        var run = store.Runs.ShouldHaveSingleItem();
        (run.Preview, run.Candidates, run.Held, run.FinishedAt).ShouldBe((true, 1, 1, Now.UtcDateTime));
        work.Saves.ShouldBe(3);
    }

    [Test]
    public async Task A_scheduled_tick_leaves_an_unchanged_held_row_unwritten()
    {
        var store = new FakeStore();
        var task = Candidate(AgentTaskStatus.Working);
        store.Candidates.Add(task);
        store.Cursors.Add(new WorktreeResidueCandidateCursor
        {
            Id = Guid.NewGuid(), CandidateKey = DesktopLegacyReleasePolicyService.RowCursorKey(task.Id),
            LastOutcomeKey = DesktopLegacyReleasePolicyService.Lane + "|Held|live_owner", LastEvaluatedAt = Now.UtcDateTime.AddHours(-1),
        });
        var work = new RecordingWork();

        await Service(store, work, new WorktreeLegacyReleaseSettings { Enabled = true, Execute = false }).RunTickAsync(default);

        store.Calls.ShouldContain("cursors:" + DesktopLegacyReleasePolicyService.RowCursorKey(task.Id));
        store.Rows.ShouldBeEmpty();
        store.AddedCursors.ShouldBeEmpty();
        var run = store.Runs.ShouldHaveSingleItem();
        (run.Candidates, run.Held).ShouldBe((1, 1));
        work.Saves.ShouldBe(2);
    }

    private static AgentTask Candidate(AgentTaskStatus status) => new()
    {
        Id = Guid.NewGuid(), Status = status, Workspace = WorkspaceMode.Worktree, Attempt = 1,
        DesktopWorkspaceKind = DesktopWorkspaceKind.Checkout,
        WorktreePath = Path.Combine(Path.GetTempPath(), "trees", "card-task-00000000"),
    };

    private static DesktopLegacyReleasePolicyService Service(FakeStore store, RecordingWork work,
        WorktreeLegacyReleaseSettings settings) =>
        new(store, work, null!, null!, null!, new Monitor<WorktreeLegacyReleaseSettings>(settings),
            new Monitor<RunnerWorktreeRetentionSettings>(new RunnerWorktreeRetentionSettings()),
            Options.Create(new GitSettings { WorktreeBasePath = Path.Combine(Path.GetTempPath(), "trees") }),
            new FakeTimeProvider(Now), NullLogger<DesktopLegacyReleasePolicyService>.Instance);

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    [Test]
    public async Task C2672_OrdinaryBudget()
    {
        await using var healthy = new ScheduledTick();
        healthy.Sample(70);
        await healthy.WakeAsync();
        healthy.Store.Runs.Single().ActionBudget.ShouldBe(50, "healthy");
        healthy.Reading!.Warn.ShouldBeFalse();
        healthy.Advance(44);
        var saves = healthy.Work.Saves;
        healthy.Store.Calls.Clear();
        await healthy.WakeAsync();
        healthy.Store.Runs.Count.ShouldBe(1, "44 minutes");
        healthy.Store.Calls.ShouldBe(["recent"]);
        healthy.Work.Saves.ShouldBe(saves);
        healthy.Advance(2);
        await healthy.WakeAsync();
        healthy.Store.Runs.Count.ShouldBe(2, "46 minutes");

        foreach (var mode in new[] { "missing", "stale", "disabled alarm", "equal", "restricted" })
        {
            await using var tick = new ScheduledTick();
            if (mode != "missing") tick.Sample(mode is "equal" or "restricted" ? 60 : 10);
            if (mode == "stale") tick.Advance(16);
            if (mode == "disabled alarm") tick.Alarm.Enabled = false;
            if (mode == "restricted") tick.Settings.Value.MaxReleasesPerTick = 7;
            await tick.WakeAsync();
            tick.Store.Runs.Single().ActionBudget.ShouldBe(mode == "restricted" ? 7 : 50, mode);
            if (mode is "equal" or "restricted")
                tick.Reading!.Warn.ShouldBeFalse(mode);
            else
                tick.Reading.ShouldBeNull(mode);
        }

        foreach (var low in new[] { false, true })
        {
            await using var off = new ScheduledTick();
            off.Sample(low ? 10 : 70);
            off.Settings.Value.Enabled = false;
            await off.WakeAsync();
            off.Settings.Value.Enabled = true;
            off.Settings.Fault = new OptionsValidationException("", typeof(WorktreeLegacyReleaseSettings), ["invalid"]);
            await off.WakeAsync();
            off.Store.Calls.ShouldBeEmpty($"disabled or invalid, low={low}");
            off.Work.Saves.ShouldBe(0);
        }
    }

    [Test]
    public async Task C2672_PressureBudget()
    {
        await using var tick = new ScheduledTick();
        tick.Sample(70);
        await tick.WakeAsync();
        tick.Advance(30);
        tick.Sample(60, below: true);
        await tick.WakeAsync();
        tick.Store.Runs.Count.ShouldBe(2, "warning at +30");
        var warning = tick.Reading;
        var saves = tick.Work.Saves;
        tick.Advance(30);
        tick.Sample(70, path: @"C:\recovered");
        await tick.WakeAsync();
        tick.Store.Runs.Count.ShouldBe(2, "recovery at +60");
        tick.Store.Calls.Count(c => c == "candidates").ShouldBe(2);
        tick.Work.Saves.ShouldBe(saves);
        warning.ShouldNotBeNull();
        (warning.Warn, warning.Emergency, warning.Hold).ShouldBe((true, false, false));
        tick.Reading!.Warn.ShouldBeFalse();
        tick.Advance(30);
        tick.Sample(70);
        await tick.WakeAsync();
        tick.Store.Runs.Select(r => r.ActionBudget).ShouldBe([50, 100, 50]);
        tick.Store.Runs.Select(r => r.Id).Distinct().Count().ShouldBe(3);
        tick.Store.Runs.ShouldAllBe(r => !r.Execute && !r.Preview);
        DesktopDisk.AssertLog(tick.Services, tick.Store.Runs[1], "pressure", 0, 0, 0);

        foreach (var (gib, below, emergency, hold) in new[]
                 { (40, false, false, false), (40, true, true, false), (20, false, true, false), (20, true, true, true) })
        {
            tick.Advance(30);
            tick.Sample(gib, below);
            var count = tick.Store.Runs.Count;
            await tick.WakeAsync();
            tick.Store.Runs.Count.ShouldBe(count + 1, $"floor {gib}, below={below}");
            tick.Store.Runs.Last().ActionBudget.ShouldBe(100);
            var reading = tick.Reading!;
            (reading.Warn, reading.Emergency, reading.Hold).ShouldBe((true, emergency, hold));
        }
        tick.Advance(30);
        tick.Sample(60, below: true);
        tick.Settings.Value.MaxReleasesPerTick = 7;
        await tick.WakeAsync();
        tick.Store.Runs.Last().ActionBudget.ShouldBe(7, "restricted pressure ceiling");
    }

    private sealed class ScheduledTick : IAsyncDisposable
    {
        private readonly FakeTimeProvider _clock = new(Now);
        public FakeStore Store { get; } = new();
        public RecordingWork Work { get; } = new();
        public MutableMonitor<WorktreeLegacyReleaseSettings> Settings { get; } =
            new(new() { MaxReleasesPerTick = 100, Execute = false });
        public ServiceProvider Services { get; }

        public ScheduledTick()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(_clock);
            DesktopDisk.Configure(services);
            services.AddScoped(sp => new DesktopLegacyReleasePolicyService(Store, Work, null!, null!, null!, Settings,
                new Monitor<RunnerWorktreeRetentionSettings>(new()),
                Options.Create(new GitSettings { WorktreeBasePath = Path.Combine(Path.GetTempPath(), "trees") }),
                _clock, sp.GetRequiredService<ILogger<DesktopLegacyReleasePolicyService>>(),
                sp.GetRequiredService<WorkspaceDiskPressure>()));
            Services = services.BuildServiceProvider();
        }

        public WorkspaceDiskAlarmSettings Alarm => Services.GetRequiredService<IOptions<WorkspaceDiskAlarmSettings>>().Value;
        public WorkspaceDiskPressure.Reading? Reading =>
            Services.GetRequiredService<WorkspaceDiskPressure>().Read(RunnerPlatformWire.DesktopId);
        public void Advance(int minutes) => _clock.Advance(TimeSpan.FromMinutes(minutes));
        public void Sample(int gib, bool below = false, string path = @"C:\trees") =>
            DesktopDisk.Sample(Services, gib, below, path);

        public async Task WakeAsync()
        {
            await using var scope = Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DesktopLegacyReleasePolicyJob>().RunAsync(default);
        }

        public ValueTask DisposeAsync() => Services.DisposeAsync();
    }

    private sealed class FakeStore : IDesktopLegacyReleaseStore
    {
        public List<AgentTask> Candidates { get; } = [];
        public List<WorktreeResidueCandidateCursor> Cursors { get; } = [];
        public List<WorktreeResidueRun> Runs { get; } = [];
        public List<WorktreeResidueRunCandidate> Rows { get; } = [];
        public List<WorktreeResidueCandidateCursor> AddedCursors { get; } = [];
        public List<string> Calls { get; } = [];

        public Task<bool> HasRecentRunAsync(string scope, DateTime after, CancellationToken ct) =>
            Record("recent", Runs.Any(r => r.Scope == scope && !r.Preview && r.StartedAt > after));

        public void AddRun(WorktreeResidueRun run)
        {
            Calls.Add("add-run");
            Runs.Add(run);
        }

        public void AddRunCandidate(WorktreeResidueRunCandidate row)
        {
            Calls.Add("add-row");
            Rows.Add(row);
        }

        public void AddCursor(WorktreeResidueCandidateCursor cursor) => AddedCursors.Add(cursor);

        public Task<WorktreeResidueCandidateCursor> AddOrLoadCursorAsync(WorktreeResidueCandidateCursor cursor, CancellationToken ct)
        {
            var existing = Cursors.FirstOrDefault(c => c.CandidateKey == cursor.CandidateKey);
            if (existing is not null) return Task.FromResult(existing);
            AddedCursors.Add(cursor);
            Cursors.Add(cursor);
            return Task.FromResult(cursor);
        }

        public Task<List<AgentTask>> ListCandidatesAsync(CancellationToken ct) => Record("candidates", Candidates.ToList());

        public Task<List<DesktopLegacyReleaseKey>> ListActiveReleasesAsync(CancellationToken ct) =>
            Record("active-releases", new List<DesktopLegacyReleaseKey>());

        public Task<List<WorktreeResidueCandidateCursor>> ListCursorsAsync(string[] keys, CancellationToken ct) =>
            Record("cursors:" + string.Join(",", keys), Cursors.Where(c => keys.Contains(c.CandidateKey)).ToList());

        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) => throw Unreached();

        public Task<AgentTask> GetTaskAsync(Guid taskId, CancellationToken ct) => throw Unreached();

        public Task<TaskWorktreeRetirement?> FindActiveReleaseAsync(Guid taskId, int attempt, CancellationToken ct) =>
            throw Unreached();

        public Task<TaskWorktreeRetirement> GetRetirementAsync(Guid retirementId, CancellationToken ct) => throw Unreached();

        public Task<List<Guid>> ListPendingLandTaskIdsAsync(Guid? taskId, CancellationToken ct) =>
            Record("land:" + taskId, new List<Guid>());

        public Task<List<Guid>> ListUnpaidSyncDebtTaskIdsAsync(Guid? taskId, CancellationToken ct) =>
            Record("debt:" + taskId, new List<Guid>());

        public Task<List<DesktopLegacyOpenTaskRow>> ListOpenTasksAsync(CancellationToken ct) =>
            Record("open", new List<DesktopLegacyOpenTaskRow>());

        public Task<List<Guid>> ListLiveSessionIdsAsync(CancellationToken ct) => Record("live", new List<Guid>());

        public Task<List<Guid>> ListLiveSessionTaskIdsAsync(List<Guid> liveSessionIds, Guid? taskId, CancellationToken ct) =>
            throw new InvalidOperationException("No live session: the live-task read is skipped.");

        public Task<List<string>> ListSystemReleaseRepositoriesAsync(CancellationToken ct) => throw Unreached();

        public Task<List<DesktopLegacyReleaseState>> ListSystemReleaseStatesAsync(string repository, CancellationToken ct) =>
            throw Unreached();

        public void DetachFailedWork() => throw Unreached();

        private Task<T> Record<T>(string call, T result)
        {
            Calls.Add(call);
            return Task.FromResult(result);
        }

        private static InvalidOperationException Unreached() => new("No candidate reaches the pre-check in these cases.");
    }

    private sealed class RecordingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null,
            bool joinExisting = true) => throw new NotSupportedException();

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();

        public void Discard() { }
    }
}

internal static class DesktopDisk
{
    public static void Configure(IServiceCollection services)
    {
        services.AddSingleton(new HostStatsSettings { Enabled = true });
        services.AddSingleton<HostStatsCache>();
        services.AddSingleton(Options.Create(new WorkspaceDiskAlarmSettings
        {
            Runners = { [RunnerPlatformWire.DesktopId] = @"C:\" },
            WarnFreeGiB = 60, MinFreeGiB = 40, HoldFreeGiB = 20, SampleFreshMinutes = 15,
        }));
        services.AddSingleton<WorkspaceDiskPressure>();
        services.AddSingleton<ILogger<DesktopLegacyReleasePolicyService>>(new RecordingLogger<DesktopLegacyReleasePolicyService>());
        services.AddScoped<DesktopLegacyReleasePolicyJob>();
    }

    public static void Sample(IServiceProvider services, int gib, bool below = false, string path = @"C:\trees")
    {
        var sample = HostStatsFixture.Sample(services.GetRequiredService<TimeProvider>().GetUtcNow());
        services.GetRequiredService<HostStatsCache>().Record(RunnerPlatformWire.DesktopId, sample with
        {
            Current = sample.Current! with { Disks = [new RunnerHostDiskDto(path, ((long)gib << 30) - (below ? 1 : 0), 100L << 30)] },
        });
    }

    public static void AssertLog(IServiceProvider services, WorktreeResidueRun run, string mode, int unseen, int due, int deferred)
    {
        var log = (RecordingLogger<DesktopLegacyReleasePolicyService>)services.GetRequiredService<ILogger<DesktopLegacyReleasePolicyService>>();
        var fields = log.Entries.Single(e => Equals(e.State.GetValueOrDefault("RunId"), run.Id)).State;
        fields["Mode"].ShouldBe(mode);
        fields["Budget"].ShouldBe(run.ActionBudget);
        fields["Checks"].ShouldBe(unseen + due);
        fields["Unseen"].ShouldBe(unseen);
        fields["Due"].ShouldBe(due);
        fields["LeaseDeferrals"].ShouldBe(deferred);
        fields["Examined"].ShouldBe(run.Candidates);
        fields["Retired"].ShouldBe(run.Removed);
        Convert.ToDouble(fields["ElapsedMs"]).ShouldBeGreaterThanOrEqualTo(0);
    }
}
