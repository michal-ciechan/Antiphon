using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Antiphon.Tests.Application;

public partial class DispatcherSiblingInspectionSchedulingTests
{
    private const string SeatRunnerId = "c2121-seat";

    /// <summary>
    /// CARD-2121. A freed declared seat goes to the older card-bound row that still has a
    /// retained inspection, ahead of a newer card-less row. SessionStatus has no Exited value;
    /// Stopped is the status <c>CountRunnerOccupancyAsync</c> drops.
    /// </summary>
    [Test]
    public async Task OlderCardBoundRow_ClaimsFreedHostSeat_BeforeNewerCardlessRow()
    {
        var hold = new PrepHold();
        await using var f = await SiblingInspectionFixture.CreateAsync(configure: services =>
        {
            services.AddSingleton<ISessionRunnerDirectory>(new SeatDirectory());
            services.AddScoped<RemoteWorkspaceService>();
            services.AddSingleton<RemoteWorkspacePreparer>();
            services.AddScoped<IRemoteWorkspacePreparationStore>(sp =>
                new SeatPreparationStore(sp.GetRequiredService<AppDbContext>()));
        });
        f.Git.Before = hold.BeforeAsync;
        var prep = f.Provider.GetRequiredService<RemoteWorkspacePreparer>();
        var olderCreated = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        await using (var db = f.Read())
        {
            var older = await db.AgentTasks.SingleAsync(t => t.Id == f.Task.Id);
            older.RunnerId = SeatRunnerId;
            older.CreatedAt = olderCreated;
            await db.SaveChangesAsync();
        }

        f.Task.RunnerId = SeatRunnerId;
        f.Task.CreatedAt = olderCreated;
        try
        {
            await DispatchQueuedAsync(f, TimeSpan.FromSeconds(45));
            await f.Queue.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var inspected = await LoadAsync(f, f.Task.Id);
            var guard = f.Queue.Peek(CardSiblingInspectionIntent.From(inspected, "master")).ShouldNotBeNull();
            guard.Hold.ShouldBeNull();
            guard.PendingKnown.ShouldBeTrue();
            f.Queue.Attempted(f.Task.Id).ShouldBeTrue();
            inspected.Status.ShouldBe(AgentTaskStatus.Queued);
            inspected.WorktreePath.ShouldBeNull();

            hold.Arm();
            await DispatchQueuedAsync(f, TimeSpan.FromMinutes(3));
            var solo = Shape(await LoadAsync(f, f.Task.Id), prep);
            OccupiesSeat(solo).ShouldBeTrue(
                $"the card-bound row alone on a free seat must be admitted ({solo})");
            hold.Release();
            await prep.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await ResetGateRowAsync(f, f.Task.Id);

            var sessionId = Guid.NewGuid();
            await using (var db = f.Read())
            {
                db.AgentSessions.Add(new AgentSession
                {
                    Id = sessionId, DefinitionName = "seat-occupant", Cwd = f.Repo.Path,
                    Status = SessionStatus.Running, RunnerId = SeatRunnerId,
                    RunnerStoreId = Guid.NewGuid(), RunnerCwd = f.Repo.Path,
                    StartedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
            }

            await DispatchQueuedAsync(f, TimeSpan.FromSeconds(45));
            await f.Queue.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var restored = await LoadAsync(f, f.Task.Id);
            var again = f.Queue.Peek(CardSiblingInspectionIntent.From(restored, "master")).ShouldNotBeNull();
            again.Hold.ShouldBeNull();
            again.PendingKnown.ShouldBeTrue();
            f.Queue.Attempted(f.Task.Id).ShouldBeTrue();
            restored.Status.ShouldBe(AgentTaskStatus.Queued);
            restored.WorktreePath.ShouldBeNull();
            restored.AgentSessionId.ShouldBeNull();
            prep.IsInFlight(f.Task.Id, out _).ShouldBeFalse();

            var newer = f.NewTask();
            newer.CardId = null;
            newer.RunnerId = SeatRunnerId;
            newer.CreatedAt = olderCreated.AddSeconds(2);
            newer.Title = "card-less seat contest";
            await using (var db = f.Read())
            {
                db.AgentTasks.Add(newer);
                await db.SaveChangesAsync();
            }

            await DispatchQueuedAsync(f, TimeSpan.FromSeconds(45));
            var heldOlder = await LoadAsync(f, f.Task.Id);
            var heldNewer = await LoadAsync(f, newer.Id);
            heldOlder.Status.ShouldBe(AgentTaskStatus.Queued);
            heldOlder.WorktreePath.ShouldBeNull();
            heldOlder.AgentSessionId.ShouldBeNull();
            heldNewer.Status.ShouldBe(AgentTaskStatus.Queued);
            heldNewer.WorktreePath.ShouldBeNull();
            heldNewer.AgentSessionId.ShouldBeNull();
            prep.IsInFlight(f.Task.Id, out _).ShouldBeFalse();
            prep.IsInFlight(newer.Id, out _).ShouldBeFalse();

            await using (var db = f.Read())
            {
                var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
                session.Status = SessionStatus.Stopped;
                session.EndedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }

            hold.Arm();
            await DispatchQueuedAsync(f, TimeSpan.FromMinutes(3));
            var admitted = Shape(await LoadAsync(f, f.Task.Id), prep);
            var waiting = Shape(await LoadAsync(f, newer.Id), prep);
            var cardlessWaiting = waiting.Status == AgentTaskStatus.Queued && !waiting.HasSession
                && !waiting.ClaimCommitted && !waiting.PrepOwner;
            (admitted == solo && cardlessWaiting).ShouldBeTrue(
                "after the seat is freed, the newer card-less row is admitted and the older card-bound row is still queued. "
                + $"older={admitted} newer={waiting} recorded={solo}");
        }
        finally
        {
            hold.Release();
        }

        await prep.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// CARD-2121 D-4. The fairness branch of <c>C1349_InspectionQueueRecovers</c>: the newest
    /// unattempted row is enqueued after 32 retained holds are consumed.
    /// </summary>
    [Test]
    public async Task UnattemptedInspection_IsEnqueued_AheadOfHeldRequeues()
    {
        await using var f = await SiblingInspectionFixture.CreateAsync();
        var ids = new List<Guid> { f.Task.Id };
        await using (var seed = f.Read())
        {
            for (var i = 1; i < 33; i++)
            {
                var row = f.NewTask();
                row.CreatedAt = row.CreatedAt.AddSeconds(i);
                seed.AgentTasks.Add(row);
                ids.Add(row.Id);
            }

            var source = await seed.AgentTasks.SingleAsync(t => t.Id == f.Source.Id);
            var pending = new AgentTaskLandRequest
            {
                Id = Guid.NewGuid(), TaskId = source.Id, State = LandRequestState.Queued,
                IsPending = true, RequestedAt = DateTime.UtcNow,
            };
            source.CurrentLandRequestId = pending.Id;
            seed.AgentTaskLandRequests.Add(pending);
            await seed.SaveChangesAsync();
        }

        f.Git.Block = true;
        await f.TickAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await f.Git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await f.Git.TwoEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        f.Queue.Outstanding.ShouldBe(32);
        f.Queue.Active.ShouldBe(2);
        f.Git.Blocked.ShouldBe(2);
        f.Queue.Attempted(ids.Last()).ShouldBeFalse();
        await f.TickAsync().WaitAsync(TimeSpan.FromSeconds(10));
        f.Git.Release.Task.IsCompleted.ShouldBeFalse();
        f.Queue.Outstanding.ShouldBe(32);
        f.Queue.Active.ShouldBe(2);
        f.Git.Block = false;
        f.Git.Release.TrySetResult();
        await WaitForSaturatedQueueAsync(f, "fairness");
        f.Git.HoldNextWave();
        await f.TickAsync().WaitAsync(TimeSpan.FromSeconds(10));
        f.Queue.Attempted(ids.Last()).ShouldBeTrue("the unattempted task must precede held requeues");
        f.Queue.Outstanding.ShouldBe(1);
        f.Queue.InFlight.ShouldBe(1);
        f.Git.Block = false;
        f.Git.Release.TrySetResult();
        await f.Queue.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task DispatchQueuedAsync(SiblingInspectionFixture f, TimeSpan budget)
    {
        await using var scope = f.Provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>()
            .DispatchQueuedAsync(CancellationToken.None).WaitAsync(budget);
    }

    private static async Task<AgentTask> LoadAsync(SiblingInspectionFixture f, Guid id)
    {
        await using var db = f.Read();
        return await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id);
    }

    private static async Task ResetGateRowAsync(SiblingInspectionFixture f, Guid taskId)
    {
        string? path;
        string? branch;
        await using (var db = f.Read())
        {
            var row = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            path = row.WorktreePath;
            branch = row.WorktreeBranch;
        }

        if (!string.IsNullOrWhiteSpace(path))
            await f.Repo.GitAsync("worktree", "remove", "--force", path);
        if (!string.IsNullOrWhiteSpace(branch))
            await f.Repo.GitAsync("branch", "-D", branch);
        await using var write = f.Read();
        var task = await write.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.Status = AgentTaskStatus.Queued;
        task.WorktreePath = null;
        task.WorktreeBranch = null;
        task.WorktreeBaseSha = null;
        task.WorktreeBaseRef = null;
        task.WorktreeBaseBranch = null;
        task.WorktreeBaseTaskId = null;
        task.WorktreeBaseSource = WorktreeBaseSource.Unset;
        task.RemoteWorktreePath = null;
        task.AgentSessionId = null;
        task.DispatchNotBeforeAt = null;
        task.RemotePrepFailures = 0;
        task.FailureReason = null;
        task.ProgressBaselineJson = null;
        task.DispatchedAt = null;
        task.ConcurrencyToken = Guid.NewGuid();
        await write.SaveChangesAsync();
    }

    private readonly record struct SeatShape(
        AgentTaskStatus Status, bool HasSession, bool ClaimCommitted, bool PrepOwner);

    private static SeatShape Shape(AgentTask row, RemoteWorkspacePreparer prep) => new(
        row.Status,
        row.AgentSessionId is not null,
        row.WorktreePath is not null || row.RemoteWorktreePath is not null,
        prep.IsInFlight(row.Id, out _));

    private static bool OccupiesSeat(SeatShape shape) =>
        shape.Status == AgentTaskStatus.Dispatched && shape.HasSession
        || shape.Status == AgentTaskStatus.Queued && !shape.HasSession && shape.ClaimCommitted && shape.PrepOwner;

    /// <summary>Holds <c>RemoteWorkspaceService.PushBranchAsync</c> on its first git read.</summary>
    private sealed class PrepHold
    {
        private TaskCompletionSource? _gate;
        public void Arm() => _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _gate?.TrySetResult();

        public async Task<LandingGitResult?> BeforeAsync(IReadOnlyList<string> args, CancellationToken ct)
        {
            if (args.Count != 2 || args[0] != "rev-parse" || args[1] != "HEAD")
                return null;
            var gate = _gate;
            if (gate is null)
                return null;
            await gate.Task.WaitAsync(ct);
            return new LandingGitResult(128, "", "remote prep held");
        }
    }

    private sealed class SeatDirectory : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local => null!;
        public ISessionRunnerClient Resolve(string? runnerId) => null!;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Available([]));
        public IReadOnlyList<string> KnownRunnerIds => [SeatRunnerId];
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public int? DeclaredCapacity(string runnerId) =>
            string.Equals(runnerId, SeatRunnerId, StringComparison.Ordinal) ? 1 : null;
    }

    private sealed class SeatPreparationStore(AppDbContext db) : IRemoteWorkspacePreparationStore
    {
        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
            db.AgentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);

        public Task<MirrorBindingExpectation?> BeginMirrorPreparationAsync(
            AgentTask task, string sha, string repository, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<WorkspaceSlotDecision> ResolveSlotDecisionAsync(
            AgentTask task, MirrorBindingExpectation? expectation, DateTime at, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> CaptureMirrorBindingAsync(
            CompletedCardWorkspaceBinding binding, CancellationToken ct, string? slotId, int? slotGeneration) =>
            throw new NotSupportedException();

        public Task<bool> RecordPathAsync(
            Guid taskId, int attempt, string? runnerId, string? path, CancellationToken ct, string? slotId, int? slotGeneration, Guid? preparationId) =>
            throw new NotSupportedException();

        public Task PublishReadyAsync(
            Guid taskId, int attempt, string? runnerId, IEventBus events, ILogger logger, CancellationToken ct) =>
            throw new NotSupportedException();

        public void RecordSlotDecisionCleared(
            Guid taskId, MirrorBindingExpectation expectation, WorkspaceSlotDecision decision, string refusal, DateTime now) =>
            throw new NotSupportedException();

        public void AddEvent(AgentTaskEvent entry) => db.AgentTaskEvents.Add(entry);

        public Task IncrementFailureAsync(Guid taskId, DateTime notBefore, CancellationToken ct) =>
            db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RemotePrepFailures, t => t.RemotePrepFailures + 1)
                .SetProperty(t => t.DispatchNotBeforeAt, notBefore), ct);
    }
}
