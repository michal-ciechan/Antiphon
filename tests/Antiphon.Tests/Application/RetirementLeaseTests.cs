using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class RetirementLeaseTests
{
    [Test]
    public async Task Progress_pin_names_its_task_and_acquisition_in_the_hold_and_warning()
    {
        using var w = new World();
        var owner = Guid.NewGuid();
        var start = w.Clock.GetUtcNow();
        RepositoryLeaseOwner? observed = null;
        var git = new ControlledTaskProgressGit(w.Leases)
        {
            BeforeCommand = async (_, args) =>
            {
                if (args[0] == "update-ref")
                {
                    w.Clock.Advance(TimeSpan.FromSeconds(301));
                    observed = await w.Leases.FindOwnerAsync(w.Git.Repository, default);
                }
                return new LandingGitResult(0, "", "");
            },
        };
        await git.PinBaselineAsync(w.Git.Repository, owner, "primary", new string('b', 40), default);

        observed.ShouldNotBeNull();
        observed.State.ShouldBe(RepositoryLeaseOwnerState.Known);
        var held = DispatchHoldDetails.LeaseHeldByOwner(observed.TaskId, observed.Purpose, observed.AcquiredAt);
        var aged = DispatchHoldDetails.Escalation(DispatchHoldDetails.WarningPrefix, 301,
            start.UtcDateTime, start.UtcDateTime, held, 1, 2, []);
        foreach (var text in new[] { held, aged })
        {
            text.ShouldContain(owner.ToString("N"));
            text.ShouldContain("purpose=progress-pin");
            text.ShouldContain($"acquired={start:O}");
        }
        w.Log.Entries.ShouldHaveSingleItem().Message.ShouldContain($"{start:O}");
    }

    [Test]
    public async Task Late_dispatch_cancels_a_slow_command_admission_before_the_worktree_changes()
    {
        using var w = new World();
        var dispatch = new RepositoryLeaseOwnerTag(Guid.NewGuid(), RepositoryLeasePurposes.Dispatch);
        w.BeforeIntent = token =>
        {
            w.Clock.Advance(TimeSpan.FromSeconds(31));
            token.IsCancellationRequested.ShouldBeFalse("an uncontended claim can continue");
            w.Waiters.Register(w.Git.CommonDir, dispatch.TaskId!.Value, dispatch.Purpose, w.Clock.GetUtcNow());
            w.Clock.Advance(TimeSpan.FromSeconds(1));
            token.IsCancellationRequested.ShouldBeTrue("command admission must observe late dispatch contention");
            token.ThrowIfCancellationRequested();
        };

        (await w.RetireAsync()).Residue.ShouldBe("repository_lease_required");
        w.Removed.ShouldBeEmpty();
        await using var started = await w.AcquireAsync(dispatch);
        started.ShouldNotBeNull();
    }

    [Test]
    [Arguments(RepositoryLeasePurposes.Dispatch)]
    [Arguments(RepositoryLeasePurposes.WorktreeSettlement)]
    [Arguments(RepositoryLeasePurposes.Land)]
    public async Task Waiting_owner_gets_the_gap_between_removals(string purpose)
    {
        using var w = new World();
        var next = new RepositoryLeaseOwnerTag(Guid.NewGuid(), purpose);
        w.OnRemove = async () =>
        {
            (await w.AcquireAsync(next)).ShouldBeNull();
            // Dispatch and settlement already register on refusal. Landing must advertise its own wait.
            if (purpose != RepositoryLeasePurposes.Land)
                w.Waiters.Register(w.Git.CommonDir, next.TaskId!.Value, purpose, w.Clock.GetUtcNow());
        };
        (await w.RetireAsync()).ShouldBe(WorktreeRemoval.Clean);
        w.OnRemove = null;
        var second = w.RetireAsync();
        w.Removed.Count.ShouldBe(1);
        second.IsCompleted.ShouldBeFalse();
        if (purpose == RepositoryLeasePurposes.Land)
            w.Waiters.DecideYield(w.Git.CommonDir, Guid.NewGuid(), w.Clock.GetUtcNow(), 5)
                .Outcome.ShouldBe(LandYieldOutcome.Proceed, "a land must not yield to itself");
        await using (var lease = await w.AcquireAsync(next))
        {
            lease.ShouldNotBeNull();
            if (purpose != RepositoryLeasePurposes.Land) w.Waiters.Clear(next.TaskId!.Value);
            w.Waiters.Any(w.Git.CommonDir).ShouldBeFalse();
            w.Clock.Advance(TimeSpan.FromSeconds(1));
            second.IsCompleted.ShouldBeFalse("the waiter cleared on acquisition and still owns the lease");
        }
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        (await second).ShouldBe(WorktreeRemoval.Clean);
        w.Removed.Distinct().Count().ShouldBe(2);
    }

    [Test]
    public async Task One_budget_survives_waiter_churn_and_other_repositories_do_not_block()
    {
        using var w = new World();
        var id = Guid.NewGuid();
        w.Waiters.Register(w.Git.Remote, id, RepositoryLeasePurposes.Dispatch, w.Clock.GetUtcNow());
        (await w.RetireAsync()).ShouldBe(WorktreeRemoval.Clean);
        w.Waiters.Register(w.Git.CommonDir, id, RepositoryLeasePurposes.Dispatch, w.Clock.GetUtcNow());
        var pending = w.RetireAsync();
        w.Clock.Advance(TimeSpan.FromSeconds(4));
        pending.IsCompleted.ShouldBeFalse();
        w.Waiters.Clear(id);
        w.Waiters.Register(w.Git.CommonDir, Guid.NewGuid(), RepositoryLeasePurposes.WorktreeSettlement, w.Clock.GetUtcNow());
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        (await pending).ShouldBe(WorktreeRemoval.Clean);
        w.Waiters.Any(w.Git.CommonDir).ShouldBeTrue();
    }

    [Test]
    public async Task Hold_detail_names_the_job_and_task_during_removal()
    {
        using var w = new World();
        w.OnRemove = async () =>
        {
            var owner = (await w.Leases.FindOwnerAsync(w.Git.Repository, default)).ShouldNotBeNull();
            owner.State.ShouldBe(RepositoryLeaseOwnerState.Known);
            var detail = DispatchHoldDetails.LeaseHeldByOwner(owner.TaskId, owner.Purpose, owner.AcquiredAt);
            detail.ShouldContain("desktop-legacy-release");
            detail.ShouldContain(w.Removed.Single().ToString("N"));
        };
        (await w.RetireAsync()).ShouldBe(WorktreeRemoval.Clean);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Only_holds_over_thirty_seconds_log_once_on_release(bool taskBound)
    {
        using var w = new World();
        var tag = new RepositoryLeaseOwnerTag(Guid.NewGuid(), RepositoryLeasePurposes.Dispatch);
        await using (var shortLease = await w.AcquireAsync(tag))
        {
            shortLease.ShouldNotBeNull();
            w.Clock.Advance(TimeSpan.FromSeconds(30));
        }
        w.Log.Entries.ShouldBeEmpty();
        if (!taskBound) tag = new(null, RepositoryLeasePurposes.StartRefFetch);
        var held = (await w.AcquireAsync(tag)).ShouldNotBeNull();
        w.Clock.Advance(TimeSpan.FromSeconds(31));
        await held.DisposeAsync();
        await held.DisposeAsync();
        var message = w.Log.Entries.ShouldHaveSingleItem().Message;
        message.ShouldContain("31.000s");
        message.ShouldContain(tag.Purpose);
        if (taskBound) message.ShouldContain(tag.TaskId!.Value.ToString());
    }

    [Test]
    public async Task Abandoned_land_refusal_does_not_delay_retirement_after_the_cap()
    {
        using var w = new World();
        var land = new RepositoryLeaseOwnerTag(Guid.NewGuid(), RepositoryLeasePurposes.Land);
        await using (var held = await w.AcquireAsync(new RepositoryLeaseOwnerTag(Guid.NewGuid(), RepositoryLeasePurposes.Dispatch)))
        {
            held.ShouldNotBeNull();
            (await w.AcquireAsync(land)).ShouldBeNull();
        }

        w.Waiters.Any(w.Git.CommonDir).ShouldBeTrue();
        // The world cap is five seconds. Past it, only the age-out lets the next retirement finish.
        w.Clock.Advance(TimeSpan.FromSeconds(6));
        var before = w.Clock.GetUtcNow();
        var retired = w.RetireAsync();
        (await retired.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(WorktreeRemoval.Clean);
        w.Clock.GetUtcNow().ShouldBe(before);
    }

    [Test]
    public async Task Refreshing_land_refusal_keeps_retirement_yielding_past_the_cap()
    {
        using var w = new World();
        var land = new RepositoryLeaseOwnerTag(Guid.NewGuid(), RepositoryLeasePurposes.Land);
        await using (var held = await w.AcquireAsync(new RepositoryLeaseOwnerTag(Guid.NewGuid(), RepositoryLeasePurposes.Dispatch)))
        {
            held.ShouldNotBeNull();
            (await w.AcquireAsync(land)).ShouldBeNull();
            w.Clock.Advance(TimeSpan.FromSeconds(3));
            (await w.AcquireAsync(land)).ShouldBeNull();
            w.Clock.Advance(TimeSpan.FromSeconds(3));
            (await w.AcquireAsync(land)).ShouldBeNull();
        }

        var retired = w.RetireAsync();
        retired.IsCompleted.ShouldBeFalse();
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        retired.IsCompleted.ShouldBeFalse();
        w.Clock.Advance(TimeSpan.FromSeconds(4));
        (await retired).ShouldBe(WorktreeRemoval.Clean);
    }

    private sealed class World : IWorktreeManager, IRetirementCommandJournal, IDisposable
    {
        public ControlledLandingGit Git { get; } = new();
        public FakeTimeProvider Clock { get; } = new();
        public ListLogger<RepositoryMutationLease> Log { get; } = new();
        public RepositoryLeaseWaiters Waiters { get; }
        public IRepositoryMutationLease Leases { get; }
        public List<Guid> Removed { get; } = [];
        public Action<CancellationToken>? BeforeIntent { get; set; }
        public Func<Task>? OnRemove { get; set; }
        private readonly InMemoryRows<AgentTask> _tasks = new(t => t.Id);
        private readonly TaskWorktreeRetirementService _service;

        public World()
        {
            Waiters = new(Options.Create(new DelegationSettings { LandYieldToDispatchMaxSeconds = 5 }), Clock);
            Leases = new RepositoryMutationLease(Git, leaseWaiters: Waiters, clock: Clock, logger: Log);
            var work = new InMemoryDatabase().OpenUnitOfWork();
            _service = new(new TaskWorktreeRetirementPolicyTests.ReleaseStore(work, _tasks), work,
                new InMemoryRowLocks(work), new TaskWorktreeRetirementPolicyTests.UnusedWorkspaceContext(),
                Clock, Options.Create(new WorktreeResidueSettings()), Options.Create(new GitSettings()),
                NullLogger<TaskWorktreeRetirementService>.Instance, commands: this, worktrees: this, leases: Leases,
                legacyRelease: new MutableMonitor<WorktreeLegacyReleaseSettings>(new()), leaseWaiters: Waiters);
        }

        public Task<RepositoryLease?> AcquireAsync(RepositoryLeaseOwnerTag tag) =>
            Leases.TryAcquireAsync(Git.Repository, tag, default);

        public Task<WorktreeRemoval> RetireAsync()
        {
            var id = Guid.NewGuid();
            _tasks.Insert(new AgentTask { Id = id, Status = AgentTaskStatus.Succeeded, Result = "done" });
            return _service.TryRetireAsync(new TaskWorktreeRetirement
            {
                Id = Guid.NewGuid(), TaskId = id, CallerIdentity = TaskWorktreeRetirementService.SystemCallerIdentity,
                RepositoryPath = Git.Repository, CommonDirectory = Git.CommonDir, ReportDigest = "recorded",
                WorktreePath = Path.Combine(Git.Root, $"card-task-{id:N}"),
            }, null, default);
        }

        public async Task<WorktreeRemoval> TryRemoveAsync(WorktreeRemovalRequest request, CancellationToken ct)
        {
            Leases.Owns(request.Lease, Git.CommonDir).ShouldBeTrue();
            Removed.Add(request.Source.TaskId);
            if (OnRemove is not null) await OnRemove();
            return WorktreeRemoval.Clean;
        }

        public void Dispose() => Git.Dispose();
        public Task<bool> TryCommitIntentAsync(Guid attemptId, Guid commandId, CancellationToken ct)
        {
            BeforeIntent?.Invoke(ct);
            return Task.FromResult(true);
        }
        public Task RecordComponentAsync(Guid attemptId, bool? directory, bool? registration, bool? branch, string? residue, CancellationToken ct) => Task.CompletedTask;
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => throw new NotSupportedException();
        public Task TouchAsync(string worktreePath, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> PruneStaleAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
