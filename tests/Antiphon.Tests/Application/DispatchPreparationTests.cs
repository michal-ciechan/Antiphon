using System.Data.Common;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class DispatchPreparationTests
{
    private const string Message = "Include the deferred invoice.";

    [Test]
    public Task Cancel_during_checkout_wins_and_removes_only_the_new_checkout() => DuringCheckoutAsync("cancel");

    [Test]
    public Task Refinement_during_checkout_reaches_the_dispatched_brief() => DuringCheckoutAsync("refine");

    [Test]
    public Task Competing_dispatch_cannot_cut_or_launch_twice() => DuringCheckoutAsync("compete");

    [Test]
    public async Task Cancel_waiting_on_the_final_claim_stops_the_session_that_launched()
    {
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("c2828", "seed.txt", "seed\n");
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var sink = new RemoteWorkspacePreparerFixture.RecordingLaunchSink();
        var stopper = new RecordingSessionStopper { StopsSessionsIn = schema.ConnectionString };
        var boundary = new FinalClaim();
        var waiter = new ResumeAfterLaunch();
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, repo.WorktreeRoot,
            clock: clock, boundary: boundary, interceptor: waiter, configure: services =>
            {
                services.AddSingleton<IAgentTaskLaunchSink>(sink);
                services.AddSingleton<IDelegateSessionStopper>(stopper);
            });
        await using var caller = provider.CreateAsyncScope();
        var db = caller.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await SeedAsync(db, repo.Path);
        task.ReplyTo = AgentTaskReplyTo.Session;
        task.ParentSessionId = Guid.NewGuid();
        // Model an uninterrupted create. Restart recovery would need another task write before enqueue.
        var (token, hash) = AgentTaskService.NewToken();
        task.TokenHash = hash;
        await db.SaveChangesAsync();
        await db.Database.OpenConnectionAsync();
        var pid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
        await using var owner = provider.CreateAsyncScope();
        var claim = owner.ServiceProvider.GetRequiredService<AppDbContext>();
        Task<AgentTaskSummaryDto>? cancel = null;
        boundary.OnClaim = async () =>
        {
            cancel = caller.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(task.Id, default);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!(await claim.Database.SqlQuery<bool>(
                       $"SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS \"Value\"")
                       .SingleAsync(deadline.Token)))
            {
                if (cancel.IsCompleted) throw new InvalidOperationException($"Cancel did not wait: {await cancel}");
                await Task.Delay(10, deadline.Token);
            }
            // Let PostgreSQL grant the lock, then resume the caller after the launch handoff.
            waiter.Caller = db;
        };

        AgentTaskDispatcher.DispatchOneResult result;
        AgentTaskSummaryDto? response = null;
        try
        {
            AgentTaskService.RawTokens[task.Id] = token;
            result = await owner.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchOneAsync(task, default);
        }
        finally
        {
            AgentTaskService.RawTokens.TryRemove(task.Id, out _);
            waiter.Launched.TrySetResult();
            if (cancel is not null) response = await cancel;
        }

        result.ShouldBe(AgentTaskDispatcher.DispatchOneResult.Dispatched);
        sink.Specs.Count.ShouldBe(1);
        var session = await db.AgentSessions.AsNoTracking().SingleAsync();
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync();
        stored.Status.ShouldBe(AgentTaskStatus.Canceled);
        stored.AgentSessionId.ShouldBe(session.Id);
        response.ShouldNotBeNull().Status.ShouldBe(AgentTaskStatus.Canceled);
        var canceled = await db.AgentTaskEvents.SingleAsync(e => e.Type == AgentTaskEventType.Canceled);
        if (session.Status == SessionStatus.Starting)
        {
            var evidence = $"returned session={response.AgentSessionId}, event={canceled.Detail}, stops={stopper.Killed.Count}";
            foreach (var seconds in new[] { 119, 1, 3600, 3600 })
            {
                clock.Advance(TimeSpan.FromSeconds(seconds));
                await using var sweep = provider.CreateAsyncScope();
                var dispatcher = sweep.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
                var retire = await dispatcher.RetireIdleWarmAgentsAsync(default);
                var release = await dispatcher.ReleaseUnownedPoolDelegatesAsync(default);
                evidence += $" +{seconds}s: janitor={retire}, release={release}, " +
                    $"session={await db.AgentSessions.Select(s => s.Status).SingleAsync()}, " +
                    $"idle={await db.Agents.Select(a => a.PoolIdleSince).SingleOrDefaultAsync():O}, " +
                    $"caller notes={await db.AgentTaskLandNotifications.CountAsync()}, " +
                    $"messages={await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == task.ParentSessionId)}";
                if (seconds == 3600 && !await db.TranscriptEntries.AnyAsync())
                {
                    db.TranscriptEntries.Add(new TranscriptEntry
                    {
                        Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Kind = TranscriptKinds.TurnEnd,
                        StopReason = "end_turn", CreatedAt = clock.GetUtcNow().UtcDateTime,
                    });
                    await db.SaveChangesAsync();
                }
            }
            session.Status.ShouldBe(SessionStatus.Stopped, evidence);
        }
        session.Status.ShouldBe(SessionStatus.Stopped);
        stopper.Killed.ShouldBe([session.Id]);
        response.AgentSessionId.ShouldBe(session.Id);
        canceled.Detail.ShouldBe("Canceled.");
    }

    [Test]
    [Arguments("cancel")]
    [Arguments("reroute")]
    [Arguments("escalate")]
    public async Task Long_claim_refuses_the_write_without_changing_the_task(string action)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, Path.GetTempPath());
        await using var owner = provider.CreateAsyncScope();
        var db = owner.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await SeedAsync(db, Path.GetTempPath());
        await using var claim = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"AgentTasks\" WHERE \"Id\" = {task.Id} FOR UPDATE");
        await using var caller = provider.CreateAsyncScope();
        var service = caller.ServiceProvider.GetRequiredService<AgentTaskService>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var refusal = await Should.ThrowAsync<ConflictException>(() => action switch
        {
            "cancel" => service.CancelAsync(task.Id, deadline.Token),
            "reroute" => service.RerouteAsync(task.Id, AgentKind.ClaudeCode, AgentModelLevel.High, deadline.Token),
            "escalate" => service.EscalateAsync(task.Id, AgentModelLevel.High, deadline.Token),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        });
        refusal.StatusCode.ShouldBe(409);
        refusal.Message.ShouldContain("being prepared");
        refusal.Message.ShouldContain("Retry");
        await claim.RollbackAsync();
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync();
        stored.ConcurrencyToken.ShouldBe(task.ConcurrencyToken);
        stored.Status.ShouldBe(AgentTaskStatus.Queued);
        stored.ModelLevel.ShouldBe(AgentModelLevel.Medium);
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeFalse();
    }

    private sealed class FinalClaim : LandDeliveryBoundary
    {
        public Func<Task> OnClaim { private get; set; } = null!;

        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct) =>
            boundary == "dispatch-warning-claim-before-commit" ? OnClaim() : Task.CompletedTask;
    }

    private sealed class ResumeAfterLaunch : DbCommandInterceptor
    {
        public DbContext? Caller { get; set; }
        public TaskCompletionSource Launched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData data,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (data.Context == Caller) await Launched.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    [Test]
    public async Task Contended_queued_refinement_is_refused_without_recording_acceptance()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, Path.GetTempPath());
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await SeedAsync(db, Path.GetTempPath());
        await using var claim = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"AgentTasks\" WHERE \"Id\" = {task.Id} FOR UPDATE");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var refusal = await Should.ThrowAsync<ConflictException>(() =>
            provider.GetRequiredService<AgentTaskReplyService>().RefineAsync(task.Id, Message, deadline.Token));
        refusal.StatusCode.ShouldBe(409);
        refusal.Message.ShouldContain("being prepared");
        refusal.Message.ShouldContain("message was not taken");
        await claim.RollbackAsync();
        (await db.AgentTasks.AsNoTracking().SingleAsync()).Goal.ShouldNotContain(Message);
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeFalse();
    }

    private static async Task DuringCheckoutAsync(string action)
    {
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("c2817", "seed.txt", "seed\n");
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sink = new RemoteWorkspacePreparerFixture.RecordingLaunchSink();
        var entered = new TaskCompletionSource<WorktreeInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, repo.WorktreeRoot,
            worktreeFactory: sp => new SlowCheckout(new WorktreeManager(
                sp.GetRequiredService<IOptions<GitSettings>>(), TimeProvider.System, NullLogger<WorktreeManager>.Instance,
                leases: sp.GetRequiredService<IRepositoryMutationLease>(), landingGit: sp.GetRequiredService<ILandingGit>()),
                entered, release.Task),
            configure: services => services.AddSingleton<IAgentTaskLaunchSink>(sink));
        await using var caller = provider.CreateAsyncScope();
        var db = caller.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await SeedAsync(db, repo.Path);
        async Task<AgentTaskDispatcher.DispatchOneResult> DispatchAsync(AgentTask snapshot)
        {
            await using var scope = provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchOneAsync(snapshot, default);
        }

        var dispatch = DispatchAsync(task);
        WorktreeInfo checkout;
        try
        {
            await Task.WhenAny(dispatch, entered.Task);
            if (dispatch.IsCompleted) throw new InvalidOperationException($"Checkout was bypassed: {await dispatch}");
            checkout = await entered.Task;
            Directory.Exists(checkout.Path).ShouldBeTrue();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            switch (action)
            {
                case "cancel":
                    await caller.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(task.Id, deadline.Token);
                    break;
                case "refine":
                    await provider.GetRequiredService<AgentTaskReplyService>().RefineAsync(task.Id, Message, deadline.Token);
                    break;
                case "compete":
                    (await DispatchAsync(task)).ShouldBe(AgentTaskDispatcher.DispatchOneResult.HeldOnLease);
                    break;
            }
        }
        finally
        {
            release.TrySetResult();
            await dispatch;
        }

        var stored = await db.AgentTasks.AsNoTracking().SingleAsync();
        if (action == "cancel")
        {
            stored.Status.ShouldBe(AgentTaskStatus.Canceled);
            stored.WorktreePath.ShouldBeNull();
            Directory.Exists(checkout.Path).ShouldBeFalse();
            (await repo.GitReadAsync("worktree", "list", "--porcelain")).ShouldNotContain(checkout.Branch);
            (await repo.GitReadAsync("branch", "--list", checkout.Branch)).Trim().ShouldBeEmpty();
            (await db.AgentSessions.AnyAsync()).ShouldBeFalse();
            sink.Specs.ShouldBeEmpty();
            return;
        }

        if (action == "refine")
        {
            stored.Goal.ShouldContain(Message);
            if (stored.Status == AgentTaskStatus.Queued)
                (await DispatchAsync(stored)).ShouldBe(AgentTaskDispatcher.DispatchOneResult.Dispatched);
            var body = (await db.SessionQueuedMessages.SingleAsync()).Body;
            // FitBriefForTyping writes a local spill in the task's working directory.
            var path = Path.Combine(stored.WorkingDirectory, ".antiphon", $"task-{DelegationReportFormatter.Short(task.Id)}-brief.md");
            if (File.Exists(path))
            {
                body.ShouldContain(path);
                body = await File.ReadAllTextAsync(path);
            }
            body.ShouldContain("Read the notes.");
            body.ShouldContain(Message);
        }
        else (await dispatch).ShouldBe(AgentTaskDispatcher.DispatchOneResult.Dispatched);
        (await db.AgentSessions.CountAsync()).ShouldBe(1);
        sink.Specs.Count.ShouldBe(1);
    }

    private static async Task<AgentTask> SeedAsync(AppDbContext db, string repo)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "Prepare", Goal = "Read the notes.",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Docs, AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Worktree, RepoPath = repo,
            WorkingDirectory = repo, Status = AgentTaskStatus.Queued, ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow, ConcurrencyToken = Guid.NewGuid(),
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private sealed class SlowCheckout(IWorktreeManager inner, TaskCompletionSource<WorktreeInfo> entered,
        Task release) : IWorktreeManager
    {
        public async Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef,
            RepositoryLease lease, string? branch, CancellationToken ct)
        {
            var info = await inner.CreateAsync(repoPath, cardId, baseRef, lease, branch, ct);
            entered.TrySetResult(info);
            await release.WaitAsync(ct);
            return info;
        }

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            inner.ListAsync(repoPath, ct);
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => throw new NotSupportedException();
        public Task TouchAsync(string worktreePath, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> PruneStaleAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
