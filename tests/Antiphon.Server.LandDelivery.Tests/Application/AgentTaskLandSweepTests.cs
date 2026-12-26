using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0331 S2: the sweep re-enqueues pending lands this process does not hold.
/// Isolated schema, fake clock, real queue — no git.
/// </summary>
[Category("Integration")]
public class AgentTaskLandSweepTests
{
    [Test]
    [Arguments("first-parent")]
    [Arguments("merge")]
    [Arguments("different-owner-tip")]
    [Arguments("not-ancestor")]
    [Arguments("indirect-ancestor")]
    [Arguments("missing-patch")]
    [Arguments("unknown-patches")]
    [Arguments("unreadable")]
    [Arguments("wrong-target")]
    [Arguments("invalid-receipt")]
    [Arguments("replacement")]
    [Arguments("another-attempt")]
    public async Task Carrier_publication_closes_only_the_proven_pending_recovery(string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var owner = await SeedPendingAsync(db, startedAt: now, attempt: 1);
        owner.LandRequestedAt = now.AddDays(-2);
        var request = new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = owner.Id, RequestedAt = owner.LandRequestedAt.Value,
            State = LandRequestState.NeedsResolution, Attempt = 1, SchemaVersion = 2,
            ExpectedSourceSha = new string('a', 40), RecoveryMode = LandRecoveryMode.AdoptReviewedSource,
            RecoveryPatchesContained = scenario switch { "missing-patch" => false, "unknown-patches" => null, _ => true },
            RecoveryUncontainedPatches = scenario == "missing-patch" ? new string('b', 40) : "",
            RepositoryPathSnapshot = owner.RepoPath, SourceFullRefSnapshot = "refs/heads/" + owner.WorktreeBranch,
            TargetFullRefSnapshot = "refs/heads/master", ReplyTo = AgentTaskReplyTo.None,
        };
        owner.CurrentLandRequestId = request.Id;
        db.AgentTaskLandRequests.Add(request);
        var carrier = await SeedPendingAsync(db);
        carrier.Role = AgentTaskRole.Merge;
        carrier.LandRequestedAt = null;
        var op = new AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = carrier.Id, RepositoryPath = carrier.RepoPath!,
            CommonDirectory = "common", WorktreePath = carrier.WorktreePath!, GitDirectory = "git",
            SourceFullRef = "refs/heads/" + carrier.WorktreeBranch, OriginalSourceSha = Published,
            TargetFullRef = scenario == "wrong-target" ? "refs/heads/other" : "refs/heads/master",
            TargetBeforeSha = new string('b', 40), VerifiedSourceSha = Published,
            RemoteFingerprint = new string('c', 64), RemoteConfirmedAt = now, VerifiedAt = now,
            SourcePinned = true, TargetPinned = true, VerificationPassed = true,
            ObservedRemoteTargetSha = Published, ConfirmationMethod = "push-endpoint-read-fetch-ancestry",
            Phase = LandPhase.Complete, Publication = LandPublicationOutcome.Landed,
        };
        op.DestinationFullRef = op.TargetFullRef;
        op.RecoveryRefPrefix = $"refs/antiphon/land/{carrier.Id:N}/{op.Id:N}";
        if (scenario == "invalid-receipt") op.ConfirmationMethod = null;
        db.AgentTaskLandings.Add(op);
        await db.SaveChangesAsync();
        var replacementId = Guid.NewGuid();
        var git = new CarrierGit(scenario, owner.WorktreeBranch!, async () =>
        {
            db.Database.CurrentTransaction.ShouldBeNull();
            if (scenario is not ("replacement" or "another-attempt")) return;
            await using var other = CreateContext(schema);
            var previous = await other.AgentTaskLandRequests.SingleAsync();
            var current = await other.AgentTasks.SingleAsync(t => t.Id == owner.Id);
            if (scenario == "another-attempt")
            {
                previous.Attempt++;
                current.LandAttempt++;
                await other.SaveChangesAsync();
                return;
            }
            previous.IsPending = false;
            previous.State = LandRequestState.Superseded;
            await other.SaveChangesAsync();
            current.CurrentLandRequestId = replacementId;
            current.LandRequestedAt = now;
            other.AgentTaskLandRequests.Add(new AgentTaskLandRequest
            {
                Id = replacementId, TaskId = owner.Id, RequestedAt = now, State = LandRequestState.Queued,
            });
            await other.SaveChangesAsync();
        });
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue, clock, git: git);
        var census = new AgentTaskStore(db);
        (await census.LoadListCandidatesAsync(null, null, false, null, true, default)).Single().Id.ShouldBe(owner.Id);

        await land.SweepAsync(default);

        queue.PendingCount.ShouldBe(0);
        var pending = await census.LoadListCandidatesAsync(null, null, false, null, true, default);
        var stored = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id);
        if (scenario is "first-parent" or "merge")
        {
            stored.State.ShouldBe(LandRequestState.Superseded);
            stored.IsPending.ShouldBeFalse();
            pending.ShouldBeEmpty();
            (await new AgentTaskLandMonitorStore(db).ListPendingRequestIdsAsync(default)).ShouldBeEmpty();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == owner.Id);
            task.Status.ShouldBe(AgentTaskStatus.Succeeded);
            task.LandVerifyFilter.ShouldBeNull();
            await land.SweepAsync(default);
            var terminal = await db.AgentTaskEvents.AsNoTracking().SingleAsync();
            terminal.Id.ShouldBe(stored.TerminalEventId!.Value);
            terminal.Type.ShouldBe(AgentTaskEventType.LandSuperseded);
            terminal.IsLandTerminal.ShouldBeTrue();
            terminal.AgentTaskId.ShouldBe(owner.Id);
            terminal.LandRequestId.ShouldBe(request.Id);
            terminal.Detail.ShouldContain(Published);
            terminal.Detail.ShouldContain(carrier.Id.ToString("N"));
            var note = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync();
            note.SourceEventId.ShouldBe(terminal.Id);
            note.Kind.ShouldBe(LandNotificationKind.Outcome);
            note.State.ShouldBe(LandNotificationState.NotRequired);
            return;
        }
        pending.Single().CurrentLandRequestId.ShouldBe(scenario == "replacement" ? replacementId : request.Id);
        if (scenario == "replacement")
            (await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == replacementId)).State.ShouldBe(LandRequestState.Queued);
        else
        {
            stored.State.ShouldBe(LandRequestState.NeedsResolution);
            stored.IsPending.ShouldBeTrue();
            if (scenario == "another-attempt") stored.Attempt.ShouldBe(2);
        }
        stored.TerminalEventId.ShouldBeNull();
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeFalse();
        (await db.AgentTaskLandNotifications.AnyAsync()).ShouldBeFalse();
    }

    private static readonly string Published = new('d', 40);

    private sealed class CarrierGit(string scenario, string branch, Func<Task> duringWalk) : LandingGit, IRepositoryMutationLease
    {
        private readonly string _target = new('e', 40);
        private readonly string _other = new('f', 40);

        public override async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> args, CancellationToken ct)
        {
            switch (args[0])
            {
                case "fetch":
                    return new(0, "", "");
                case "rev-parse":
                    if (args[^1].Contains(branch, StringComparison.Ordinal))
                        return new(0, scenario == "different-owner-tip" ? _other : Published, "");
                    return new(0, _target, "");
                case "merge-base":
                    return new(scenario == "not-ancestor" || args[^1] != _target ? 1 : 0, "", "");
                case "rev-list":
                    await duringWalk();
                    return scenario switch
                    {
                        "unreadable" => new(128, "", "git_exit_128"),
                        "merge" => new(0, $"{_target} {_other} {Published}\n", ""),
                        "indirect-ancestor" => new(0, $"{_target} {_other}\n", ""),
                        _ => new(0, $"{_target} {Published}\n{Published} {_other}\n{_other}\n", ""),
                    };
                default: throw new InvalidOperationException(args[0]);
            }
        }

        public Task<RepositoryLease?> TryAcquireAsync(string repository, CancellationToken ct) =>
            Task.FromResult<RepositoryLease?>(new Lease(repository));
        public bool Owns(RepositoryLease lease, string commonDirectory) => lease.CommonDirectory == commonDirectory;
        private sealed class Lease(string repository) : RepositoryLease
        {
            public override string CommonDirectory => repository;
            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task a_pending_row_that_is_not_active_is_enqueued_with_no_event()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue);
        var task = await SeedPendingAsync(db);

        await land.SweepAsync(CancellationToken.None);

        queue.IsActive(task.Id).ShouldBeTrue();
        queue.PendingCount.ShouldBe(1);
        queue.TryDequeue(out var request).ShouldBeTrue();
        request.TaskId.ShouldBe(task.Id);
        request.VerifyFilter.ShouldBe("/*/Antiphon.Tests.Application/*/*");
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id)).ShouldBe(0);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldNotBeNull();
        stored.LandStartedAt.ShouldBeNull();
    }

    [Test]
    public async Task an_interrupted_attempt_warns_once_nulls_started_at_and_enqueues_once_across_two_passes()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var started = new DateTime(2026, 9, 3, 11, 0, 0, DateTimeKind.Utc);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 3, 12, 0, 0, TimeSpan.Zero));
        var land = CreateLand(db, queue, clock);
        var task = await SeedPendingAsync(db, startedAt: started, attempt: 1);

        await land.SweepAsync(CancellationToken.None);
        await land.SweepAsync(CancellationToken.None);

        queue.PendingCount.ShouldBe(1);
        var warning = await db.AgentTaskEvents.AsNoTracking()
            .SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning);
        warning.Detail.ShouldContain("Land attempt 1");
        warning.Detail.ShouldContain(started.ToString("u"));
        warning.Detail.ShouldContain("did not finish (server restarted); re-running.");
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandStartedAt.ShouldBeNull();
        stored.LandRequestedAt.ShouldNotBeNull();
        stored.LandAttempt.ShouldBe(1);
    }

    [Test]
    public async Task a_pending_hint_is_replaced_by_the_durable_request()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue);
        var task = await SeedPendingAsync(db);
        queue.TryEnqueue(task.Id, "already").ShouldBeTrue();

        await land.SweepAsync(CancellationToken.None);

        queue.PendingCount.ShouldBe(1);
        queue.TryDequeue(out var request).ShouldBeTrue();
        request.VerifyFilter.ShouldBe("/*/Antiphon.Tests.Application/*/*");
        request.RequestId.ShouldNotBeNull();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id)).ShouldBe(0);
    }

    [Test]
    public async Task a_blocked_pending_row_is_skipped()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue);
        var task = await SeedPendingAsync(db, status: AgentTaskStatus.Blocked);

        await land.SweepAsync(CancellationToken.None);

        queue.PendingCount.ShouldBe(0);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldNotBeNull();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id)).ShouldBe(0);
    }

    [Test]
    public async Task three_interrupted_attempts_refuse_and_do_not_enqueue()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var started = new DateTime(2026, 9, 3, 11, 0, 0, DateTimeKind.Utc);
        var land = CreateLand(db, queue, settings: new DelegationSettings { LandMaxAttempts = 3 });
        var task = await SeedPendingAsync(db, startedAt: started, attempt: 3);

        await land.SweepAsync(CancellationToken.None);

        queue.PendingCount.ShouldBe(0);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldBeNull();
        stored.LandStartedAt.ShouldBeNull();
        stored.LandAttempt.ShouldBe(3);
        var refused = await db.AgentTaskEvents.AsNoTracking()
            .SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.LandRefused);
        refused.Detail.ShouldContain("3 times");
        refused.Detail.ShouldContain(started.ToString("u"));
    }

    [Test]
    public async Task a_canceled_row_with_the_column_set_is_cleared_and_not_enqueued()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue);
        var task = await SeedPendingAsync(db, status: AgentTaskStatus.Canceled);

        await land.SweepAsync(CancellationToken.None);

        queue.PendingCount.ShouldBe(0);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldBeNull();
        stored.LandVerifyFilter.ShouldBeNull();
        stored.LandStartedAt.ShouldBeNull();
        (await db.AgentTaskEvents.CountAsync(e =>
            e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.LandRefused)).ShouldBe(0);
    }

    [Test]
    public async Task drain_keeps_replay_closed_when_the_scoped_service_throws()
    {
        var queue = new AgentTaskLandQueue();
        var id = Guid.NewGuid();
        queue.TryEnqueue(id, null).ShouldBeTrue();
        var hosted = new AgentTaskLandHostedService(
            queue, new ThrowingScopeFactory(), NullLogger<AgentTaskLandHostedService>.Instance);
        using var cts = new CancellationTokenSource();
        await hosted.StartAsync(cts.Token);
        queue.IsActive(id).ShouldBeTrue("a failed durable scan cannot consume a volatile hint");
        queue.TryDequeue(out _).ShouldBeFalse();
        queue.Capture(DateTime.UtcNow).Waiting.ShouldBeEmpty();
        await hosted.StopAsync(CancellationToken.None);
        cts.Cancel();
    }

    private static async Task<AgentTask> SeedPendingAsync(
        AppDbContext db,
        AgentTaskStatus status = AgentTaskStatus.Succeeded,
        DateTime? startedAt = null,
        int attempt = 0)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "land sweep task",
            Goal = "Land me.",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = "C:/tmp/land-sweep",
            RepoPath = "C:/tmp/land-sweep",
            WorktreePath = "C:/tmp/land-sweep-tree",
            WorktreeBranch = $"feat/card-task-{DelegationReportFormatter.Short(id)}",
            Status = status,
            ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
            LandRequestedAt = DateTime.UtcNow.AddMinutes(-2),
            LandVerifyFilter = "/*/Antiphon.Tests.Application/*/*",
            LandStartedAt = startedAt,
            LandAttempt = attempt,
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static AgentTaskLandService CreateLand(
        AppDbContext db,
        AgentTaskLandQueue queue,
        TimeProvider? clock = null,
        DelegationSettings? settings = null,
        CarrierGit? git = null)
    {
        clock ??= TimeProvider.System;
        var manager = new WorktreeManager(
            Options.Create(new GitSettings
            {
                WorktreeBasePath = Path.GetTempPath(),
                WorktreeStaleAfterDays = 7,
                WorktreeJanitorIntervalHours = 24,
            }),
            clock,
            NullLogger<WorktreeManager>.Instance);
        var worktrees = new DelegationWorktreeService(
            manager,
            new GitService(NullLogger<GitService>.Instance),
            NullLogger<DelegationWorktreeService>.Instance,
            new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance));
        var tasks = new AgentTaskService(
            new AgentTaskStore(db),
            new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(new DelegationSettings { MaxTasksPerRoot = 40, MaxDepth = 5 }),
            new MockEventBus(),
            new RecordingSessionStopper(),
            clock,
            NullLogger<AgentTaskService>.Instance);
        return new AgentTaskLandService(
            new AgentTaskLandStore(db), new EfUnitOfWork(db), new EfRowLocks(db), new EfSetBasedWriter(db),
            worktrees,
            tasks,
            queue,
            null!,
            new MockEventBus(),
            clock,
            Options.Create(settings ?? new DelegationSettings()),
            NullLogger<AgentTaskLandService>.Instance,
            leases: git, landingGit: git, gitSettings: Options.Create(new GitSettings()));
    }

    private static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    private sealed class ThrowingScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new ThrowingScope();

        private sealed class ThrowingScope : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;
            public object? GetService(Type serviceType) =>
                throw new InvalidOperationException("scope down");
            public void Dispose() { }
        }
    }
}
