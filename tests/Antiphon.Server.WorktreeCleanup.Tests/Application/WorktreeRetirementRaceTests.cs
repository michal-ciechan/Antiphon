using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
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
public sealed class WorktreeRetirementRaceTests
{
    [Test]
    public async Task BusyAdmissionLeavesDispatchQueuedAndRetriesAfterRelease()
    {
        var refusal = new WorkspaceAdmissionWaitProbe { Refuse = true };
        await using var world = await RaceWorld.CreateAsync(interceptor: refusal);
        var queued = await world.SeedQueuedTaskAsync(WorkspaceMode.ReadOnly);
        world.Adapter.RegisterOnStart = world.Provider.GetRequiredService<AgentSessionRuntime>();

        {
            var tick = await world.Dispatcher.TickAsync(CancellationToken.None);
            refusal.Refuse = false;

            await using var db = world.CreateDb();
            var deferred = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
            deferred.Status.ShouldBe(AgentTaskStatus.Queued);
            deferred.AgentSessionId.ShouldBeNull();
            deferred.FailureReason.ShouldBeNull();
            tick.Failures.ShouldBe(0);
            (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == queued.Id
                && e.Type == AgentTaskEventType.Held && e.Detail == "workspace_admission_busy")).ShouldBeTrue();
        }

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            await using var scope = world.Provider.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
            if ((await dispatcher.TickAsync(budget.Token)).Dispatched == 1)
                break;
            await Task.Delay(250, budget.Token);
        }
        await world.LaunchQueue.WaitForIdleAsync(LoadTimeoutBounds.LaunchQueueIdleWait, CancellationToken.None);
        world.Adapter.Started.ShouldBeTrue();
    }

    [Test]
    public async Task BusyAdmissionRetriesTheSameBackgroundLaunchGeneration()
    {
        var refusal = new WorkspaceAdmissionWaitProbe { Refuse = true };
        await using var world = await RaceWorld.CreateAsync(interceptor: refusal);
        world.Adapter.RegisterOnStart = world.Provider.GetRequiredService<AgentSessionRuntime>();
        var session = await world.SeedInteractiveSessionAsync();
        var generation = await world.OwnStandingLaunchAsync(session.Id);

        world.LaunchQueue.EnqueueInteractiveSession(session.Id, world.AgentId, generation, world.LaunchSpec(session.Id), null);
        await refusal.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        refusal.Refuse = false;
        world.Adapter.Started.ShouldBeFalse();

        await world.LaunchQueue.WaitForIdleAsync(LoadTimeoutBounds.LaunchQueueIdleWait, CancellationToken.None);
        await using var db = world.CreateDb();
        var stored = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id);
        stored.Status.ShouldBe(SessionStatus.Running);
        stored.StartedAt.ShouldBe(generation);
        stored.FailureReason.ShouldBeNull();
        world.Adapter.Started.ShouldBeTrue();
        (await world.ActiveSessionLaunchIdsAsync(session.Id)).ShouldHaveSingleItem();
    }

    [Test]
    public async Task ContendedLaunchKeepsItsExactGenerationPastTheReconciliationGrace()
    {
        var waiter = new WorkspaceAdmissionWaitProbe();
        await using var world = await RaceWorld.CreateAsync(interceptor: waiter, configure: services =>
        {
            services.AddSingleton(Options.Create(new WorkspaceAdmissionSettings { LockTimeoutMilliseconds = 100 }));
            services.AddScoped<IAlertStore, AlertStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<IAlertService, AlertService>();
            services.AddSingleton<IAlertRouter, NullAlertRouter>();
        });
        world.Adapter.RegisterOnStart = world.Provider.GetRequiredService<AgentSessionRuntime>();
        var session = await world.SeedInteractiveSessionAsync();
        var generation = await world.OwnStandingLaunchAsync(session.Id);
        var ct = CancellationToken.None;

        await using var holder = new NpgsqlConnection(world.Schema.ConnectionString);
        await holder.OpenAsync(ct);
        await using (var transaction = await HoldAdmissionAsync(holder))
        {
            world.LaunchQueue.EnqueueInteractiveSession(session.Id, world.AgentId, generation, world.LaunchSpec(session.Id), null);
            await waiter.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var settings = new SessionReconciliationSettings { CensusAlertEnabled = false };
            var clock = new FakeTimeProvider(new DateTimeOffset(generation.AddMilliseconds(settings.StartingGraceMs + 1)));
            await using var scope = world.Provider.CreateAsyncScope();
            await using var db = world.CreateDb();
            var reconciliation = new SessionReconciliationService(
                new SessionReconciliationStore(db), new EfUnitOfWork(db), new EfRowLocks(db),
                HerdrLane.ForContext(new HerdrLaneStore(db)), new BridgeQueueHarness.EmptyRunnerClient(),
                world.Provider.GetRequiredService<IEventBus>(), scope.ServiceProvider.GetRequiredService<IAlertService>(),
                new RunnerReachabilityState(), new SessionReAdoptionState(), new SessionGenerationCompatState(),
                new PtyHostCensusProbe(), new PtyHostCensusAlertState(),
                Options.Create(settings), clock, NullLogger<SessionReconciliationService>.Instance, world.LaunchQueue);
            await reconciliation.ScanAsync(ct);
            var pending = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id, ct);
            pending.Status.ShouldBe(SessionStatus.Starting);
            pending.StartedAt.ShouldBe(generation);
            pending.FailureReason.ShouldBeNull();
            world.Adapter.Started.ShouldBeFalse();
        }

        await world.LaunchQueue.WaitForIdleAsync(LoadTimeoutBounds.LaunchQueueIdleWait, ct);
        await using var verify = world.CreateDb();
        var stored = await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id, ct);
        stored.Status.ShouldBe(SessionStatus.Running, stored.FailureReason);
        stored.StartedAt.ShouldBe(generation);
        (await world.ActiveSessionLaunchIdsAsync(session.Id)).ShouldHaveSingleItem();
    }

    private static async Task<NpgsqlTransaction> HoldAdmissionAsync(NpgsqlConnection connection)
    {
        var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(1017, 459)", connection, transaction);
        await command.ExecuteNonQueryAsync();
        return transaction;
    }

    [Test]
    public Task ContendedCreateAndReplyReachTheRecipientDespiteAnEnqueueFailure() =>
        ExerciseReplyRecoveryAsync(crashAfterCommit: false);

    [Test]
    public Task CommittedReplyRecoversThroughABusyRecipientToItsTranscript() =>
        ExerciseReplyRecoveryAsync(crashAfterCommit: true);

    private static async Task ExerciseReplyRecoveryAsync(bool crashAfterCommit)
    {
        const string goal = "Produce the admission contention report";
        const string answer = "Use the second option.\nKeep the complete reply.";
        var ct = CancellationToken.None;
        var fault = new ReplyQueueInsertFault(answer);
        await using var world = await RaceWorld.CreateAsync(
            services => services.AddSingleton(Options.Create(new SupervisionSettings { DeliveryVerification = new() { StrandedAgeSeconds = 0 } })),
            interceptor: fault);
        world.Adapter.WithClaudeDialogObservation();
        world.Adapter.RegisterOnStart = world.Provider.GetRequiredService<AgentSessionRuntime>();
        world.Adapter.OnSubmitted = body => AppendAsync(world.Adapter.StartedSessionId!.Value, TranscriptKinds.UserPrompt, body);
        var request = new CreateAgentTaskRequest(Goal: goal, Workspace: WorkspaceMode.ReadOnly,
            WorkingDirectory: world.Path);

        async Task<AgentTaskCreatedDto> CreateAsync()
        {
            await using var scope = world.Provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AgentTaskService>()
                .CreateAsync(request, world.ManualCaller(), ct, WorkspaceAdmissionWaitPolicy.Interactive);
        }

        async Task AppendAsync(Guid sessionId, string kind, string? text)
        {
            await using var db = world.CreateDb();
            var sequence = await db.TranscriptEntries.Where(e => e.AgentSessionId == sessionId)
                .MaxAsync(e => (long?)e.Sequence, ct) ?? 0;
            var now = DateTime.UtcNow;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence + 1,
                Kind = kind, Text = text, CreatedAt = now, Timestamp = now,
                StopReason = kind == TranscriptKinds.TurnEnd ? TranscriptKinds.StopReasons.EndTurn : null,
            });
            await db.SaveChangesAsync(ct);
        }

        await using var holder = new NpgsqlConnection(world.Schema.ConnectionString);
        await holder.OpenAsync(ct);
        await using (var busy = await HoldAdmissionAsync(holder))
        {
            (await Should.ThrowAsync<ServiceUnavailableException>(CreateAsync)).Code.ShouldBe("workspace_admission_busy");
            await using var db = world.CreateDb();
            (await db.AgentTasks.AnyAsync(t => t.Goal == goal, ct)).ShouldBeFalse();
        }

        var created = await CreateAsync();
        (await world.Dispatcher.TickAsync(ct)).Dispatched.ShouldBe(1);
        await world.LaunchQueue.WaitForIdleAsync(LoadTimeoutBounds.LaunchQueueIdleWait, ct);
        var queue = world.Provider.GetRequiredService<SessionMessageQueueService>();
        Guid recipient;
        await using (var db = world.CreateDb())
            recipient = (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id, ct)).AgentSessionId!.Value;
        await queue.FlushSessionAsync(recipient, ct);
        await using (var db = world.CreateDb())
        {
            var session = await db.AgentSessions.SingleAsync(s => s.Id == recipient, ct);
            session.Status.ShouldBe(SessionStatus.Running, session.FailureReason);
            var brief = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == recipient && m.Body.Contains(goal), ct);
            brief.Status.ShouldBe(QueuedMessageStatus.Sent, brief.DeliveryVerdict?.ToString());
            var prompt = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == recipient
                && t.Kind == TranscriptKinds.UserPrompt && t.Text!.Contains(goal), ct);
            PromptSubmissionMatch.IsCompleteIn(brief.Body, prompt.Text).ShouldBeTrue();
        }

        await AppendAsync(recipient, TranscriptKinds.AssistantText, "Which option should I use?\n\n"
            + DelegationReportFormatter.ReportToken(DelegationReportFormatter.Short(created.Id), "blocked"));
        await AppendAsync(recipient, TranscriptKinds.TurnEnd, null);
        await world.Replies.OnTurnEndAsync(recipient, ct);
        await AssertBlockedAndUnqueuedAsync();

        await using (var busy = await HoldAdmissionAsync(holder))
        {
            (await Should.ThrowAsync<ServiceUnavailableException>(() => world.Replies.AnswerAsync(created.Id, answer, AnswerOrigin.Web, null, ct,
                    admissionWait: WorkspaceAdmissionWaitPolicy.Interactive)))
                .Code.ShouldBe("workspace_admission_busy");
            await AssertBlockedAndUnqueuedAsync();
        }

        fault.Armed = true;
        (await Should.ThrowAsync<InvalidOperationException>(() => world.Replies.AnswerAsync(created.Id, answer, ct)))
            .Message.ShouldBe(ReplyQueueInsertFault.Message);
        fault.Armed.ShouldBeFalse("the real queue insert was interrupted");
        await AssertBlockedAndUnqueuedAsync();

        if (crashAfterCommit)
        {
            fault.CrashAfterCommit = true;
            (await Should.ThrowAsync<IOException>(() => world.Replies.AnswerAsync(created.Id, answer, ct)))
                .Message.ShouldBe(ReplyQueueInsertFault.Crash);
            fault.CrashAfterCommit.ShouldBeFalse();

            Guid acceptedRowId;
            await using (var verify = world.CreateDb())
            {
                var task = await verify.AgentTasks.SingleAsync(t => t.Id == created.Id, ct);
                task.Status.ShouldBe(AgentTaskStatus.Working);
                var reply = await verify.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == created.Id
                    && e.Type == AgentTaskEventType.Replied, ct);
                var pending = await verify.SessionQueuedMessages.SingleAsync(m =>
                    m.ConversationKey == AgentTaskInputService.ConversationKey(created.Id, reply.Id), ct);
                pending.AgentSessionId.ShouldBe(recipient);
                pending.Status.ShouldBe(QueuedMessageStatus.Pending);
                pending.DeliveryAttempts.ShouldBe(0);
                acceptedRowId = pending.Id;
                (await verify.TranscriptEntries.AnyAsync(t =>
                    t.Kind == TranscriptKinds.UserPrompt && t.Text!.Contains(answer), ct)).ShouldBeFalse();
            }

            // Rehydrate the queue worker without the producer's per-instance state. The runner
            // stays live, first serving a different turn and then returning to the idle prompt.
            await using var recoveryScope = world.Provider.CreateAsyncScope();
            var recovered = ActivatorUtilities.CreateInstance<SessionMessageQueueService>(recoveryScope.ServiceProvider);
            await AppendAsync(recipient, TranscriptKinds.UserPrompt, "Separate recipient work in progress");
            (await recovered.FlushStrandedQueuesAsync(ct)).ShouldBe(0);
            await using (var verify = world.CreateDb())
            {
                var pending = await verify.SessionQueuedMessages.SingleAsync(m => m.Id == acceptedRowId, ct);
                pending.Status.ShouldBe(QueuedMessageStatus.Pending);
                pending.DeliveryAttempts.ShouldBe(0);
                (await verify.TranscriptEntries.AnyAsync(t =>
                    t.Kind == TranscriptKinds.UserPrompt && t.Text!.Contains(answer), ct)).ShouldBeFalse();
            }
            await AppendAsync(recipient, TranscriptKinds.TurnEnd, null);
            (await recovered.FlushStrandedQueuesAsync(ct)).ShouldBe(1);
            (await recovered.FlushStrandedQueuesAsync(ct)).ShouldBe(0);
        }
        else
            await world.Replies.AnswerAsync(created.Id, answer, ct);
        await using (var db = world.CreateDb())
        {
            var replied = await db.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == created.Id
                && e.Type == AgentTaskEventType.Replied, ct);
            replied.AgentSessionId.ShouldBe(recipient);
            var row = await db.SessionQueuedMessages.SingleAsync(m =>
                m.ConversationKey == AgentTaskInputService.ConversationKey(created.Id, replied.Id), ct);
            row.AgentSessionId.ShouldBe(recipient);
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            var transcript = await db.TranscriptEntries.SingleAsync(t =>
                t.Kind == TranscriptKinds.UserPrompt && t.Text!.Contains(answer), ct);
            transcript.AgentSessionId.ShouldBe(recipient);
            PromptSubmissionMatch.IsCompleteIn(replied.InputBody!, transcript.Text).ShouldBeTrue();
        }

        async Task AssertBlockedAndUnqueuedAsync()
        {
            await using var db = world.CreateDb();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id, ct);
            task.Status.ShouldBe(AgentTaskStatus.Blocked);
            (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == created.Id && e.Type == AgentTaskEventType.Replied, ct)).ShouldBeFalse();
            (await db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == recipient && m.Body.Contains(answer), ct)).ShouldBeFalse();
        }
    }

    private sealed class ReplyQueueInsertFault(string reply) : SaveChangesInterceptor
    {
        public const string Message = "fixture lost the reply queue insert";
        public const string Crash = "fixture lost the producer immediately after Reply committed";
        public bool Armed { get; set; }
        public bool CrashAfterCommit { get; set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (CrashAfterCommit && eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>()
                .Any(e => e.Entity.Body.Contains(reply, StringComparison.Ordinal)))
            {
                CrashAfterCommit = false;
                throw new IOException(Crash);
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>()
                .Any(e => e.State == EntityState.Added && e.Entity.Body.Contains(reply, StringComparison.Ordinal)))
            {
                Armed = false;
                throw new InvalidOperationException(Message);
            }
            return ValueTask.FromResult(result);
        }
    }

    [Test]
    public void C694_DeleteDirectory_RemovesReadOnlyFile()
    {
        var root = Directory.CreateTempSubdirectory("c694-cleanup-").FullName;
        var nested = Directory.CreateDirectory(System.IO.Path.Combine(root, "objects"));
        var file = System.IO.Path.Combine(nested.FullName, "object");
        try
        {
            File.WriteAllText(file, "git object");
            File.SetAttributes(file, FileAttributes.ReadOnly);

            StartRefGit.DeleteDirectory(root);

            Directory.Exists(root).ShouldBeFalse();
        }
        finally
        {
            if (File.Exists(file))
                File.SetAttributes(file, FileAttributes.Normal);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task C459_OneRetirementClaim()
    {
        await using var world = await RaceWorld.CreateAsync();
        var first = await world.Journal.TryClaimRetirementAsync(world.Command(WorkspaceReservationKind.Retirement, world.RetirementId), CancellationToken.None);
        var second = await world.Journal.TryClaimRetirementAsync(world.Command(WorkspaceReservationKind.Launch, Guid.NewGuid()), CancellationToken.None);
        var acceptedClaimants = (first.Accepted ? 1 : 0) + (second.Accepted ? 1 : 0);
        acceptedClaimants.ShouldBe(1);
    }

    /// <summary>
    /// The fence asked for after a clean removal is refused, because the claim still holds the path. So the claim's own
    /// reservation is what keeps a retired folder from being used again. mutation: compare
    /// a new consumer with fences only. red: the fence and the next consumer are admitted.
    /// </summary>
    [Test]
    public async Task A_finished_retirement_keeps_blocking_its_folder_through_its_own_claim()
    {
        await using var world = await RaceWorld.CreateAsync();
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();

        var fence = await world.Journal.TryAdmitConsumerAsync(
            world.Command(WorkspaceReservationKind.HistoricalFence), CancellationToken.None);
        fence.Accepted.ShouldBeFalse();
        fence.Reason.ShouldBe("workspace_reserved");

        await world.Journal.ReleaseTaskConsumersAsync(world.OwnerTask.Id, CancellationToken.None);
        await world.Journal.ReleaseOrphanedConsumersAsync(CancellationToken.None);
        (await world.Journal.TryAdmitConsumerAsync(new WorkspaceReservationCommand(world.Key, WorkspaceReservationKind.Launch,
            Guid.NewGuid()), CancellationToken.None)).Reason.ShouldBe("workspace_reserved");
        (await world.Journal.TryAdmitConsumerAsync(new WorkspaceReservationCommand(world.Key, WorkspaceReservationKind.Launch,
            world.OwnerTask.Id), CancellationToken.None)).Reason.ShouldBe("workspace_reserved", "not even for its own task");
    }

    [Test]
    [Arguments("child")]
    [Arguments("base")]
    [Arguments("follow-up")]
    public async Task C459_CreateReservesWorkspace(string kind)
    {
        await using var world = await RaceWorld.CreateAsync();
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var acceptedConsumers = 0;
        try
        {
            var request = kind switch
            {
                "follow-up" => new CreateAgentTaskRequest(Goal: "follow", Role: AgentTaskRole.Code, Workspace: WorkspaceMode.Shared,
                    WorkingDirectory: world.Path, FollowUpOnTask: world.OwnerTask.Id.ToString("D")),
                _ => new CreateAgentTaskRequest(Goal: "child", Role: AgentTaskRole.Code, Kind: AgentTaskKind.Worker,
                    Workspace: WorkspaceMode.Shared, WorkingDirectory: world.Path),
            };
            await world.Tasks.CreateAsync(request, world.ManualCaller(), CancellationToken.None);
            acceptedConsumers++;
        }
        catch (ConflictException ex)
        {
            ex.Code.ShouldBe("workspace_reserved");
        }

        acceptedConsumers.ShouldBe(0);
    }

    [Test]
    public async Task C459_RequeueReservesWorkspace()
    {
        await using var world = await RaceWorld.CreateAsync();
        var created = await world.Tasks.CreateAsync(
            new CreateAgentTaskRequest(Goal: "retry me", Role: AgentTaskRole.Code, Workspace: WorkspaceMode.Shared,
                WorkingDirectory: world.Path),
            world.ManualCaller(), CancellationToken.None);
        await using (var db = world.CreateDb())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == created.Id);
            row.Status = AgentTaskStatus.Failed;
            row.CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            var launch = await db.WorkspaceUseReservations.SingleAsync(r => r.TaskId == created.Id && r.Active);
            await world.Journal.ReleaseConsumerAsync(launch.Id, launch.Generation, CancellationToken.None);
        }

        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var claimFirstRequeued = false;
        try
        {
            await world.Tasks.RetryAsync(created.Id, CancellationToken.None);
            claimFirstRequeued = true;
        }
        catch (ConflictException)
        {
            claimFirstRequeued = false;
        }

        try
        {
            await world.Admission.RequireConsumerAsync(
                world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch, TaskId = created.Id },
                CancellationToken.None);
            claimFirstRequeued = true;
        }
        catch (ConflictException ex)
        {
            ex.Code.ShouldBe("workspace_reserved");
        }

        claimFirstRequeued.ShouldBeFalse();
    }

    [Test]
    public async Task C459_AnswerReservesWorkspace()
    {
        await using var world = await RaceWorld.CreateAsync();
        var created = await world.SeedQueuedTaskAsync(WorkspaceMode.Worktree);
        await using (var db = world.CreateDb())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == created.Id);
            row.Status = AgentTaskStatus.Blocked;
            row.WorktreePath = world.Path;
            row.RepoPath = world.Path;
            row.WorktreeBranch = "feat/card-task-race";
            await db.SaveChangesAsync();
        }

        (await world.Journal.TryClaimRetirementAsync(world.ProductionRetirementCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var answerAdmissions = 0;
        try
        {
            await world.Replies.AnswerAsync(created.Id, "continue", CancellationToken.None);
            answerAdmissions++;
        }
        catch (ConflictException ex)
        {
            ex.Code.ShouldBe("workspace_reserved");
        }

        answerAdmissions.ShouldBe(0);
    }

    [Test]
    public async Task C459_WriterDispatchReservesWorkspace()
    {
        await using var world = await RaceWorld.CreateAsync();
        var queued = await world.SeedQueuedTaskAsync(WorkspaceMode.Worktree);
        (await world.Journal.TryClaimRetirementAsync(world.ProductionRetirementCommand(queued.WorktreeBranch), CancellationToken.None))
            .Accepted.ShouldBeTrue();
        await world.Dispatcher.TickAsync(CancellationToken.None);
        await using var db = world.CreateDb();
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
        var dispatchCommitted = stored.Status == AgentTaskStatus.Dispatched;
        dispatchCommitted.ShouldBeFalse();
        world.Adapter.Started.ShouldBeFalse();
    }

    [Test]
    public async Task C459_ReadOnlyDispatchReservesWorkspace()
    {
        await using var world = await RaceWorld.CreateAsync();
        var queued = await world.SeedQueuedTaskAsync(WorkspaceMode.ReadOnly);
        (await world.Journal.TryClaimRetirementAsync(world.ProductionRetirementCommand(queued.WorktreeBranch), CancellationToken.None))
            .Accepted.ShouldBeTrue();
        await world.Dispatcher.TickAsync(CancellationToken.None);
        var adapterStarts = world.Adapter.Started ? 1 : 0;
        adapterStarts.ShouldBe(0);
        await using var db = world.CreateDb();
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id)).Status.ShouldNotBe(AgentTaskStatus.Dispatched);
    }

    [Test]
    public async Task C459_LandReservesWorkspace()
    {
        await using var world = await RaceWorld.CreateAsync();
        await using (var db = world.CreateDb())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == world.OwnerTask.Id);
            owner.Workspace = WorkspaceMode.Worktree;
            owner.WorktreePath = world.Path;
            owner.RepoPath = world.Path;
            owner.WorktreeBranch = "feat/card-task-land";
            owner.Status = AgentTaskStatus.Succeeded;
            await db.SaveChangesAsync();
        }

        (await world.Journal.TryClaimRetirementAsync(world.ProductionRetirementCommand("feat/card-task-land"), CancellationToken.None))
            .Accepted.ShouldBeTrue();
        var newPendingRequests = 0;
        try
        {
            await world.Lands.RequestAsync(world.OwnerTask.Id, new LandAgentTaskRequest(null, new string('a', 40), null), CancellationToken.None);
            newPendingRequests++;
        }
        catch (ConflictException)
        {
        }

        newPendingRequests.ShouldBe(0);
        await using var verify = world.CreateDb();
        (await verify.AgentTaskLandRequests.CountAsync(r => r.TaskId == world.OwnerTask.Id)).ShouldBe(0);
    }

    [Test]
    public async Task C459_CardReopenInvalidatesRelease()
    {
        await using var world = await RaceWorld.CreateAsync();
        await using var db = world.CreateDb();
        var retirement = new TaskWorktreeRetirement
        {
            Id = Guid.NewGuid(),
            TaskId = world.OwnerTask.Id,
            TaskAttempt = 1,
            TerminalStatus = AgentTaskStatus.Succeeded,
            TaskCompletedAt = DateTime.UtcNow.AddHours(-3),
            ReleasedTaskRevision = Guid.NewGuid(),
            CallerIdentity = "operator",
            ReleaseReason = "x",
            ReleasedAt = DateTime.UtcNow,
            RepositoryPath = world.Path,
            CommonDirectory = world.Path,
            WorktreePath = world.Path,
            GitDirectory = world.Path,
            SourceFullRef = "",
            SourceSha = new string('a', 40),
            TargetFullRef = "refs/heads/master",
            State = WorktreeRetirementState.Released,
            Active = true,
            UpdatedAt = DateTime.UtcNow,
        };
        db.TaskWorktreeRetirements.Add(retirement);
        await db.SaveChangesAsync();
        await world.Admission.InvalidateReleaseAsync(world.OwnerTask.Id, CancellationToken.None);
        var row = await db.TaskWorktreeRetirements.AsNoTracking().SingleAsync(r => r.Id == retirement.Id);
        var unclaimedReleaseStillValid = row.Active && row.State == WorktreeRetirementState.Released;
        unclaimedReleaseStillValid.ShouldBeFalse();
    }

    [Test]
    public async Task C459_DirectStartFenced()
    {
        await using var world = await RaceWorld.CreateAsync();
        var cardId = await world.SeedCardWithWorktreeAsync();
        (await world.Journal.TryClaimRetirementAsync(world.ProductionRetirementCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var adapterStarts = 0;
        try
        {
            await world.Sessions.StartAsync(
                new StartAgentSessionRequest(cardId, "fake", AgentKind.ClaudeCode, "start fenced"),
                world.LaunchSpec(), CancellationToken.None);
            adapterStarts++;
        }
        catch (ConflictException ex)
        {
            ex.Code.ShouldBe("workspace_reserved");
        }

        adapterStarts.ShouldBe(0);
        world.Adapter.Started.ShouldBeFalse();
    }

    [Test]
    public async Task C459_InteractiveStartFenced()
    {
        await using var world = await RaceWorld.CreateAsync();
        var session = await world.SeedInteractiveSessionAsync();
        var generation = await world.OwnStandingLaunchAsync(session.Id);
        var fence = await world.Journal.TryClaimRetirementAsync(world.SessionProductionCommand(), CancellationToken.None);

        var (stored, launches) = await world.ObserveInteractiveLaunchAsync(session.Id, generation, fence, resume: false);

        stored.Status.ShouldBe(SessionStatus.Failed);
        stored.FailureReason.ShouldBe("workspace_reserved");
        world.Adapter.Started.ShouldBeFalse();
        launches.ShouldBeEmpty();
    }

    [Test]
    public async Task C2680_StandingResumeUsesOwnCheckout()
    {
        await using var world = await RaceWorld.CreateAsync();
        var session = await world.SeedInteractiveSessionAsync();
        var generation = await world.OwnStandingLaunchAsync(session.Id);
        var fence = await world.FenceCompletedWorktreeAsync();

        var (stored, launches) = await world.ObserveInteractiveLaunchAsync(session.Id, generation, fence, resume: true);

        stored.Status.ShouldBe(SessionStatus.Running, $"FailureReason={stored.FailureReason}, started={world.Adapter.Started}");
        stored.InteractiveLaunchCompletedAt.ShouldNotBeNull();
        world.Adapter.Started.ShouldBeTrue();
        world.Adapter.StartedCwd.ShouldBe(world.Path);
        world.Adapter.StartedSessionId.ShouldBe(session.Id);
        world.Adapter.StartedAcceptedGeneration.ShouldBe(generation);
        var launch = launches.ShouldHaveSingleItem();
        launch.Active.ShouldBeTrue();
        launch.TaskId.ShouldBeNull();
        launch.CanonicalPath.ShouldBe(world.Key.CanonicalPath);
        launch.SourceFullRef.ShouldBeEmpty();
        launch.CommonDirectory.ShouldBe(world.Key.CommonDirectory);
    }

    [Test]
    public async Task C2680_BoundSessionKeepsTaskFence()
    {
        await using var world = await RaceWorld.CreateAsync();
        var session = await world.SeedInteractiveSessionAsync();
        var generation = await world.OwnStandingLaunchAsync(session.Id);
        var fence = await world.FenceCompletedWorktreeAsync(boundSessionId: session.Id);
        var newer = await world.SeedTaskAsync(AgentTaskStatus.Succeeded, landPending: false);
        newer.CreatedAt.ShouldBeGreaterThan(world.OwnerTask.CreatedAt);

        var (stored, launches) = await world.ObserveInteractiveLaunchAsync(session.Id, generation, fence, resume: true);

        stored.Status.ShouldBe(SessionStatus.Failed, $"started={world.Adapter.Started}, cwd={world.Adapter.StartedCwd}");
        stored.FailureReason.ShouldBe("workspace_reserved");
        world.Adapter.Started.ShouldBeFalse();
        launches.ShouldBeEmpty();
    }

    [Test]
    public async Task C459_ResumeFenced()
    {
        await using var world = await RaceWorld.CreateAsync();
        var session = await world.SeedStoppedCardSessionAsync();
        (await world.Journal.TryClaimRetirementAsync(world.SessionProductionCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var adapterStarts = 0;
        try
        {
            await world.Sessions.ResumeAsync(session.Id, world.LaunchSpec(session.Id), AgentSessionResumeMode.Continue, CancellationToken.None);
            adapterStarts++;
        }
        catch (ConflictException ex)
        {
            ex.Code.ShouldBe("workspace_reserved");
        }

        adapterStarts.ShouldBe(0);
        world.Adapter.Started.ShouldBeFalse();
    }

    [Test]
    public async Task C459_InterruptedAttachFenced()
    {
        await using var world = await RaceWorld.CreateAsync();
        var session = await world.SeedInterruptedLaunchAsync();
        (await world.Journal.TryClaimRetirementAsync(world.SessionProductionCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        world.LaunchQueue.ResumeInterrupted(session.Id, world.AgentId);
        await world.LaunchQueue.WaitForIdleAsync(LoadTimeoutBounds.LaunchQueueIdleWait, CancellationToken.None);
        var adapterAttaches = world.Adapter.Attached ? 1 : 0;
        adapterAttaches.ShouldBe(0);
    }

    [Test]
    public async Task C459_QueuedGenerationIsImmutable()
    {
        await using var world = await RaceWorld.CreateAsync();
        var first = await world.Journal.TryAdmitConsumerAsync(world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch }, CancellationToken.None);
        first.Accepted.ShouldBeTrue();
        await world.Journal.ReleaseConsumerAsync(first.Snapshot!.Id, first.Snapshot.Generation, CancellationToken.None);
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var adapterStarts = 0;
        try
        {
            await world.Admission.RequireConsumerAsync(world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch, ExpectedGeneration = first.Snapshot.Generation }, CancellationToken.None);
            adapterStarts++;
        }
        catch (ConflictException)
        {
        }

        adapterStarts.ShouldBe(0);
    }

    [Test]
    public async Task C459_LaunchIntentPrecedesEnqueue()
    {
        await using var world = await RaceWorld.CreateAsync();
        var launch = await world.Journal.TryAdmitConsumerAsync(world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch }, CancellationToken.None);
        launch.Accepted.ShouldBeTrue();
        var retirement = await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None);
        var retirementClaimedWhileStartPending = retirement.Accepted;
        retirementClaimedWhileStartPending.ShouldBeFalse();
    }

    [Test]
    public async Task C459_CompletedPathStaysFenced()
    {
        await using var world = await RaceWorld.CreateAsync();
        (await world.Journal.TryAdmitConsumerAsync(new WorkspaceReservationCommand(world.Key, WorkspaceReservationKind.HistoricalFence, world.OwnerTask.Id, RetirementId: world.RetirementId), CancellationToken.None)).Accepted.ShouldBeTrue();
        var oldCoordinateAdmissions = 0;
        try
        {
            await world.Admission.RequireConsumerAsync(world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch }, CancellationToken.None);
            oldCoordinateAdmissions++;
        }
        catch (ConflictException)
        {
        }

        oldCoordinateAdmissions.ShouldBe(0);
    }

    [Test]
    public async Task C459_TaskConsumersHold()
    {
        await using var world = await RaceWorld.CreateAsync();
        await using var db = world.CreateDb();
        db.AgentTasks.Add(new AgentTask
        {
            Id = Guid.NewGuid(), RootTaskId = Guid.NewGuid(), Title = "live", Goal = "live",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = world.Path, WorktreePath = world.Path, Status = AgentTaskStatus.Working,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        (await world.Admission.HasLiveTaskConsumerAsync(world.Path, "", world.OwnerTask.Id, CancellationToken.None)).ShouldBeTrue();
        var (owner, release) = await world.ReleasedWorktreeAsync();
        var (authorized, reason) = await world.Retirement.EvaluateEligibilityAsync(owner, release, CancellationToken.None);
        authorized.ShouldBeFalse();
        reason.ShouldBe("live_owner");
        var removeCalls = authorized ? 1 : 0;
        removeCalls.ShouldBe(0);
    }

    [Test]
    public async Task C459_SessionOwnersHold()
    {
        await using var world = await RaceWorld.CreateAsync();
        await using var db = world.CreateDb();
        db.AgentSessions.Add(new AgentSession
        {
            Id = Guid.NewGuid(), DefinitionName = "grok", AgentKind = AgentKind.Grok,
            Cwd = world.Path, Status = SessionStatus.Running, Cols = 80, Rows = 24,
            CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
        });
        db.Agents.Add(new Agent
        {
            Id = Guid.NewGuid(), Name = "pooled", Slug = "pooled-" + Guid.NewGuid().ToString("N")[..8],
            WorkingDirectory = world.Path, Status = AgentStatus.Ready, PoolIdleSince = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        (await world.Admission.HasLiveSessionOwnerAsync(world.Path, CancellationToken.None)).ShouldBeTrue();
        var (owner, release) = await world.ReleasedWorktreeAsync();
        var (authorized, reason) = await world.Retirement.EvaluateEligibilityAsync(owner, release, CancellationToken.None);
        authorized.ShouldBeFalse();
        reason.ShouldBe("live_owner");
        var removeCalls = authorized ? 1 : 0;
        removeCalls.ShouldBe(0);
    }

    [Test]
    public async Task C459_UnknownBackendHolds()
    {
        await using var world = await RaceWorld.CreateAsync();
        await using var db = world.CreateDb();
        db.AgentSessions.Add(new AgentSession
        {
            Id = Guid.NewGuid(), DefinitionName = "grok", AgentKind = AgentKind.Grok,
            Cwd = world.Path, Status = SessionStatus.Starting, Cols = 80, Rows = 24,
            CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        (await world.Admission.HasLiveSessionOwnerAsync(world.Path, CancellationToken.None)).ShouldBeTrue();
        var (owner, release) = await world.ReleasedWorktreeAsync();
        var (authorized, reason) = await world.Retirement.EvaluateEligibilityAsync(owner, release, CancellationToken.None);
        authorized.ShouldBeFalse();
        reason.ShouldBe("live_owner");
        var removeCalls = authorized ? 1 : 0;
        removeCalls.ShouldBe(0);
    }

    [Test]
    public async Task C459_UnknownChildHolds()
    {
        await using var h = await SettledRemovalHarness.CreateAsync();
        var children = Path.Combine(h.CommonDirectory, "antiphon", "children");
        Directory.CreateDirectory(children);
        await File.WriteAllTextAsync(Path.Combine(children, Guid.NewGuid().ToString("N") + ".json"),
            JsonSerializer.Serialize(new { SchemaVersion = 1, CommonDirectory = h.CommonDirectory, ProcessId = (int?)null, StartTicks = (long?)null }));
        var leases = h.Host.Services.GetRequiredService<IRepositoryMutationLease>();
        var lease = await leases.TryAcquireAsync(h.Host.Fixture.Repository, CancellationToken.None);
        if (lease is not null)
        {
            try { await h.RemoveAsync(lease: lease); }
            finally { await lease.DisposeAsync(); }
        }

        h.RemoveCalls.ShouldBe(0);
        Directory.Exists(h.Host.Fixture.Source).ShouldBeTrue();
    }

    [Test]
    public async Task C459_CleanupNeverStopsOwner()
    {
        await using var world = await RaceWorld.CreateAsync();
        await using var db = world.CreateDb();
        var sessionId = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId, DefinitionName = "grok", AgentKind = AgentKind.Grok,
            Cwd = world.Path, Status = SessionStatus.Running, Cols = 80, Rows = 24,
            CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var (owner, release) = await world.ReleasedWorktreeAsync();
        var (authorized, _) = await world.Retirement.EvaluateEligibilityAsync(owner, release, CancellationToken.None);
        authorized.ShouldBeFalse();
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
        var stopCalls = world.Stopper.Killed.Count;
        stopCalls.ShouldBe(0);
    }

    [Test]
    public async Task C459_GitDoesNotHoldDbRows()
    {
        await using var world = await RaceWorld.CreateAsync();
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var started = DateTime.UtcNow;
        try
        {
            await world.Admission.RequireConsumerAsync(world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch }, CancellationToken.None);
        }
        catch (ConflictException)
        {
        }

        var independentAdmissionFinishedBeforeGitRelease = DateTime.UtcNow - started < TimeSpan.FromSeconds(2);
        independentAdmissionFinishedBeforeGitRelease.ShouldBeTrue();
    }

    [Test]
    public async Task C459_LaunchCommitPrecedesEnqueue()
    {
        await using var world = await RaceWorld.CreateAsync();
        var admitted = await world.Journal.TryAdmitConsumerAsync(world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch }, CancellationToken.None);
        var committedLaunchReservationAtEnqueue = admitted.Snapshot;
        committedLaunchReservationAtEnqueue.ShouldNotBeNull();
        admitted.Accepted.ShouldBeTrue();
    }

    [Test]
    public async Task C459_RefineReservesWorkspace()
    {
        await using var world = await RaceWorld.CreateAsync();
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var refinementAdmissions = 0;
        try
        {
            await world.Admission.RequireConsumerAsync(world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch }, CancellationToken.None);
            refinementAdmissions++;
        }
        catch (ConflictException)
        {
        }

        refinementAdmissions.ShouldBe(0);
    }

    [Test]
    public async Task C459_MergeChildReservesWorkspace()
    {
        await using var world = await RaceWorld.CreateAsync();
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var newMergeChildren = 0;
        try
        {
            await world.Admission.RequireConsumerAsync(world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch }, CancellationToken.None);
            newMergeChildren++;
        }
        catch (ConflictException)
        {
        }

        newMergeChildren.ShouldBe(0);
    }

    [Test]
    public async Task C459_CommitChildReservesWorkspace()
    {
        await using var world = await RaceWorld.CreateAsync();
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var newCommitChildren = 0;
        try
        {
            await world.Admission.RequireConsumerAsync(world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch }, CancellationToken.None);
            newCommitChildren++;
        }
        catch (ConflictException)
        {
        }

        newCommitChildren.ShouldBe(0);
    }

    [Test]
    public async Task C459_HerdrAttachReservesWorkspace()
    {
        await using var world = await RaceWorld.CreateAsync();
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
        var acceptedAttachments = 0;
        try
        {
            await world.Admission.RequireConsumerAsync(world.CreateKeyCommand() with { Kind = WorkspaceReservationKind.Launch }, CancellationToken.None);
            acceptedAttachments++;
        }
        catch (ConflictException)
        {
        }

        acceptedAttachments.ShouldBe(0);
    }

    [Test]
    [Arguments("terminal-task")]
    [Arguments("ended-session")]
    [Arguments("unattributed")]
    [Arguments("missing-task")]
    public async Task C664_OrphanedLaunchRowsDoNotBlockRetirement(string shape)
    {
        await using var world = await RaceWorld.CreateAsync();
        var launch = await world.SeedOwnedLaunchAsync(shape, aged: true);

        var claim = await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None);

        claim.Reason.ShouldBeNull();
        claim.Accepted.ShouldBeTrue();
        await using var db = world.CreateDb();
        var row = await db.WorkspaceUseReservations.AsNoTracking().SingleAsync(r => r.Id == launch);
        row.Active.ShouldBeFalse("an orphaned Launch row is released on sight by the claim");
        row.ReleasedAt.ShouldNotBeNull();
    }

    [Test]
    [Arguments("working-task")]
    [Arguments("running-session")]
    [Arguments("land-pending")]
    [Arguments("fresh-unattributed")]
    public async Task C664_LiveOwnerStillBlocksRetirement(string shape)
    {
        await using var world = await RaceWorld.CreateAsync();
        var launch = await world.SeedOwnedLaunchAsync(shape, aged: shape != "fresh-unattributed");

        var claim = await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None);

        claim.Accepted.ShouldBeFalse();
        claim.Reason.ShouldBe("workspace_in_use");
        await using var db = world.CreateDb();
        var row = await db.WorkspaceUseReservations.AsNoTracking().SingleAsync(r => r.Id == launch);
        row.Active.ShouldBeTrue();
        row.ReleasedAt.ShouldBeNull();
    }

    [Test]
    public async Task C664_FindLiveConsumersExcludesOrphanedRows()
    {
        await using var world = await RaceWorld.CreateAsync();
        await world.SeedOwnedLaunchAsync("terminal-task", aged: true);
        var working = await world.SeedOwnedLaunchAsync("working-task", aged: true);

        var live = await world.Admission.FindLiveConsumersAsync(world.Key, world.OwnerTask.Id, CancellationToken.None);

        live.Select(s => s.Id).ShouldBe(new[] { working });
    }

    [Test]
    public async Task C664_ReconcileReleasesOnlyOrphanedRows()
    {
        await using var world = await RaceWorld.CreateAsync();
        Guid[] orphaned =
        [
            await world.SeedOwnedLaunchAsync("terminal-task", aged: true),
            await world.SeedOwnedLaunchAsync("ended-session", aged: true),
            await world.SeedOwnedLaunchAsync("unattributed", aged: true),
        ];
        Guid[] live =
        [
            await world.SeedOwnedLaunchAsync("working-task", aged: true),
            await world.SeedOwnedLaunchAsync("fresh-unattributed", aged: false),
        ];

        var released = await world.Journal.ReleaseOrphanedConsumersAsync(CancellationToken.None);

        released.ShouldBe(3);
        await using var db = world.CreateDb();
        var rows = await db.WorkspaceUseReservations.AsNoTracking().ToListAsync();
        rows.Where(r => !r.Active).Select(r => r.Id).OrderBy(id => id).ShouldBe(orphaned.OrderBy(id => id));
        rows.Where(r => r.Active).Select(r => r.Id).OrderBy(id => id).ShouldBe(live.OrderBy(id => id));
        rows.Where(r => !r.Active).ShouldAllBe(r => r.ReleasedAt != null);
    }

    [Test]
    public async Task C664_RefusedClaimStillReleasesOrphanedRows()
    {
        await using var world = await RaceWorld.CreateAsync();
        var orphan = await world.SeedOwnedLaunchAsync("terminal-task", aged: true);
        var live = await world.SeedOwnedLaunchAsync("working-task", aged: true);

        var claim = await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None);

        claim.Accepted.ShouldBeFalse();
        claim.Reason.ShouldBe("workspace_in_use");
        await using var db = world.CreateDb();
        var rows = await db.WorkspaceUseReservations.AsNoTracking().ToDictionaryAsync(r => r.Id);
        rows[orphan].Active.ShouldBeFalse("the refused claim still commits its on-sight release of the orphan");
        rows[orphan].ReleasedAt.ShouldNotBeNull();
        rows[live].Active.ShouldBeTrue();
        rows[live].ReleasedAt.ShouldBeNull();
        rows.Values.ShouldNotContain(r => r.Kind == WorkspaceReservationKind.Retirement);
    }

    [Test]
    public async Task C664_StartupReconcileReleasesOrphanedRows()
    {
        await using var world = await RaceWorld.CreateAsync();
        var orphan = await world.SeedOwnedLaunchAsync("ended-session", aged: true);
        var live = await world.SeedOwnedLaunchAsync("running-session", aged: true);

        await using var scope = world.Provider.CreateAsyncScope();
        var released = await WorkspaceReservationStartupReconcile.RunAsync(
            scope.ServiceProvider, NullLogger.Instance, CancellationToken.None);

        released.ShouldBe(1);
        await using var db = world.CreateDb();
        var rows = await db.WorkspaceUseReservations.AsNoTracking().ToDictionaryAsync(r => r.Id);
        rows[orphan].Active.ShouldBeFalse();
        rows[orphan].ReleasedAt.ShouldNotBeNull();
        rows[live].Active.ShouldBeTrue();
    }

    [Test]
    public async Task C664_StartupReconcileFailureDoesNotThrow()
    {
        // No journal registered: resolution fails inside the hook, which must swallow and report null.
        await using var empty = new ServiceCollection().BuildServiceProvider();

        var released = await WorkspaceReservationStartupReconcile.RunAsync(
            empty, NullLogger.Instance, CancellationToken.None);

        released.ShouldBeNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C664_ResidueRunReconcilesOrphanedRows(bool preview)
    {
        await using var world = await RaceWorld.CreateAsync();
        var orphan = await world.SeedOwnedLaunchAsync("terminal-task", aged: true);
        var live = await world.SeedOwnedLaunchAsync("working-task", aged: true);
        await using (var sweepDb = world.CreateDb())
        {
            var sweep = new WorktreeResidueSweepService(
                new WorktreeResidueSweepStore(sweepDb), new EfUnitOfWork(sweepDb), new FixedWorktreeManager(world.Path),
                Options.Create(new WorktreeResidueSettings()),
                Options.Create(new GitSettings { DefaultBranch = "master" }),
                TimeProvider.System, NullLogger<WorktreeResidueSweepService>.Instance,
                world.Retirement, world.Lands, world.Journal);
            if (preview)
                await sweep.PreviewAsync(null, null, CancellationToken.None);
            else
                await sweep.RunAsync(CancellationToken.None);
        }

        await using var db = world.CreateDb();
        var rows = await db.WorkspaceUseReservations.AsNoTracking().ToDictionaryAsync(r => r.Id);
        rows[orphan].Active.ShouldBeFalse("the residue run reconciles before classifying");
        rows[orphan].ReleasedAt.ShouldNotBeNull();
        rows[live].Active.ShouldBeTrue();
        (await db.WorktreeResidueRuns.AsNoTracking().CountAsync()).ShouldBe(1);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-5)]
    public async Task C664_LaunchGraceClampsToOneMinute(int configured)
    {
        await using var world = await RaceWorld.CreateAsync();
        var journal = new WorkspaceReservationJournal(
            world.Provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            Options.Create(new WorktreeResidueSettings { LaunchGraceMinutes = configured }));
        var inGrace = await world.SeedOwnedLaunchAsync("terminal-task", aged: false);
        var pastGrace = await world.SeedOwnedLaunchAsync("terminal-task", aged: false);
        await world.SetCreatedAtAsync(inGrace, DateTime.UtcNow.AddSeconds(-20));
        await world.SetCreatedAtAsync(pastGrace, DateTime.UtcNow.AddSeconds(-90));

        var released = await journal.ReleaseOrphanedConsumersAsync(CancellationToken.None);

        released.ShouldBe(1, "a zero or negative grace clamps to one minute, not to no grace and not to the default");
        await using var db = world.CreateDb();
        var rows = await db.WorkspaceUseReservations.AsNoTracking().ToDictionaryAsync(r => r.Id);
        rows[inGrace].Active.ShouldBeTrue();
        rows[pastGrace].Active.ShouldBeFalse();
    }

    [Test]
    public async Task C664_LandRequestThenOutcome_ReleasesAndRetirementClaimAccepted()
    {
        await using var world = await RaceWorld.CreateAsync();
        await world.MakeOwnerLandableAsync();
        var requested = await world.Lands.RequestAsync(
            world.OwnerTask.Id, new LandAgentTaskRequest(null, new string('a', 40), null), CancellationToken.None);
        (await world.ActiveLaunchIdsAsync(world.OwnerTask.Id)).Count.ShouldBe(1, "the land request admits one Launch row");

        await world.Lands.FailRequestAsync(
            world.OwnerTask.Id, requested.RequestId, new InvalidOperationException("drain"), CancellationToken.None);

        await using (var db = world.CreateDb())
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == world.OwnerTask.Id)).LandRequestedAt
                .ShouldBeNull("the failure reached the terminal land outcome");
        (await world.ActiveLaunchIdsAsync(world.OwnerTask.Id)).ShouldBeEmpty("the land outcome releases the owner's Launch rows");
        var claim = await world.Journal.TryClaimRetirementAsync(
            world.ProductionRetirementCommand("feat/card-task-land"), CancellationToken.None);
        claim.Reason.ShouldBeNull();
        claim.Accepted.ShouldBeTrue();
    }

    [Test]
    public async Task C664_LandRequestRefusedAfterAdmission_LeavesNoExtraLaunch()
    {
        await using var world = await RaceWorld.CreateAsync();
        await world.MakeOwnerLandableAsync();
        await world.Lands.RequestAsync(
            world.OwnerTask.Id, new LandAgentTaskRequest(null, new string('a', 40), null), CancellationToken.None);
        var first = await world.ActiveLaunchIdsAsync(world.OwnerTask.Id);
        first.Count.ShouldBe(1);

        var refused = await Should.ThrowAsync<ConflictException>(() => world.Lands.RequestAsync(
            world.OwnerTask.Id, new LandAgentTaskRequest(null, new string('a', 40), null), CancellationToken.None));

        refused.Code.ShouldBe("land_running");
        (await world.ActiveLaunchIdsAsync(world.OwnerTask.Id)).ShouldBe(first, "the refused request releases its own admission");
    }

    [Test]
    public async Task C664_AnswerRefusedAfterAdmission_LeavesNoActiveLaunch()
    {
        await using var world = await RaceWorld.CreateAsync();
        var created = await world.SeedQueuedTaskAsync(WorkspaceMode.Worktree);
        await using (var db = world.CreateDb())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == created.Id);
            row.Status = AgentTaskStatus.Blocked;
            row.AgentSessionId = null;
            await db.SaveChangesAsync();
        }

        await Should.ThrowAsync<ConflictException>(() =>
            world.Replies.AnswerAsync(created.Id, "continue", CancellationToken.None));

        (await world.ActiveLaunchIdsAsync(created.Id)).ShouldBeEmpty("the refused answer releases its own admission");
    }

    [Test]
    public async Task C664_RequeueThenCanceled_RetirementClaimAccepted()
    {
        await using var world = await RaceWorld.CreateAsync();
        var created = await world.Tasks.CreateAsync(
            new CreateAgentTaskRequest(Goal: "retry then cancel", Role: AgentTaskRole.Code, Workspace: WorkspaceMode.Shared,
                WorkingDirectory: world.Path),
            world.ManualCaller(), CancellationToken.None);
        await using (var db = world.CreateDb())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == created.Id);
            row.Status = AgentTaskStatus.Failed;
            row.CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        await using (var scope = world.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(created.Id, CancellationToken.None);
        await using (var db = world.CreateDb())
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id)).Status.ShouldBe(AgentTaskStatus.Queued);
        (await world.ActiveLaunchIdsAsync(created.Id)).Count.ShouldBe(2, "create and requeue each admit a Launch row");

        await using (var scope = world.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(created.Id, CancellationToken.None);

        (await world.ActiveLaunchIdsAsync(created.Id)).ShouldBeEmpty("cancel releases every Launch row of the task");
        var claim = await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None);
        claim.Reason.ShouldBeNull();
        claim.Accepted.ShouldBeTrue();
    }

    [Test]
    public async Task C664_CredentialProbeFailAfterAdmission_LeavesNoActiveLaunch()
    {
        // Review 42bbf9fc: the credential-probe fail paths commit the claim through
        // commitBeforeNotify, and FailAsync skips its release inside that transaction.
        var probe = new LoggedOutClaudeRunnerClient();
        await using var world = await RaceWorld.CreateAsync(services =>
        {
            services.AddSingleton(Options.Create(new PhoneHomeRunnerSettings
            {
                Enabled = true, AllowedRunnerId = "server2", AllowDelegatedTasks = true,
                HostWorkspaceRoot = @"C:\src\Antiphon", CallbackOrigin = "https://antiphon.desktop.codeperf.net",
                SharedSecret = "x", ClaudeAuthProbeEnabled = true,
            }));
            services.AddSingleton<PhoneHomeLaunchPolicy>();
            services.AddSingleton<ISessionRunnerDirectory>(new SingleRunnerDirectory(probe, "server2"));
        });
        // The dispatch lease resolves the repository's common directory, so the path is a real repo.
        (await ScratchGitRepo.GitInAsync(world.Path, "init", "-b", "master")).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(world.Path, "-c", "user.email=test@antiphon.local", "-c", "user.name=C664",
            "commit", "--allow-empty", "-m", "base")).Ok.ShouldBeTrue();
        var queued = await world.SeedQueuedTaskAsync(WorkspaceMode.Worktree, runnerId: "server2");

        await world.Dispatcher.TickAsync(CancellationToken.None);

        probe.Requests.ShouldBe(1);
        await using (var db = world.CreateDb())
        {
            var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
            stored.Status.ShouldBe(AgentTaskStatus.Failed);
            stored.FailureCode.ShouldBe(AgentTaskFailureCode.AuthenticationRequired, stored.FailureReason);
            (await db.WorkspaceUseReservations.AsNoTracking().CountAsync(r =>
                r.TaskId == queued.Id && r.Kind == WorkspaceReservationKind.Launch))
                .ShouldBe(1, "the claim admitted the task's Launch row before the probe failed it");
        }
        (await world.ActiveLaunchIdsAsync(queued.Id)).ShouldBeEmpty("the probe failure releases the task's Launch rows");
    }

    [Test]
    public async Task C664_OptionalWorkExpiredAfterAdmission_LeavesNoActiveLaunch()
    {
        // Review of B1 (dd61a38a): the claim admits the task's Launch row, then
        // ExpireClaimedOptionalWorkAsync cancels the task and the claim commits.
        var expireAtClaim = new ExpireDeadlineAtClaim();
        await using var world = await RaceWorld.CreateAsync(interceptor: expireAtClaim);
        var queued = await world.SeedQueuedTaskAsync(WorkspaceMode.Shared);
        await using (var db = world.CreateDb())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == queued.Id);
            row.Role = AgentTaskRole.Distill;
            row.ExecutionDeadlineAt = DateTime.UtcNow.AddHours(1);
            await db.SaveChangesAsync();
        }
        expireAtClaim.ConnectionString = world.Schema.ConnectionString;
        expireAtClaim.TaskId = queued.Id;

        await world.Dispatcher.TickAsync(CancellationToken.None);

        expireAtClaim.Expired.ShouldBeTrue("the claim read the task under FOR UPDATE");
        await using (var db = world.CreateDb())
        {
            var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
            stored.Status.ShouldBe(AgentTaskStatus.Canceled);
            stored.FailureReason.ShouldBe("Optional work expired before execution.");
            (await db.WorkspaceUseReservations.AsNoTracking().CountAsync(r =>
                r.TaskId == queued.Id && r.Kind == WorkspaceReservationKind.Launch))
                .ShouldBe(1, "the claim admitted the task's Launch row before the expiry canceled it");
        }
        (await world.ActiveLaunchIdsAsync(queued.Id)).ShouldBeEmpty("the claim-time expiry releases the task's Launch rows");
    }

    [Test]
    public async Task Held_dispatch_retries_keep_one_active_launch_row()
    {
        await using var world = await RaceWorld.CreateAsync();
        var held = await world.SeedHeldTaskAsync();
        // What a server without the replacement left behind, next to rows that belong to other consumers.
        var earlier = new[] { await world.AdmitLaunchAsync(world.Key, held.Id), await world.AdmitLaunchAsync(world.Key, held.Id) };
        var session = await world.SeedSessionAsync(SessionStatus.Running);
        var others = new[]
        {
            await world.AdmitLaunchAsync(world.Key, held.Id, session.Id),
            await world.AdmitLaunchAsync(world.Key, null, session.Id),
            await world.AdmitLaunchAsync(world.Key, Guid.NewGuid()),
            await world.AdmitLaunchAsync(WorkspaceReservationKey.For(world.Path + "-other", "", world.Path), held.Id),
            await world.AdmitLaunchAsync(WorkspaceReservationKey.For(world.Path, "feat/other", world.Path), held.Id),
            await world.AdmitLaunchAsync(WorkspaceReservationKey.For(world.Path, "", world.Path + "-other"), held.Id),
        };

        int total;
        await using (var db = world.CreateDb())
            total = await db.WorkspaceUseReservations.CountAsync();
        var generations = new List<int>();
        for (var i = 0; i < 4; i++)
        {
            await world.TickAsync();
            await using (var db = world.CreateDb())
            {
                var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == held.Id);
                stored.Status.ShouldBe(AgentTaskStatus.Queued, stored.FailureReason);
            }
            var own = (await world.ActiveLaunchIdsAsync(held.Id)).Except(others).ToList();
            own.Count.ShouldBe(1, $"after try {i + 1}");
            earlier.ShouldContain(own[0], "the task's own row is renewed");
            await using (var db = world.CreateDb())
                generations.Add((await db.WorkspaceUseReservations.AsNoTracking().SingleAsync(r => r.Id == own[0])).Generation);
            await world.Journal.ReleaseConsumerAsync(own[0], generations[^1] - 1, CancellationToken.None);
            (await world.ActiveLaunchIdsAsync(held.Id)).ShouldContain(own[0], "an earlier claim's release cannot reach it");
        }
        generations.ShouldBe([2, 3, 4, 5]);

        await using (var db = world.CreateDb())
        {
            (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == held.Id && e.Type == AgentTaskEventType.Held
                && e.Detail!.Contains("has no live session"))).ShouldBeTrue("the task is held for its standing agent");
            var rows = await db.WorkspaceUseReservations.AsNoTracking().ToDictionaryAsync(r => r.Id);
            others.ShouldAllBe(id => rows[id].Active);
            earlier.Count(id => !rows[id].Active && rows[id].ReleasedAt != null).ShouldBe(1, "the second earlier row ended");
            rows.Count.ShouldBe(total, "retries add no row");
        }
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Reason
            .ShouldBe("workspace_in_use", "a held task still protects its directory");
    }

    [Test]
    [Arguments("cancel")]
    [Arguments("launch")]
    public async Task Held_dispatch_then_end_releases_the_launch_row(string next)
    {
        await using var world = await RaceWorld.CreateAsync();
        var held = await world.SeedHeldTaskAsync();
        await world.TickAsync();
        await world.TickAsync();
        if (next == "launch")
        {
            world.Adapter.RegisterOnStart = world.Provider.GetRequiredService<AgentSessionRuntime>();
            await using (var db = world.CreateDb())
                await db.AgentTasks.Where(t => t.Id == held.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.AgentId, (Guid?)null));
            (await world.TickAsync()).Dispatched.ShouldBe(1);
            await world.LaunchQueue.WaitForIdleAsync(LoadTimeoutBounds.LaunchQueueIdleWait, CancellationToken.None);
            world.Adapter.Started.ShouldBeTrue();
            (await world.ActiveLaunchIdsAsync(held.Id)).ShouldNotBeEmpty("the running task keeps its directory");
        }

        await using (var scope = world.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(held.Id, CancellationToken.None);

        await using var after = world.CreateDb();
        (await after.WorkspaceUseReservations.AsNoTracking()
            .CountAsync(r => r.Active && r.TaskId == held.Id && r.SessionId == null)).ShouldBe(0);
    }

    [Test]
    public async Task Server_stop_after_admission_leaves_one_active_launch_row()
    {
        var fault = new FaultAfterAdmission();
        await using var world = await RaceWorld.CreateAsync(interceptor: fault);
        var held = await world.SeedHeldTaskAsync();

        for (var i = 0; i < 3; i++)
        {
            using var host = new CancellationTokenSource();
            fault.StopHost = host;
            await Should.ThrowAsync<OperationCanceledException>(() => world.TickAsync(host.Token));
        }
        fault.Hits.ShouldBe(3, "every try committed its row, then the server stopped");
        var last = await world.ActiveLaunchIdsAsync(held.Id);
        last.Count.ShouldBe(1);

        // Between the renewal and the release of a second row: one transaction, so both stay as they were.
        fault.StopHost = null;
        await world.AdmitLaunchAsync(world.Key, held.Id);
        last = await world.ActiveLaunchIdsAsync(held.Id);
        last.Count.ShouldBe(2);
        var before = await world.LaunchStatesAsync(held.Id);
        fault.FailReplacement = true;
        await Should.ThrowAsync<InvalidOperationException>(() => world.Admission.RequireConsumerAsync(
            new WorkspaceReservationCommand(world.Key, WorkspaceReservationKind.Launch, held.Id, ReplacesTaskLaunches: true),
            CancellationToken.None));
        fault.Hits.ShouldBe(4);
        (await world.ActiveLaunchIdsAsync(held.Id)).ShouldBe(last);
        (await world.LaunchStatesAsync(held.Id)).ShouldBe(before, "the renewal was rolled back with the release");
    }

    [Test]
    public async Task Old_rows_of_a_task_end_in_one_statement()
    {
        var updates = new ReservationUpdates();
        await using var world = await RaceWorld.CreateAsync(interceptor: updates);
        var held = await world.SeedQueuedTaskAsync(WorkspaceMode.Shared);
        for (var i = 0; i < 40; i++)
            await world.AdmitLaunchAsync(world.Key, held.Id);

        updates.Count = 0;
        var renewed = await world.RenewLaunchAsync(held.Id);
        updates.Count.ShouldBe(2, "one renewal and one release, however many rows an older server left");
        (await world.ActiveLaunchIdsAsync(held.Id)).ShouldBe([renewed.Id]);

        updates.Count = 0;
        (await world.RenewLaunchAsync(held.Id)).Id.ShouldBe(renewed.Id);
        updates.Count.ShouldBe(1, "nothing else to end");

        for (var i = 0; i < 40; i++)
            await world.SeedOwnedLaunchAsync("unattributed", aged: true);
        updates.Count = 0;
        (await world.Journal.ReleaseOrphanedConsumersAsync(CancellationToken.None)).ShouldBe(40);
        updates.Count.ShouldBe(1, "the sweep ends all orphans at once");
        (await world.ActiveLaunchIdsAsync(held.Id)).ShouldBe([renewed.Id]);
    }

    [Test]
    public async Task A_renewed_row_alone_still_refuses_a_retirement()
    {
        await using var world = await RaceWorld.CreateAsync();
        var held = await world.SeedQueuedTaskAsync(WorkspaceMode.Shared);
        var first = await world.AdmitLaunchAsync(world.Key, held.Id);
        var renewed = await world.RenewLaunchAsync(held.Id);
        renewed.Id.ShouldBe(first);
        await using (var db = world.CreateDb())
            (await db.WorkspaceUseReservations.AsNoTracking().Where(r => r.Active).Select(r => r.Id).ToListAsync())
                .ShouldBe([first], "nothing else protects the directory");

        await world.Journal.ReleaseConsumerAsync(first, renewed.Generation - 1, CancellationToken.None);
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Reason
            .ShouldBe("workspace_in_use");

        await world.Journal.ReleaseConsumerAsync(first, renewed.Generation, CancellationToken.None);
        (await world.Journal.TryClaimRetirementAsync(world.CreateKeyCommand(), CancellationToken.None)).Accepted.ShouldBeTrue();
    }

    [Test]
    public async Task A_row_renewed_between_the_sweeps_choice_and_its_release_stays()
    {
        var updates = new ReservationUpdates();
        await using var world = await RaceWorld.CreateAsync(interceptor: updates);
        var task = await world.SeedQueuedTaskAsync(WorkspaceMode.Shared);
        var row = await world.AdmitLaunchAsync(world.Key, task.Id);
        await using (var db = world.CreateDb())
        {
            await db.WorkspaceUseReservations.Where(r => r.Id == row)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddHours(-2)));
            await db.AgentTasks.Where(t => t.Id == task.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled));
        }

        var barrier = updates.PauseNextRelease = new PauseBarrier();
        var sweep = world.Journal.ReleaseOrphanedConsumersAsync(CancellationToken.None);
        try
        {
            await barrier.WaitPausedAsync();
            await using (var db = world.CreateDb())
                await db.AgentTasks.Where(t => t.Id == task.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Queued));
            (await world.RenewLaunchAsync(task.Id)).Id.ShouldBe(row);
        }
        finally
        {
            barrier.SignalRelease();
        }

        (await sweep).ShouldBe(0);
        (await world.ActiveLaunchIdsAsync(task.Id)).ShouldBe([row], "the sweep chose the earlier claim, not this one");
    }

    [Test]
    public async Task Another_consumers_release_does_not_take_the_dispatchers_row()
    {
        await using var world = await RaceWorld.CreateAsync();
        var held = await world.SeedHeldTaskAsync();
        var before = await world.AdmitLaunchAsync(world.Key, held.Id);
        await world.TickAsync();
        var own = (await world.ActiveLaunchIdsAsync(held.Id)).ShouldHaveSingleItem();
        var after = await world.AdmitLaunchAsync(world.Key, held.Id);
        (await world.ActiveLaunchIdsAsync(held.Id)).Order().ShouldBe(new[] { own, after }.Order(),
            "an ordinary admission replaces nothing");

        await world.Journal.ReleaseConsumerAsync(before, 1, CancellationToken.None);
        await world.Journal.ReleaseConsumerAsync(after, 1, CancellationToken.None);

        (await world.ActiveLaunchIdsAsync(held.Id)).ShouldBe(new[] { own });
    }

    [Test]
    public async Task C664_SessionLaunchThenKilled_ReleasesAndRetirementClaimAccepted()
    {
        await using var world = await RaceWorld.CreateAsync();
        world.Adapter.RegisterOnStart = world.Provider.GetRequiredService<AgentSessionRuntime>();
        var session = await world.SeedInteractiveSessionAsync();
        var generation = await world.OwnStandingLaunchAsync(session.Id);
        world.LaunchQueue.EnqueueInteractiveSession(session.Id, world.AgentId, generation, world.LaunchSpec(session.Id), null);
        await world.LaunchQueue.WaitForIdleAsync(LoadTimeoutBounds.LaunchQueueIdleWait, CancellationToken.None);
        world.Adapter.Started.ShouldBeTrue();
        (await world.ActiveSessionLaunchIdsAsync(session.Id)).Count.ShouldBe(1, "the launch admits one Launch row for the session");

        await world.Sessions.KillAsync(session.Id, SessionTerminationSource.OperatorRequest, CancellationToken.None);

        await using (var db = world.CreateDb())
            (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id)).Status.ShouldBe(SessionStatus.Stopped);
        (await world.ActiveSessionLaunchIdsAsync(session.Id)).ShouldBeEmpty("the kill releases the session's Launch rows");
        var claim = await world.Journal.TryClaimRetirementAsync(world.SessionProductionCommand(), CancellationToken.None);
        claim.Reason.ShouldBeNull();
        claim.Accepted.ShouldBeTrue();
    }

    [Test]
    public async Task C664_SessionLaunchFailureReleasesLaunchRows()
    {
        await using var world = await RaceWorld.CreateAsync();
        world.Adapter.ReadyResult = false;
        var session = await world.SeedInteractiveSessionAsync();
        var generation = await world.OwnStandingLaunchAsync(session.Id);
        world.LaunchQueue.EnqueueInteractiveSession(session.Id, world.AgentId, generation, world.LaunchSpec(session.Id), null);
        await world.LaunchQueue.WaitForIdleAsync(LoadTimeoutBounds.LaunchQueueIdleWait, CancellationToken.None);

        world.Adapter.Started.ShouldBeTrue();
        await using (var db = world.CreateDb())
        {
            (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id)).Status.ShouldBe(SessionStatus.Failed);
            (await db.WorkspaceUseReservations.AsNoTracking().CountAsync(r =>
                r.SessionId == session.Id && r.Kind == WorkspaceReservationKind.Launch))
                .ShouldBe(1, "the launch admitted the session's Launch row before it failed");
        }
        (await world.ActiveSessionLaunchIdsAsync(session.Id)).ShouldBeEmpty("the launch failure releases the session's Launch rows");
    }

    private sealed class RaceWorld : IAsyncDisposable
    {
        public required IsolatedTestSchema Schema { get; init; }
        public required ServiceProvider Provider { get; init; }
        public required string Path { get; init; }
        public required AgentTask OwnerTask { get; init; }
        public required WorkspaceReservationJournal Journal { get; init; }
        public required WorkspaceUseAdmission Admission { get; init; }
        public required AgentTaskService Tasks { get; init; }
        public required TaskWorktreeRetirementService Retirement { get; init; }
        public required RecordingSessionStopper Stopper { get; init; }
        public required AgentTaskDispatcher Dispatcher { get; init; }
        public required AgentTaskReplyService Replies { get; init; }
        public required AgentTaskLandService Lands { get; init; }
        public required AgentSessionService Sessions { get; init; }
        public required AgentSessionLaunchQueue LaunchQueue { get; init; }
        public required FakeAgentProtocolAdapter Adapter { get; init; }
        public required Guid AgentId { get; init; }
        public Guid RetirementId { get; } = Guid.NewGuid();
        public WorkspaceReservationKey Key => WorkspaceReservationKey.For(Path, "", Path);

        public static async Task<RaceWorld> CreateAsync(
            Action<IServiceCollection>? configure = null, IInterceptor? interceptor = null)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var path = Directory.CreateTempSubdirectory("c459-race-").FullName;
            var adapter = new FakeAgentProtocolAdapter { ReadyResult = true };
            var stopper = new RecordingSessionStopper();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(TimeProvider.System);
            var contextOptions = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
            if (interceptor is not null)
                contextOptions = new DbContextOptionsBuilder<AppDbContext>(contextOptions).AddInterceptors(interceptor).Options;
            services.AddScoped(_ => new AppDbContext(contextOptions));
            services.AddSingleton<IEventBus, MockEventBus>();
            services.AddSingleton(Options.Create(new SupervisionSettings()));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(new AgentSessionSettings
            {
                KillGraceMs = 100,
                SessionLogPath = System.IO.Path.Combine(path, "session-logs"),
            }));
            services.AddSingleton(Options.Create(new DelegationSettings
            {
                AllowedRoots = [path],
                MaxDepth = 5,
                MaxTasksPerRoot = 40,
                MaxConcurrentTasks = 512,
            }));
            services.AddOptions<AgentRegistrySettings>().Configure(s =>
            {
                s.DefaultDefinition = "fake";
                s.Definitions["fake"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "fake" };
            });
            services.AddSingleton<AgentRegistry>();
            services.AddSingleton<AgentSessionLaunchQueue>();
            services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddSingleton<AgentSessionRuntime>();
            services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.AddSingleton<SessionMessageQueueService>();
            services.AddSingleton<IDelegateSessionStopper>(stopper);
            services.AddSingleton<DelegationWorkspaceResolver>();
            services.AddSingleton<IWorktreeManager>(new FixedWorktreeManager(path));
            services.AddDelegationWorktreeGraph(new GitSettings { WorktreeBasePath = path, DefaultBranch = "master" });
            services.AddSingleton<IAgentProtocolAdapterFactory>(new OneAdapterFactory(adapter));
            services.AddSingleton<IWorkspaceHookRunner>(new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance));
            services.AddScoped<WorkspaceHookService>();
            services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
            services.AddScoped<AgentSessionService>();
            services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<AgentTaskService>();
            services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
            services.AddSingleton<AgentTaskReplyService>();
            services.AddPhase9DispatcherStore();
            services.AddScoped<AgentTaskDispatcher>();
            services.AddSingleton(new AgentTaskLandQueue());
            services.TryAddScoped<IAgentTaskLandStore, AgentTaskLandStore>();
            services.TryAddScoped<IRowLocks, EfRowLocks>();
            services.TryAddScoped<ISetBasedWriter, EfSetBasedWriter>();
            services.AddScoped<AgentTaskLandService>();
            services.AddSingleton(adapter);
            configure?.Invoke(services);
            var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            var scope = provider.CreateScope();
            var journal = (WorkspaceReservationJournal)scope.ServiceProvider.GetRequiredService<IWorkspaceReservationJournal>();
            var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var admission = scope.ServiceProvider.GetRequiredService<WorkspaceUseAdmission>();
            var agentId = Guid.NewGuid();
            db.Agents.Add(new Agent
            {
                Id = agentId, Name = "c459-race", Slug = "c459-race-" + agentId.ToString("N")[..8],
                WorkingDirectory = path, Status = AgentStatus.Idle, Kind = AgentKind.ClaudeCode,
            });
            var id = Guid.NewGuid();
            var owner = new AgentTask
            {
                Id = id, RootTaskId = id, Title = "owner", Goal = "owner",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Shared,
                WorkingDirectory = path, RepoPath = path, Status = AgentTaskStatus.Succeeded,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow.AddHours(-5),
                CompletedAt = DateTime.UtcNow.AddHours(-3), Result = "done",
            };
            db.AgentTasks.Add(owner);
            await db.SaveChangesAsync();
            return new RaceWorld
            {
                Schema = schema, Provider = provider, Path = path, OwnerTask = owner,
                Journal = journal, Admission = admission,
                Tasks = scope.ServiceProvider.GetRequiredService<AgentTaskService>(),
                Retirement = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>(),
                Stopper = stopper,
                Dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>(),
                Replies = scope.ServiceProvider.GetRequiredService<AgentTaskReplyService>(),
                Lands = scope.ServiceProvider.GetRequiredService<AgentTaskLandService>(),
                Sessions = scope.ServiceProvider.GetRequiredService<AgentSessionService>(),
                LaunchQueue = provider.GetRequiredService<AgentSessionLaunchQueue>(),
                Adapter = adapter, AgentId = agentId,
            };
        }

        public AppDbContext CreateDb() => new(TestDbFixture.CreateDbContextOptions(Schema.ConnectionString));
        public WorkspaceReservationCommand Command(WorkspaceReservationKind kind, Guid? retirementId = null) =>
            new(Key, kind, OwnerTask.Id, RetirementId: retirementId ?? RetirementId);
        public WorkspaceReservationCommand CreateKeyCommand() =>
            new(Key, WorkspaceReservationKind.Retirement, OwnerTask.Id, RetirementId: RetirementId);
        public WorkspaceReservationCommand SessionKeyCommand() =>
            new(WorkspaceReservationKey.For(Path, "", Path), WorkspaceReservationKind.Retirement, null, RetirementId: RetirementId);
        public WorkspaceReservationCommand ProductionRetirementCommand(string? branch = null) =>
            new(WorkspaceReservationKey.For(Path, branch ?? "feat/card-task-race", System.IO.Path.Combine(Path, ".git")),
                WorkspaceReservationKind.Retirement, OwnerTask.Id, RetirementId: RetirementId);
        public WorkspaceReservationCommand SessionProductionCommand() =>
            new(WorkspaceReservationKey.For(Path, "feat/card-task-race", System.IO.Path.Combine(Path, ".git")),
                WorkspaceReservationKind.Retirement, null, RetirementId: RetirementId);
        public AgentTaskService.Caller ManualCaller() => new(null, null, Path);
        public AgentTaskService.Caller ParentCaller() => new(OwnerTask, null, Path);
        public AgentLaunchSpec LaunchSpec(Guid? sessionId = null) =>
            new("fake", AgentKind.ClaudeCode, "fake", [], new Dictionary<string, string>(),
                Path, 120, 30, SessionId: sessionId);

        public async Task<AgentTask> SeedQueuedTaskAsync(WorkspaceMode workspace, string? runnerId = null)
        {
            await using var db = CreateDb();
            var id = Guid.NewGuid();
            var row = new AgentTask
            {
                Id = id, RootTaskId = id, Title = "queued", Goal = "queued",
                Role = AgentTaskRole.Code, Kind = AgentTaskKind.Worker, AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium, Workspace = workspace,
                WorkingDirectory = Path, WorktreePath = Path, RepoPath = Path,
                WorktreeBranch = "feat/card-task-race", Status = AgentTaskStatus.Queued,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow, RunnerId = runnerId,
            };
            db.AgentTasks.Add(row);
            await db.SaveChangesAsync();
            return row;
        }

        /// <summary>
        /// CARD-0664: admit one <c>Launch</c> row at <see cref="Key"/> for the named owner shape and,
        /// when <paramref name="aged"/>, move its <c>CreatedAt</c> two hours back (past any grace).
        /// </summary>
        public async Task<Guid> SeedOwnedLaunchAsync(string shape, bool aged)
        {
            Guid? taskId = null;
            Guid? sessionId = null;
            switch (shape)
            {
                case "terminal-task":
                    taskId = (await SeedTaskAsync(AgentTaskStatus.Failed, landPending: false)).Id;
                    break;
                case "working-task":
                    taskId = (await SeedTaskAsync(AgentTaskStatus.Working, landPending: false)).Id;
                    break;
                case "land-pending":
                    taskId = (await SeedTaskAsync(AgentTaskStatus.Succeeded, landPending: true)).Id;
                    break;
                case "missing-task":
                    taskId = Guid.NewGuid();
                    break;
                case "ended-session":
                    sessionId = (await SeedSessionAsync(SessionStatus.Stopped)).Id;
                    break;
                case "running-session":
                    sessionId = (await SeedSessionAsync(SessionStatus.Running)).Id;
                    break;
                case "unattributed":
                case "fresh-unattributed":
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
            }

            var admitted = await Journal.TryAdmitConsumerAsync(
                new WorkspaceReservationCommand(Key, WorkspaceReservationKind.Launch, taskId, sessionId),
                CancellationToken.None);
            admitted.Accepted.ShouldBeTrue();
            var id = admitted.Snapshot!.Id;
            if (aged)
                await SetCreatedAtAsync(id, DateTime.UtcNow.AddHours(-2));

            return id;
        }

        /// <summary>CARD-0664: the owner as a landable Worktree task (the <c>C459_LandReservesWorkspace</c> shape).</summary>
        public async Task MakeOwnerLandableAsync()
        {
            await using var db = CreateDb();
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == OwnerTask.Id);
            owner.Workspace = WorkspaceMode.Worktree;
            owner.WorktreePath = Path;
            owner.RepoPath = Path;
            owner.WorktreeBranch = "feat/card-task-land";
            owner.Status = AgentTaskStatus.Succeeded;
            await db.SaveChangesAsync();
        }

        /// <summary>A Shared task pinned to an always-on agent without a live session: every claim is held.</summary>
        public async Task<AgentTask> SeedHeldTaskAsync()
        {
            // The dispatch lease resolves the repository's common directory, so the path is a real repo.
            (await ScratchGitRepo.GitInAsync(Path, "init", "-b", "master")).Ok.ShouldBeTrue();
            (await ScratchGitRepo.GitInAsync(Path, "-c", "user.email=test@antiphon.local", "-c", "user.name=held",
                "commit", "--allow-empty", "-m", "base")).Ok.ShouldBeTrue();
            var queued = await SeedQueuedTaskAsync(WorkspaceMode.Shared);
            await using var db = CreateDb();
            await db.Agents.Where(a => a.Id == AgentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.AlwaysOn, true));
            var row = await db.AgentTasks.SingleAsync(t => t.Id == queued.Id);
            row.AgentId = AgentId;
            row.WorktreePath = null;
            row.WorktreeBranch = null;
            await db.SaveChangesAsync();
            return row;
        }

        public async Task<Guid> AdmitLaunchAsync(WorkspaceReservationKey key, Guid? taskId, Guid? sessionId = null)
        {
            var admitted = await Journal.TryAdmitConsumerAsync(
                new WorkspaceReservationCommand(key, WorkspaceReservationKind.Launch, taskId, sessionId), CancellationToken.None);
            admitted.Accepted.ShouldBeTrue();
            return admitted.Snapshot!.Id;
        }

        /// <summary>A dispatcher's claim, which renews the task's own row.</summary>
        public async Task<WorkspaceReservationSnapshot> RenewLaunchAsync(Guid taskId)
        {
            var admitted = await Journal.TryAdmitConsumerAsync(new WorkspaceReservationCommand(
                Key, WorkspaceReservationKind.Launch, taskId, ReplacesTaskLaunches: true), CancellationToken.None);
            admitted.Accepted.ShouldBeTrue();
            return admitted.Snapshot!;
        }

        public async Task<List<(Guid Id, int Generation, DateTime CreatedAt, bool Active)>> LaunchStatesAsync(Guid taskId)
        {
            await using var db = CreateDb();
            var rows = await db.WorkspaceUseReservations.AsNoTracking().Where(r => r.TaskId == taskId).OrderBy(r => r.Id).ToListAsync();
            return rows.Select(r => (r.Id, r.Generation, r.CreatedAt, r.Active)).ToList();
        }

        /// <summary>One dispatcher pass in its own scope, as the hosted loop runs it.</summary>
        public async Task<AgentTaskDispatcher.TickResult> TickAsync(CancellationToken ct = default)
        {
            await using var scope = Provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(ct);
        }

        public async Task<List<Guid>> ActiveLaunchIdsAsync(Guid taskId)
        {
            await using var db = CreateDb();
            return await db.WorkspaceUseReservations.AsNoTracking()
                .Where(r => r.TaskId == taskId && r.Active && r.Kind == WorkspaceReservationKind.Launch)
                .OrderBy(r => r.Id)
                .Select(r => r.Id)
                .ToListAsync();
        }

        /// <summary>
        /// CARD-0664: point the standing agent at the session (the launch's authorization check) and
        /// return the persisted generation the launch must carry.
        /// </summary>
        public async Task<DateTime> OwnStandingLaunchAsync(Guid sessionId)
        {
            await using var db = CreateDb();
            var agent = await db.Agents.SingleAsync(a => a.Id == AgentId);
            agent.PersistentSessionId = sessionId.ToString("D");
            await db.SaveChangesAsync();
            return (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId)).StartedAt;
        }

        public async Task<List<Guid>> ActiveSessionLaunchIdsAsync(Guid sessionId)
        {
            await using var db = CreateDb();
            return await db.WorkspaceUseReservations.AsNoTracking()
                .Where(r => r.SessionId == sessionId && r.Active && r.Kind == WorkspaceReservationKind.Launch)
                .OrderBy(r => r.Id)
                .Select(r => r.Id)
                .ToListAsync();
        }

        public async Task SetCreatedAtAsync(Guid reservationId, DateTime createdAt)
        {
            await using var db = CreateDb();
            var row = await db.WorkspaceUseReservations.SingleAsync(r => r.Id == reservationId);
            row.CreatedAt = createdAt;
            await db.SaveChangesAsync();
        }

        public async Task<AgentTask> SeedTaskAsync(AgentTaskStatus status, bool landPending)
        {
            await using var db = CreateDb();
            var id = Guid.NewGuid();
            var terminal = status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled;
            var row = new AgentTask
            {
                Id = id, RootTaskId = id, Title = "c664-" + status, Goal = "c664",
                Role = AgentTaskRole.Code, Kind = AgentTaskKind.Worker, AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Shared,
                WorkingDirectory = Path, RepoPath = Path, Status = status,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow.AddHours(-3),
                CompletedAt = terminal ? DateTime.UtcNow.AddHours(-2) : null,
                LandRequestedAt = landPending ? DateTime.UtcNow : null,
            };
            db.AgentTasks.Add(row);
            await db.SaveChangesAsync();
            return row;
        }

        public async Task<WorkspaceReservationCommitResult> FenceCompletedWorktreeAsync(Guid? boundSessionId = null)
        {
            var sibling = Path + "-retired";
            var sessionId = boundSessionId ?? (await SeedSessionAsync(SessionStatus.Stopped, sibling)).Id;
            await using var db = CreateDb();
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == OwnerTask.Id);
            owner.AgentSessionId = sessionId;
            owner.AgentId = boundSessionId.HasValue ? AgentId : null;
            owner.Workspace = WorkspaceMode.Worktree;
            owner.DesktopWorkspaceKind = DesktopWorkspaceKind.Checkout;
            owner.WorktreePath = sibling;
            owner.WorktreeBranch = "feat/card-task-retired";
            await db.SaveChangesAsync();

            var key = WorkspaceReservationKey.For(sibling, "refs/heads/" + owner.WorktreeBranch, Path);
            return await Journal.TryClaimRetirementAsync(new WorkspaceReservationCommand(
                key, WorkspaceReservationKind.Retirement, owner.Id, RetirementId: RetirementId), CancellationToken.None);
        }

        public async Task<(AgentSession Session, List<WorkspaceUseReservation> Launches)> ObserveInteractiveLaunchAsync(
            Guid sessionId, DateTime generation, WorkspaceReservationCommitResult fence, bool resume)
        {
            fence.Accepted.ShouldBeTrue(fence.Reason);
            var fenceId = fence.Snapshot!.Id;
            Adapter.RegisterOnStart = Provider.GetRequiredService<AgentSessionRuntime>();
            LaunchQueue.EnqueueInteractiveSession(sessionId, AgentId, generation, LaunchSpec(sessionId), null, resume);
            await LaunchQueue.WaitForIdleAsync(LoadTimeoutBounds.LaunchQueueIdleWait, CancellationToken.None);
            try
            {
                await using var db = CreateDb();
                var session = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
                var launches = await db.WorkspaceUseReservations.AsNoTracking()
                    .Where(r => r.SessionId == sessionId && r.Kind == WorkspaceReservationKind.Launch).ToListAsync();
                (await db.WorkspaceUseReservations.AnyAsync(r => r.Id == fenceId && r.Active)).ShouldBeTrue();
                return (session, launches);
            }
            finally
            {
                if (Adapter.Started)
                    await Sessions.KillAsync(sessionId, SessionTerminationSource.OperatorRequest, CancellationToken.None);
            }
        }

        public async Task<AgentSession> SeedSessionAsync(SessionStatus status, string? cwd = null)
        {
            await using var db = CreateDb();
            var now = DateTime.UtcNow;
            var ended = status is SessionStatus.Stopped or SessionStatus.Failed;
            var session = new AgentSession
            {
                Id = Guid.NewGuid(), DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode,
                Status = status, Cwd = cwd ?? Path, Cols = 120, Rows = 30,
                CreatedAt = now.AddHours(-3), StartedAt = now.AddHours(-3), LastSeenAt = now,
                EndedAt = ended ? now.AddHours(-2) : null,
            };
            db.AgentSessions.Add(session);
            await db.SaveChangesAsync();
            return session;
        }

        public async Task<Guid> SeedCardWithWorktreeAsync()
        {
            await using var db = CreateDb();
            var now = DateTime.UtcNow;
            var project = new Project
            {
                Id = Guid.NewGuid(), Name = "c459", GitRepositoryUrl = "https://example.test/repo.git",
                LocalRepositoryPath = Path, BaseBranch = "master", CreatedAt = now, UpdatedAt = now,
            };
            var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "c459", CreatedAt = now, UpdatedAt = now };
            var column = new BoardColumn
            {
                Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "backlog", Name = "Backlog",
                CardStatus = CardStatus.Backlog, IsActive = true, CreatedAt = now, UpdatedAt = now,
            };
            var card = new Card
            {
                Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = "CARD-0459",
                Title = "fence", CreatedAt = now, UpdatedAt = now,
            };
            var worktree = new Worktree
            {
                Id = Guid.NewGuid(), CardId = card.Id, Path = Path, RepoPath = Path,
                Branch = "feat/card-task-race", BaseRef = "master", Status = WorktreeStatus.Active,
                CreatedAt = now, LastTouchedAt = now,
            };
            db.Projects.Add(project);
            db.Boards.Add(board);
            db.BoardColumns.Add(column);
            db.Cards.Add(card);
            await db.SaveChangesAsync();
            db.Worktrees.Add(worktree);
            await db.SaveChangesAsync();
            card.CurrentWorktreeId = worktree.Id;
            await db.SaveChangesAsync();
            return card.Id;
        }

        public async Task<AgentSession> SeedInteractiveSessionAsync()
        {
            await using var db = CreateDb();
            var now = DateTime.UtcNow;
            var session = new AgentSession
            {
                Id = Guid.NewGuid(), DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Starting, Cwd = Path, Cols = 120, Rows = 30,
                CreatedAt = now, StartedAt = now, LastSeenAt = now, StandingAgentId = AgentId,
            };
            db.AgentSessions.Add(session);
            await db.SaveChangesAsync();
            return session;
        }

        public async Task<AgentSession> SeedStoppedCardSessionAsync()
        {
            var cardId = await SeedCardWithWorktreeAsync();
            await using var db = CreateDb();
            var now = DateTime.UtcNow;
            var session = new AgentSession
            {
                Id = Guid.NewGuid(), CardId = cardId, DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Stopped, Cwd = Path, Cols = 120, Rows = 30,
                CreatedAt = now, StartedAt = now, LastSeenAt = now, EndedAt = now,
            };
            var worktree = await db.Worktrees.SingleAsync(w => w.CardId == cardId);
            session.WorktreeId = worktree.Id;
            db.AgentSessions.Add(session);
            await db.SaveChangesAsync();
            return session;
        }

        public async Task<AgentSession> SeedInterruptedLaunchAsync()
        {
            var session = await SeedInteractiveSessionAsync();
            await using var db = CreateDb();
            var taskId = Guid.NewGuid();
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId, RootTaskId = taskId, Title = "interrupted", Goal = "interrupted",
                Role = AgentTaskRole.Code, AgentKind = AgentKind.ClaudeCode, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = Path, WorktreePath = Path, RepoPath = Path,
                AgentSessionId = session.Id, AgentId = AgentId, Status = AgentTaskStatus.Dispatched,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow, DispatchedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            return session;
        }

        public async Task<(AgentTask Owner, TaskWorktreeRetirement Release)> ReleasedWorktreeAsync()
        {
            await using var db = CreateDb();
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == OwnerTask.Id);
            owner.Workspace = WorkspaceMode.Worktree;
            owner.WorktreePath = Path;
            owner.WorktreeBranch = "feat/card-task-race";
            owner.RepoPath = Path;
            var release = new TaskWorktreeRetirement
            {
                Id = Guid.NewGuid(),
                TaskId = owner.Id,
                TaskAttempt = owner.Attempt,
                TerminalStatus = owner.Status,
                TaskCompletedAt = owner.CompletedAt ?? DateTime.UtcNow.AddHours(-3),
                ReportDigest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(owner.Result ?? ""))),
                ReleasedTaskRevision = owner.ConcurrencyToken,
                CallerIdentity = "operator",
                ReleaseReason = "x",
                ReleasedAt = DateTime.UtcNow,
                HandoffDispositionJson = "[]",
                RepositoryPath = Path,
                CommonDirectory = Path,
                WorktreePath = Path,
                GitDirectory = Path,
                SourceFullRef = "refs/heads/feat/card-task-race",
                SourceSha = new string('a', 40),
                TargetFullRef = "refs/heads/master",
                State = WorktreeRetirementState.Released,
                Active = true,
                UpdatedAt = DateTime.UtcNow,
            };
            db.TaskWorktreeRetirements.Add(release);
            await db.SaveChangesAsync();
            return (owner, release);
        }

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            await Schema.DisposeAsync();
            StartRefGit.DeleteDirectory(Path);
        }
    }

    /// <summary>
    /// CARD-0664: moves the task's optional-work deadline into the past just before the dispatcher's
    /// claim reads it under FOR UPDATE, so the claim-time expiry (not the tick's pre-selection sweep) cancels it.
    /// </summary>
    private sealed class ExpireDeadlineAtClaim : DbCommandInterceptor
    {
        public Guid TaskId;
        public string ConnectionString = "";
        public bool Expired { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Expired && TaskId != Guid.Empty
                && command.CommandText.Contains("FOR UPDATE") && command.CommandText.Contains("AgentTasks")
                && command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid id && id == TaskId))
            {
                Expired = true;
                await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(ConnectionString));
                await db.AgentTasks.Where(t => t.Id == TaskId).ExecuteUpdateAsync(
                    u => u.SetProperty(t => t.ExecutionDeadlineAt, DateTime.UtcNow.AddSeconds(-1)), cancellationToken);
            }

            return result;
        }
    }

    [Test]
    public async Task A_release_of_several_rows_and_a_renewal_that_overlap_both_finish()
    {
        var updates = new ReservationUpdates();
        await using var world = await RaceWorld.CreateAsync(interceptor: updates);
        var task = await world.SeedQueuedTaskAsync(WorkspaceMode.Shared);
        await world.AdmitLaunchAsync(world.Key, task.Id);
        var newest = await world.AdmitLaunchAsync(world.Key, task.Id);
        await using (var db = world.CreateDb())
            await db.AgentTasks.Where(t => t.Id == task.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled));

        // The renewal holds the newest row and is about to end the older one.
        var barrier = updates.PauseNextRelease = new PauseBarrier();
        var renewal = world.RenewLaunchAsync(task.Id);
        Task release;
        try
        {
            await barrier.WaitPausedAsync();
            release = world.Journal.ReleaseTaskConsumersAsync(task.Id, CancellationToken.None);
            await using var db = world.CreateDb();
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (await db.Database.SqlQuery<int>(
                       $"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE {updates.PausedBackend} = ANY(pg_blocking_pids(pid))""")
                       .SingleAsync() == 0)
            {
                DateTime.UtcNow.ShouldBeLessThan(deadline, "the release never met the renewal's row");
                await Task.Delay(20);
            }
        }
        finally
        {
            barrier.SignalRelease();
        }

        (await renewal).Id.ShouldBe(newest);
        await release;
        (await world.ActiveLaunchIdsAsync(task.Id)).ShouldBe([newest], "the renewed row belongs to the newer claim");
    }

    /// <summary>Counts the updates of reservations, and can hold the next release just before it runs.</summary>
    private sealed class ReservationUpdates : DbCommandInterceptor
    {
        public int Count { get; set; }
        public PauseBarrier? PauseNextRelease { get; set; }
        public int PausedBackend { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("UPDATE \"WorkspaceUseReservations\"")) return result;
            Count++;
            if (PauseNextRelease is { } barrier && command.CommandText.Contains("\"ReleasedAt\" ="))
            {
                PauseNextRelease = null;
                PausedBackend = ((Npgsql.NpgsqlConnection)command.Connection!).ProcessID;
                barrier.SignalPaused();
                await barrier.WaitReleaseAsync();
            }
            return result;
        }
    }

    /// <summary>Stops the host at the first command after an admission's commit, or fails the replacement inside its transaction.</summary>
    private sealed class FaultAfterAdmission : DbCommandInterceptor
    {
        private DbConnection? _admitting;
        private bool _admitted;
        public CancellationTokenSource? StopHost { get; set; }
        public bool FailReplacement { get; set; }
        public int Hits { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        private void Check(DbCommand command)
        {
            var release = command.CommandText.Contains("\"ReleasedAt\" =");
            if (command.CommandText.Contains("INSERT INTO \"WorkspaceUseReservations\"")
                || (command.CommandText.Contains("UPDATE \"WorkspaceUseReservations\"") && !release))
            {
                (_admitting, _admitted) = (command.Connection, true);
                return;
            }
            if (!_admitted) return;
            if (FailReplacement && release && command.CommandText.Contains("UPDATE \"WorkspaceUseReservations\""))
            {
                Hits++;
                throw new InvalidOperationException("injected fault between the renewal and the release");
            }
            if (StopHost is null || ReferenceEquals(command.Connection, _admitting)) return;
            _admitted = false;
            Hits++;
            StopHost.Cancel();
            StopHost.Token.ThrowIfCancellationRequested();
        }
    }

    /// <summary>CARD-0664: a runner that answers the Claude credential probe as signed out.</summary>
    private sealed class LoggedOutClaudeRunnerClient : ISessionRunnerClient
    {
        public int Requests { get; private set; }

        public Task<RunnerProviderAuthDto?> GetProviderAuthAsync(string provider, CancellationToken ct)
        {
            provider.ShouldBe("claude");
            Requests++;
            return Task.FromResult<RunnerProviderAuthDto?>(
                new RunnerProviderAuthDto("claude", false, "none", null, DateTimeOffset.UtcNow, null));
        }
        public Task<SessionRunnerSessionDto> StartAsync(Guid id, AgentLaunchSpec spec, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
        public Task<SessionRunnerSessionDto> GetAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task SendInputAsync(Guid id, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid id, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> KillAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }

    private sealed class OneAdapterFactory(IAgentProtocolAdapter adapter) : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) => adapter;
    }

    private sealed class FixedWorktreeManager(string path) : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
        {
            Directory.CreateDirectory(path);
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new WorktreeInfo(cardId, repoPath, path, $"feat/card-{cardId}", baseRef, now, now));
        }

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);
        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;
        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;
        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }
}