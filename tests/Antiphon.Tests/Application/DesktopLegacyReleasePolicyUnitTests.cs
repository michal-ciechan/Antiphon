using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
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

    private sealed class FakeStore : IDesktopLegacyReleaseStore
    {
        public List<AgentTask> Candidates { get; } = [];
        public List<WorktreeResidueCandidateCursor> Cursors { get; } = [];
        public List<WorktreeResidueRun> Runs { get; } = [];
        public List<WorktreeResidueRunCandidate> Rows { get; } = [];
        public List<WorktreeResidueCandidateCursor> AddedCursors { get; } = [];
        public List<string> Calls { get; } = [];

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
