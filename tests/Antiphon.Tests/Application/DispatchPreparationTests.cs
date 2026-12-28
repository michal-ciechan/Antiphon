using System.Data.Common;
using System.Diagnostics;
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
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class DispatchPreparationTests
{
    private const string Message = "Include the deferred invoice.";
    private const string MissingDefault = "missing-c2852";

    [Test]
    public Task Cancel_during_checkout_wins_and_removes_only_the_new_checkout() => DuringCheckoutAsync("cancel");

    [Test]
    public Task Close_during_checkout_is_seen_by_the_final_claim() => DuringCheckoutAsync("close");

    [Test]
    public Task Refinement_during_checkout_reaches_the_dispatched_brief() => DuringCheckoutAsync("refine");

    [Test]
    public Task Competing_dispatch_cannot_cut_or_launch_twice() => DuringCheckoutAsync("compete");

    [Test]
    [Arguments("refine", "ls-remote")]
    [Arguments("cancel", "ls-remote")]
    [Arguments("settle", "ls-remote")]
    [Arguments("compete", "ls-remote")]
    [Arguments("close", "update-ref")]
    public async Task C2848_queued_actions_finish_during_baseline_capture(string action, string pause)
    {
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("c2848", "seed.txt", "seed\n");
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sink = new RemoteWorkspacePreparerFixture.RecordingLaunchSink();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, repo.WorktreeRoot,
            defaultBranch: MissingDefault,
            configure: services =>
            {
                services.AddSingleton<IAgentTaskLaunchSink>(sink);
                // Retry can retire the first agent only after the stop closes its session.
                services.AddSingleton<IDelegateSessionStopper>(new RecordingSessionStopper
                {
                    StopsSessionsIn = schema.ConnectionString,
                });
                services.AddScoped<ICardTaskSettlementStore, CardTaskSettlementStore>();
                services.AddScoped<CardTaskSettlement>();
                services.AddSingleton<ITaskProgressGit>(sp => new ControlledTaskProgressGit(
                    sp.GetRequiredService<IRepositoryMutationLease>())
                {
                    BeforeCommand = async (_, args) =>
                    {
                        if (args[0] == pause && entered.TrySetResult()) await release.Task;
                        return null;
                    },
                });
            });
        await using var caller = provider.CreateAsyncScope();
        var db = caller.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await SeedAsync(db, repo.Path);
        var card = action is "settle" or "close" ? await DispatchSiblingSeed.CardAsync(db) : null;
        task.Role = AgentTaskRole.Code;
        task.CardId = card?.Id;
        await db.SaveChangesAsync();

        async Task<AgentTaskDispatcher.DispatchOneResult> DispatchAsync(AgentTask snapshot)
        {
            await using var scope = provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchOneAsync(snapshot, default);
        }

        var dispatch = DispatchAsync(task);
        try
        {
            await Task.WhenAny(dispatch, entered.Task);
            if (dispatch.IsCompleted) throw new InvalidOperationException($"Baseline bypassed {pause}: {await dispatch}");
            (await db.AgentTasks.AsNoTracking().SingleAsync()).WorktreeBaseSource.ShouldBe(WorktreeBaseSource.RepoHead);
            await AssertNotDispatchedAsync(db, task.Id);
            var unlocked = await db.Database.SqlQuery<int>(
                $"SELECT 1 AS \"Value\" FROM \"AgentTasks\" WHERE \"Id\" = {task.Id} FOR UPDATE SKIP LOCKED").ToListAsync();
            var replies = provider.GetRequiredService<AgentTaskReplyService>();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var timer = Stopwatch.StartNew();
            try
            {
                switch (action)
                {
                    case "refine":
                        var refusal = await Should.ThrowAsync<ConflictException>(() =>
                            replies.AnswerAsync(task.Id, Message, AnswerOrigin.Cli, null, deadline.Token));
                        refusal.Message.ShouldContain("not waiting for an answer");
                        Console.WriteLine($"C2848 reply {timer.Elapsed.TotalMilliseconds:F1}ms");
                        timer.Restart();
                        await replies.RefineAsync(task.Id, Message, deadline.Token);
                        break;
                    case "cancel":
                        await caller.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(task.Id, deadline.Token);
                        break;
                    case "close":
                    case "settle":
                        card!.Status = CardStatus.Done;
                        card.CompletedAt = DateTime.UtcNow;
                        await db.SaveChangesAsync(deadline.Token);
                        if (action == "settle")
                        {
                            var result = await caller.ServiceProvider.GetRequiredService<CardTaskSettlement>()
                                .SettleClosedCardAsync(CardClosure.From(card)!, deadline.Token);
                            result.Canceled.Single().TaskId.ShouldBe(task.Id);
                        }
                        break;
                    case "compete":
                        var current = await db.AgentTasks.AsNoTracking().SingleAsync();
                        (await DispatchAsync(current)).ShouldBe(AgentTaskDispatcher.DispatchOneResult.Dispatched);
                        break;
                }
            }
            finally
            {
                Console.WriteLine($"C2848 {action} during {pause} {timer.Elapsed.TotalMilliseconds:F1}ms unlocked={unlocked.Count}");
            }
            unlocked.Count.ShouldBe(1, $"the queued row was locked during {pause}");
        }
        finally
        {
            release.TrySetResult();
            await dispatch;
        }

        (await dispatch).ShouldBe(AgentTaskDispatcher.DispatchOneResult.NotClaimed);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync();
        if (action is "cancel" or "settle" or "close")
        {
            stored.Status.ShouldBe(AgentTaskStatus.Canceled);
            await AssertNotDispatchedAsync(db, task.Id);
            (await db.AgentSessions.AnyAsync()).ShouldBeFalse();
            sink.Specs.ShouldBeEmpty();
            return;
        }
        if (action == "refine")
        {
            stored.Status.ShouldBe(AgentTaskStatus.Queued);
            stored.Goal.ShouldContain(Message);
            (await db.AgentTaskEvents.CountAsync(e => e.Type == AgentTaskEventType.Refined)).ShouldBe(1);
            (await db.AgentTaskEvents.AnyAsync(e => e.Type == AgentTaskEventType.Replied)).ShouldBeFalse();
            (await DispatchAsync(stored)).ShouldBe(AgentTaskDispatcher.DispatchOneResult.Dispatched);
            await AssertRefinedBriefAsync(db, stored);
        }
        var launched = await db.AgentTasks.AsNoTracking().SingleAsync();
        launched.Status.ShouldBe(AgentTaskStatus.Dispatched);
        launched.ProgressBaselineJson.ShouldNotBeNullOrEmpty();
        Directory.Exists(launched.WorktreePath).ShouldBeTrue();
        (await db.AgentSessions.SingleAsync()).Id.ShouldBe(launched.AgentSessionId!.Value);
        sink.Specs.Count.ShouldBe(1);
        var warning = (await db.AgentTaskDispatchWarningIntents.ToListAsync()).ShouldHaveSingleItem();
        warning.WarningKey.ShouldBe(DispatchBaseNotificationPayload.DefaultUnresolvedKey);
        warning.Detail.ShouldContain(MissingDefault);
        var dispatchEvent = await db.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.Dispatched);
        dispatchEvent.Id.ShouldBe(warning.DispatchEventId);
        dispatchEvent.AgentSessionId.ShouldBe(launched.AgentSessionId);
        (await db.AgentTaskEvents.CountAsync(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains(MissingDefault))).ShouldBe(1);

        if (action == "refine")
        {
            await using var retry = provider.CreateAsyncScope();
            await retry.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(task.Id, default);
            var next = await db.AgentTasks.AsNoTracking().SingleAsync();
            (await DispatchAsync(next)).ShouldBe(AgentTaskDispatcher.DispatchOneResult.Dispatched);
            sink.Specs.Count.ShouldBe(2);
            (await db.AgentTaskDispatchWarningIntents.CountAsync()).ShouldBe(1,
                "a later launch reusing the same checkout must not repeat its warning");
        }
    }

    private static async Task AssertNotDispatchedAsync(AppDbContext db, Guid taskId)
    {
        (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.Dispatched)).ShouldBeFalse();
        (await db.AgentTaskDispatchWarningIntents.AnyAsync()).ShouldBeFalse();
        (await db.AgentTaskLandNotifications.AnyAsync(n => n.Kind == LandNotificationKind.DispatchBase)).ShouldBeFalse();
        (await db.AgentTaskEvents.AnyAsync(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains(MissingDefault))).ShouldBeFalse();
    }

    [Test]
    public async Task C2852_remote_launch_delivers_the_checkout_warnings_once_after_preparation()
    {
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("c2852", "seed.txt", "seed\n");
        await using var rig = await RemoteWorkspacePreparerFixture.Rig.StartAsync(configure: services =>
        {
            // Real sibling inspection and checkout. Only the push to the simulated runner is faked.
            services.AddSingleton(Options.Create(new GitSettings
            {
                WorktreeBasePath = repo.WorktreeRoot, DefaultBranch = MissingDefault,
            }));
            services.AddSingleton<ILandingGit, LandingGit>();
            services.AddSingleton<IRepositoryMutationLease, RepositoryMutationLease>();
            services.AddScoped(sp => ActivatorUtilities.CreateInstance<RemoteWorkspaceService>(
                sp, new RemoteWorkspacePreparerFixture.PushOnlyGit()));
        });
        await using var db = rig.NewDb();
        var card = await DispatchSiblingSeed.CardAsync(db);
        var sibling = await DispatchSiblingSeed.SourceAsync(db, repo, card.Id, "omitted", "master");
        var parent = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession
        {
            Id = parent, DefinitionName = "caller", AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running, Cwd = repo.Path, Cols = 120, Rows = 30,
            CreatedAt = rig.Now, StartedAt = rig.Now, LastSeenAt = rig.Now,
        });
        await db.SaveChangesAsync();
        var id = await rig.SeedAsync(t =>
        {
            t.RepoPath = t.WorkingDirectory = repo.Path;
            t.WorktreePath = t.WorktreeBranch = null;
            t.CardId = card.Id;
            t.RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Target;
            t.ReplyTo = AgentTaskReplyTo.Session;
            t.ParentSessionId = parent;
        });
        rig.Peer.SilentFor(PhoneHomeOperation.WorkspaceMirror);
        await using (var scope = rig.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickInspectedAsync(default);
        var queued = await rig.ReadTaskAsync(id);
        queued.Status.ShouldBe(AgentTaskStatus.Queued, queued.FailureReason);
        queued.WorktreeBaseSource.ShouldBe(WorktreeBaseSource.RepoHead);
        await AssertNotDispatchedAsync(db, id);
        var request = await rig.WaitForRequestsAsync(PhoneHomeOperation.WorkspaceMirror, 1);
        var mirror = "/work/worktrees/" + RemoteWorkspaceService.MirrorName(id);
        await rig.Peer.EmitAsync(RemoteWorkspacePreparerFixture.MirrorResult(request, mirror));
        await rig.Preparer.WhenIdleAsync();
        await rig.RestartAsync();
        await rig.TickAsync();
        rig.Sink.Specs.Single().Cwd.ShouldBe(mirror);

        var dispatch = await db.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == id
            && e.Type == AgentTaskEventType.Dispatched);
        dispatch.AgentSessionId.ShouldNotBeNull();
        var intents = await db.AgentTaskDispatchWarningIntents.Where(i => i.TaskId == id).ToListAsync();
        intents.Count.ShouldBe(2);
        intents.Single(i => i.WarningKey == DispatchBaseNotificationPayload.DefaultUnresolvedKey)
            .Detail.ShouldContain(MissingDefault);
        intents.Single(i => i.WarningKey == DispatchBaseNotificationPayload.SiblingKey(sibling.Id))
            .Detail.ShouldContain(sibling.WorktreeBranch!);
        await using var delivery = rig.Provider.CreateAsyncScope();
        var notifier = delivery.ServiceProvider.GetRequiredService<AgentTaskLandNotificationService>();
        foreach (var intent in intents)
        {
            intent.DispatchEventId.ShouldBe(dispatch.Id);
            await notifier.ReconcileAsync(intent.NotificationId, default);
            await notifier.ReconcileAsync(intent.NotificationId, default);
        }
        var rows = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == parent).ToListAsync();
        rows.Count.ShouldBe(2);
        foreach (var intent in intents)
            rows.Single(m => m.SourceLandNotificationId == intent.NotificationId).Body.ShouldContain(intent.Detail);
    }

    [Test]
    public async Task Cancel_waiting_on_the_final_claim_stops_the_session_that_launched()
    {
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("c2828", "seed.txt", "seed\n");
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var stopper = new RecordingSessionStopper { StopsSessionsIn = schema.ConnectionString };
        var boundary = new FinalClaim();
        var waiter = new ResumeAfterLaunch();
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, repo.WorktreeRoot,
            boundary: boundary, interceptor: waiter, configure: services =>
            {
                services.AddSingleton<IAgentTaskLaunchSink>(waiter);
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
            // Observe the actual waiter without compiling an EF query during the bounded lock wait.
            await using var blocked = new NpgsqlCommand("SELECT pg_backend_pid() = ANY(pg_blocking_pids(@pid))",
                (NpgsqlConnection)claim.Database.GetDbConnection());
            blocked.Parameters.AddWithValue("pid", pid);
            cancel = caller.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(task.Id, default);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await blocked.ExecuteScalarAsync(deadline.Token) is not true)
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
        var session = await db.AgentSessions.AsNoTracking().SingleAsync();
        waiter.Launches.ShouldBe([session.Id]);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync();
        stored.Status.ShouldBe(AgentTaskStatus.Canceled);
        stored.AgentSessionId.ShouldBe(session.Id);
        response.ShouldNotBeNull().Status.ShouldBe(AgentTaskStatus.Canceled);
        var canceled = await db.AgentTaskEvents.SingleAsync(e => e.Type == AgentTaskEventType.Canceled);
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

    [Test]
    [Arguments("reroute")]
    [Arguments("escalate")]
    public async Task A_queued_edit_cannot_overwrite_a_newer_revision(string action)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, Path.GetTempPath());
        await using var caller = provider.CreateAsyncScope();
        var db = caller.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await SeedAsync(db, Path.GetTempPath());
        // The scoped service already tracks the old revision when the other writer commits.
        var revision = Guid.NewGuid();
        await db.AgentTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(u => u
            .SetProperty(t => t.ModelLevel, AgentModelLevel.Low)
            .SetProperty(t => t.ConcurrencyToken, revision));
        var service = caller.ServiceProvider.GetRequiredService<AgentTaskService>();
        var refusal = await Should.ThrowAsync<ConflictException>(() => action == "reroute"
            ? service.RerouteAsync(task.Id, AgentKind.ClaudeCode, AgentModelLevel.High, default)
            : service.EscalateAsync(task.Id, AgentModelLevel.High, default));
        refusal.StatusCode.ShouldBe(409);
        db.ChangeTracker.HasChanges().ShouldBeFalse();
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync();
        stored.ModelLevel.ShouldBe(AgentModelLevel.Low);
        stored.ConcurrencyToken.ShouldBe(revision);
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeFalse();
    }

    private sealed class FinalClaim : LandDeliveryBoundary
    {
        public Func<Task> OnClaim { private get; set; } = null!;

        // The claim is saved and still locked. This launch has no capacity grant to redeem.
        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct) =>
            boundary == "capacity-consume-before" ? OnClaim() : Task.CompletedTask;
    }

    private sealed class ResumeAfterLaunch : DbCommandInterceptor, IAgentTaskLaunchSink
    {
        public DbContext? Caller { get; set; }
        public TaskCompletionSource Launched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<Guid> Launches { get; } = [];

        public void Enqueue(Guid sessionId, Guid agentId, DateTime generation, AgentLaunchSpec spec)
        {
            Launches.Add(sessionId);
            Launched.TrySetResult();
        }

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
        if (action == "close")
        {
            task.CardId = (await DispatchSiblingSeed.CardAsync(db)).Id;
            await db.SaveChangesAsync();
        }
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
                case "close":
                    // The close committed, but its task settlement did not run.
                    await db.Cards.Where(c => c.Id == task.CardId).ExecuteUpdateAsync(u => u
                        .SetProperty(c => c.Status, CardStatus.Done)
                        .SetProperty(c => c.CompletedAt, DateTime.UtcNow), deadline.Token);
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
        if (action is "cancel" or "close")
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
            await AssertRefinedBriefAsync(db, stored);
        }
        else (await dispatch).ShouldBe(AgentTaskDispatcher.DispatchOneResult.Dispatched);
        (await db.AgentSessions.CountAsync()).ShouldBe(1);
        sink.Specs.Count.ShouldBe(1);
    }

    private static async Task AssertRefinedBriefAsync(AppDbContext db, AgentTask stored)
    {
        var body = (await db.SessionQueuedMessages.SingleAsync()).Body;
        // FitBriefForTyping writes a local spill in the task's working directory.
        var path = Path.Combine(stored.WorkingDirectory, ".antiphon", $"task-{DelegationReportFormatter.Short(stored.Id)}-brief.md");
        if (File.Exists(path))
        {
            body.ShouldContain(path);
            body = await File.ReadAllTextAsync(path);
        }
        body.ShouldContain("Read the notes.");
        body.ShouldContain(Message);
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
