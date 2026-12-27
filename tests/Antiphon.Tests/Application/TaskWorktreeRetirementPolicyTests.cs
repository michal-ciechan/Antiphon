using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class TaskWorktreeRetirementPolicyTests
{
    [Test]
    public async Task C459_TerminalRequired()
    {
        foreach (var status in new[] { AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked })
        {
            var world = new World(AgentTaskStatus.Succeeded);
            world.Task.Status = status;
            world.Tasks.Update(world.Task);
            var accepted = false;
            try
            {
                await world.Service.ReleaseAsync(world.Task.Id, world.ValidRelease(), world.Operator, CancellationToken.None);
                accepted = true;
            }
            catch (ConflictException ex)
            {
                ex.Code.ShouldBe("terminal_required");
            }

            accepted.ShouldBeFalse();
        }

        foreach (var status in new[] { AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled })
        {
            var world = new World(status);
            var released = await world.Service.ReleaseAsync(world.Task.Id, world.ValidRelease(), world.Operator, CancellationToken.None);
            released.State.ShouldBe(WorktreeRetirementState.Released);
        }
    }

    [Test]
    [Arguments("null")]
    [Arguments("below")]
    [Arguments("exact")]
    [Arguments("above")]
    public async Task C459_SettlingFloor(string age)
    {
        TimeSpan? completedAgo = age switch
        {
            "null" => null,
            "below" => TimeSpan.FromMinutes(119),
            "exact" => TimeSpan.FromMinutes(120),
            _ => TimeSpan.FromMinutes(120) + TimeSpan.FromMilliseconds(1),
        };
        var world = new World(AgentTaskStatus.Succeeded, completedAgo);
        if (age == "null")
        {
            world.Task.CompletedAt = null;
            world.Tasks.Update(world.Task);
        }

        if (age is "null" or "below")
        {
            var error = await Should.ThrowAsync<ConflictException>(() =>
                world.Service.ReleaseAsync(world.Task.Id, world.ValidRelease(), world.Operator, default));
            error.Code.ShouldBe("settling_floor");
        }
        else
        {
            var release = await world.Service.ReleaseAsync(world.Task.Id, world.ValidRelease(), world.Operator, default);
            release.State.ShouldBe(WorktreeRetirementState.Released);
        }
    }

    [Test]
    public async Task C459_MutationIsExcluded()
    {
        var world = new World(AgentTaskStatus.Succeeded);
        world.Task.Role = AgentTaskRole.Mutation;
        var (authorized, reason) = await world.Service.EvaluateEligibilityAsync(world.Task, null, CancellationToken.None);
        authorized.ShouldBeFalse();
        reason.ShouldBe("mutation_excluded");
    }

    [Test]
    public async Task C459_SourceLandingIsExcluded()
    {
        var world = new World(AgentTaskStatus.Succeeded);
        world.Task.SourceLandingOperationId = Guid.NewGuid();
        var (authorized, reason) = await world.Service.EvaluateEligibilityAsync(world.Task, null, CancellationToken.None);
        authorized.ShouldBeFalse();
        reason.ShouldBe("source_landing_excluded");
    }

    [Test]
    public async Task C459_RepairSourceIsExcluded()
    {
        var world = new World(AgentTaskStatus.Succeeded);
        world.Task.RepairSourceTaskId = Guid.NewGuid();
        var (authorized, reason) = await world.Service.EvaluateEligibilityAsync(world.Task, null, CancellationToken.None);
        authorized.ShouldBeFalse();
        reason.ShouldBe("repair_source_excluded");
    }

    private sealed class World
    {
        private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        public World(AgentTaskStatus status, TimeSpan? completedAgo = null)
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
            var database = new InMemoryDatabase();
            var work = database.OpenUnitOfWork();
            Tasks = database.Table(new InMemoryRows<AgentTask>(task => task.Id), task => task.Id);
            var id = Guid.NewGuid();
            var leaf = $"card-task-{id:N}"[..18];
            var root = Path.Combine(Path.GetTempPath(), "retirement-policy");
            Task = new AgentTask
            {
                Id = id, RootTaskId = id, Attempt = 1, ConcurrencyToken = Guid.NewGuid(),
                Title = "retire", Goal = "retire", Result = "done", Kind = AgentTaskKind.Worker,
                Status = status, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
                CompletedAt = clock.GetUtcNow().UtcDateTime - (completedAgo ?? TimeSpan.FromHours(3)),
                WorkingDirectory = Path.Combine(root, leaf), RepoPath = root,
                WorktreePath = Path.Combine(root, leaf), WorktreeBranch = "feat/" + leaf,
                MergeTargetRef = "master", WorktreeBaseSha = Sha,
            };
            Tasks.Insert(Task);
            Service = new TaskWorktreeRetirementService(
                new ReleaseStore(work, Tasks), work, new InMemoryRowLocks(work), new UnusedWorkspaceContext(),
                clock, Options.Create(new WorktreeResidueSettings { MinSettledMinutes = 120 }),
                Options.Create(new GitSettings { WorktreeBasePath = root, DefaultBranch = "master" }),
                NullLogger<TaskWorktreeRetirementService>.Instance);
        }

        public AgentTask Task { get; }
        public InMemoryRows<AgentTask> Tasks { get; }
        public TaskWorktreeRetirementService Service { get; }
        public AgentTaskService.Caller Operator { get; } = new(null, null, "");
        public ReleaseWorktreeRetirementRequest ValidRelease() =>
            new(Task.ConcurrencyToken, Sha, null, true, "reviewed no further use");
    }

    internal sealed class ReleaseStore : ITaskWorktreeRetirementStore
    {
        private readonly InMemoryRows<AgentTask> _tasks;
        private readonly InMemoryRows<TaskWorktreeRetirement> _releases;
        private readonly List<TaskWorktreeRetirement> _pending = [];

        public ReleaseStore(InMemoryUnitOfWork work, InMemoryRows<AgentTask> tasks)
        {
            _tasks = tasks;
            _releases = work.Database.Table(new InMemoryRows<TaskWorktreeRetirement>(row => row.Id), row => row.Id);
            work.Participate(() =>
            {
                foreach (var release in _pending) _releases.Insert(release);
                _pending.Clear();
            }, _pending.Clear);
        }

        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(_tasks.FirstOrDefault(task => task.Id == taskId));

        public Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct) => FindTaskAsync(taskId, ct);

        public Task<TaskWorktreeRetirement?> FindActiveForUpdateAsync(Guid taskId, int attempt, CancellationToken ct) =>
            Task.FromResult(_releases.FirstOrDefault(row => row.TaskId == taskId && row.TaskAttempt == attempt && row.Active));

        public Task<IReadOnlyList<RetirementWorkspaceOwner>> ListWorkspaceOwnersAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RetirementWorkspaceOwner>>(_tasks.Snapshot()
                .Where(task => task.WorktreePath is not null)
                .Select(task => new RetirementWorkspaceOwner(task.Id, task.WorktreePath, task.WorktreeBranch))
                .ToList());

        public Task<bool> HasRecoveryDebtAsync(Guid taskId, CancellationToken ct) => Task.FromResult(false);

        public void AddRelease(TaskWorktreeRetirement row) => _pending.Add(row);

        public Task<TaskWorktreeRetirement?> FindReleaseAsync(Guid taskId, Guid retirementId, CancellationToken ct) => throw new NotSupportedException();

        public Task<WorktreeResidueRun?> FindRunAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> CountCandidatesAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<WorktreeResidueRunCandidate>> ReadCandidatesAsync(Guid runId, int skip, int limit, CancellationToken ct) => throw new NotSupportedException();

        public Task<TaskWorktreeRetirement?> ReadActiveAsync(Guid taskId, int attempt, CancellationToken ct) => throw new NotSupportedException();

        public Task<TaskWorktreeRetirement> RefreshReleaseAsync(TaskWorktreeRetirement retirement, CancellationToken ct) => Task.FromResult(retirement);

        public Task<bool> HasCompletedRemovalAsync(Guid retirementId, Guid durableIntent, Guid durableAttempt, bool branchRemoved, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct) =>
            Task.FromResult(_tasks.Snapshot().Any(t => t.FollowUpOfTaskId == taskId && statuses.Contains(t.Status)));

        public Task<WorktreeResidueCandidateCursor?> ReadCursorAsync(string key, CancellationToken ct) => Task.FromResult<WorktreeResidueCandidateCursor?>(null);

        public Task<string?> ReadRunnerIdAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();

        public Task<AgentTask?> RefreshTaskAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();

        public Task<TaskWorktreeRetirementAttempt?> FindLatestAttemptAsync(Guid retirementId, CancellationToken ct) => Task.FromResult<TaskWorktreeRetirementAttempt?>(null);

        public void DetachRelease(TaskWorktreeRetirement row) => throw new NotSupportedException();

        public void AddAttempt(TaskWorktreeRetirementAttempt attempt) { }
    }

    internal sealed class UnusedWorkspaceContext : ITaskWorkspaceContextReader
    {
        public Task<TaskWorkspaceContext> ResolveAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();

        public Task<TaskWorkspaceContext> RequireRemoteExecutionAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();
    }
}
