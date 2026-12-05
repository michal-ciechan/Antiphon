using System.Net;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ReviewPackDispatchApiTests
{
    [Test]
    public Task A_dispatched_reviewer_receives_one_complete_brief_and_reads_its_pack() =>
        VerifyDeliveryAsync("launch");

    [Test]
    public Task A_busy_dispatched_reviewer_receives_one_complete_brief_after_turn_end() =>
        VerifyDeliveryAsync("busy");

    [Test]
    public Task A_dispatched_reviewer_recovers_a_brief_that_was_not_enqueued() =>
        VerifyDeliveryAsync("enqueue-recovery");

    [Test]
    public Task A_restarted_reviewer_confirms_its_prompt_without_resubmitting() =>
        VerifyDeliveryAsync("confirmation-recovery");

    private static async Task VerifyDeliveryAsync(string mode)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = budget.Token;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("review-pack-dispatch", "fixture.txt", "Reviewer fixture");
        string head;
        using (var git = new LibGit2Sharp.Repository(repo.Path))
            head = git.Head.Tip.Sha;

        const string group = "dispatch-fixture";
        var content = "# Context for the dispatched reviewer\n" + new string('x', 20_000);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        var freshAdapter = new FakeAgentProtocolAdapter { ReadyResult = true };
        var cut = new DeliveryCut(mode);
        Guid runId;
        int iteration;
        Guid taskId;
        Guid sessionId;
        DateTime generation;
        string launchToken;

        await using (var host = new DeliveryHost(schema.ConnectionString, repo.Path, freshAdapter, cut))
        {
            await using (var create = host.Services.CreateAsyncScope())
            {
                var db = create.ServiceProvider.GetRequiredService<AppDbContext>();
                var reviews = ActivatorUtilities.CreateInstance<ReviewService>(
                    create.ServiceProvider, new ReviewViewer("fixture", null, []));
                await ActivatorUtilities.CreateInstance<ReviewDemoSeeder>(create.ServiceProvider, reviews).SeedAsync(ct);
                var current = await db.ReviewRuns.Where(run => run.Subject.Repo == "acme/billing" && run.Status == ReviewRunStatus.AtGate)
                    .SelectMany(run => run.Iterations).OrderByDescending(row => row.Iteration).FirstAsync(ct);
                runId = current.RunId;
                iteration = current.Iteration;
                var run = await db.ReviewRuns.SingleAsync(row => row.Id == runId, ct);
                run.Status = ReviewRunStatus.Queued;
                run.WaitingOn = ReviewWaitingOn.Bot;
                current.HeadSha = head;
                var sequence = await db.ReviewNodeExecutions.Where(row => row.RunId == runId).MaxAsync(row => row.Sequence, ct);
                db.ReviewNodeExecutions.Add(new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = runId, Iteration = iteration, NodeId = "review",
                    Kind = ReviewNodeKind.FanOut, Status = ReviewNodeStatus.Running, Sequence = sequence + 1,
                });
                var node = new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = runId, Iteration = iteration, ItemKey = group, NodeId = "reviewer",
                    Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Running, StartedAt = DateTime.UtcNow, Sequence = sequence + 2,
                };
                db.ReviewNodeExecutions.Add(node);
                db.ReviewContextPacks.Add(new ReviewContextPack
                {
                    Id = Guid.NewGuid(), RunId = runId, Iteration = iteration, GroupKey = group, Content = content, Hash = digest,
                });
                db.Projects.Add(new Project
                {
                    Id = Guid.NewGuid(), Name = "Reviewer fixture", LocalRepositoryPath = repo.Path,
                    GitRepositoryUrl = repo.BareOrigin!, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync(ct);

                var runner = create.ServiceProvider.GetRequiredService<DelegationReviewAgentRunner>();
                var executor = host.Services.GetServices<IHostedService>().OfType<ReviewWorkflowExecutor>().Single();
                var claim = (await executor.ClaimAsync(db, runId, emitEvents: false, ct)).ShouldNotBeNull();
                var made = await runner.RunAsync(new ReviewAgentRequest(runId, iteration, current.Round, group, content, digest, ["SEED-0001"],
                    "acme/billing", null, head, 1, Host: ReviewHost.Local, LocalPath: repo.Path, NodeExecutionId: node.Id)
                    { Claim = claim }, ct);
                made.Status.ShouldBe(ReviewAgentStatus.Pending);
                taskId = Guid.Parse(made.Handle!);
                var task = await db.AgentTasks.AsNoTracking().SingleAsync(row => row.Id == taskId, ct);
                task.Status.ShouldBe(AgentTaskStatus.Queued);
                task.ReviewerNodeId.ShouldBe(node.Id);
            }

            cut.TaskId = taskId;
            await using (var dispatch = host.Services.CreateAsyncScope())
            {
                var result = await dispatch.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchQueuedAsync(ct);
                result.Dispatched.ShouldBe(1, $"the real dispatcher must claim the task: {result}");
            }
            var launch = host.Launch.Next.ShouldNotBeNull();
            sessionId = launch.SessionId;
            generation = launch.Generation;
            freshAdapter.RegisterOnStart = host.Services.GetRequiredService<AgentSessionRuntime>();
            await freshAdapter.EnableClaudeDialogObservationAsync(schema.ConnectionString, sessionId);
            freshAdapter.OnSubmitted = async body =>
            {
                await BridgeQueueHarness.InsertEntryAsync(sessionId, TranscriptKinds.UserPrompt, body,
                    timestamp: DateTime.UtcNow, connectionString: schema.ConnectionString);
                await BridgeQueueHarness.InsertEntryAsync(sessionId, TranscriptKinds.TurnEnd, stopReason: "end_turn",
                    connectionString: schema.ConnectionString);
            };

            var messageQueue = host.Services.GetRequiredService<SessionMessageQueueService>();
            if (mode == "busy")
            {
                // Startup records the end of any interrupted previous turn. Record activity by
                // the ready recipient after that boundary and before its dispatch brief is read.
                messageQueue.BeforeDispatchBriefRowLock = async _ =>
                {
                    messageQueue.BeforeDispatchBriefRowLock = null;
                    await StoreAwareTranscript.SetWorkingAsync(host.Services, schema.ConnectionString, sessionId, working: true);
                };
            }

            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            {
                var task = await db.AgentTasks.AsNoTracking().SingleAsync(row => row.Id == taskId, ct);
                task.AgentSessionId.ShouldBe(sessionId);
                task.Status.ShouldBe(AgentTaskStatus.Dispatched);
                var enqueued = await db.SessionQueuedMessages.AnyAsync(row => row.ExecutionTaskId == taskId, ct);
                enqueued.ShouldBe(mode != "enqueue-recovery");
            }

            await using (var launchScope = host.Services.CreateAsyncScope())
            {
                await launchScope.ServiceProvider.GetRequiredService<AgentSessionService>().LaunchInteractiveAsync(
                    sessionId, launch.AgentId, launch.Spec, remoteControlName: null, resume: false, notes: null,
                    ct, acceptedGeneration: generation);
            }
            freshAdapter.Started.ShouldBeTrue();
            freshAdapter.StartedSessionId.ShouldBe(sessionId);
            launchToken = freshAdapter.StartedEnv["ANTIPHON_TASK_TOKEN"];
            var marker = DelegationReportFormatter.TaskMarker(taskId);
            if (mode == "busy")
            {
                freshAdapter.SubmittedBodies.ShouldBeEmpty();
                await using var busy = host.Services.CreateAsyncScope();
                var db = busy.ServiceProvider.GetRequiredService<AppDbContext>();
                var queued = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(row => row.ExecutionTaskId == taskId, ct);
                queued.Status.ShouldBe(QueuedMessageStatus.Pending);
                queued.DeliveryAttempts.ShouldBe(0);
                await StoreAwareTranscript.SetWorkingAsync(host.Services, schema.ConnectionString, sessionId, working: false);
                await messageQueue.OnTurnEndAsync(sessionId, ct);
                await messageQueue.FlushIfIdleAsync(sessionId, ct);
            }

            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            {
                var prompts = await db.TranscriptEntries.AsNoTracking().Where(row => row.AgentSessionId == sessionId
                    && row.Kind == TranscriptKinds.UserPrompt && row.Text != null && row.Text.Contains(marker)).ToListAsync(ct);
                prompts.Count.ShouldBe(1, "the reviewer session must persist exactly one task-correlated UserPrompt");
                var brief = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(row => row.ExecutionTaskId == taskId, ct);
                PromptSubmissionMatch.IsCompleteIn(brief.Body, prompts[0].Text!).ShouldBeTrue();
            }
            var submitted = freshAdapter.SubmittedBodies.Where(body => body.Contains(marker, StringComparison.Ordinal)).ToArray();
            submitted.ShouldHaveSingleItem();
            cut.Fired.ShouldBe(mode is "enqueue-recovery" or "confirmation-recovery");

            if (mode == "confirmation-recovery")
            {
                await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
                var pendingReceipt = await db.SessionQueuedMessages.SingleAsync(row => row.ExecutionTaskId == taskId, ct);
                pendingReceipt.Status.ShouldBe(QueuedMessageStatus.Sent);
                pendingReceipt.DeliveryVerdict.ShouldBeNull();
                pendingReceipt.DeliveryAttempts.ShouldBe(1);
                (await db.TranscriptEntries.AnyAsync(row => row.AgentSessionId == sessionId
                    && row.Kind == TranscriptKinds.UserPrompt && row.Text == submitted[0], ct)).ShouldBeTrue();
            }
            else
            {
                await AssertReceiptAndPackAsync(host, schema.ConnectionString, taskId, sessionId, runId, iteration, group, launchToken, content,
                    DeliveryVerdict.Delivered, ct);
                return;
            }
        }

        var attached = new FakeAgentProtocolAdapter { ReadyResult = true };
        await using var restarted = new DeliveryHost(schema.ConnectionString, repo.Path, attached, cut: null);
        await attached.EnableClaudeDialogObservationAsync(schema.ConnectionString, sessionId);
        var runtime = restarted.Services.GetRequiredService<AgentSessionRuntime>();
        runtime.Register(sessionId, attached);
        runtime.SetTestAcceptedStartedAt(sessionId, generation);
        await using (var resume = restarted.Services.CreateAsyncScope())
        {
            var queue = resume.ServiceProvider.GetRequiredService<SessionMessageQueueService>();
            await queue.FlushIfIdleAsync(sessionId, ct);
            await queue.FlushIfIdleAsync(sessionId, ct);
        }
        attached.SubmittedBodies.ShouldBeEmpty();
        await AssertReceiptAndPackAsync(restarted, schema.ConnectionString, taskId, sessionId, runId, iteration, group, launchToken, content,
            DeliveryVerdict.LateConfirmed, ct);
    }

    private static async Task AssertReceiptAndPackAsync(DeliveryHost host, string connection, Guid taskId, Guid sessionId,
        Guid runId, int iteration, string group, string token, string content, DeliveryVerdict expectedVerdict, CancellationToken ct)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(row => row.Id == taskId, ct);
        (AgentTaskService.HashToken(token) == task.TokenHash).ShouldBeTrue("the launch credential matches the persisted task");
        var brief = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(row => row.ExecutionTaskId == taskId, ct);
        brief.DeliveryVerdict.ShouldBe(expectedVerdict);
        brief.DeliveryAttempts.ShouldBe(1);
        var marker = DelegationReportFormatter.TaskMarker(taskId);
        var prompt = await db.TranscriptEntries.AsNoTracking().SingleAsync(row => row.AgentSessionId == sessionId
            && row.Kind == TranscriptKinds.UserPrompt && row.Text != null && row.Text.Contains(marker), ct);
        PromptSubmissionMatch.IsCompleteIn(brief.Body, prompt.Text!).ShouldBeTrue();

        var text = prompt.Text!;
        if (DispatchBriefEvidence.TryReadPointerLocation(text, TypedBodySpill.TryReadOpeningTaskMarker(text), out var relative))
            text = await File.ReadAllTextAsync(Path.Combine(task.WorkingDirectory, relative), ct);
        var route = $"/api/review-runs/{runId:D}/packs/{iteration}/{group}";
        text.ShouldContain(route);
        text.ShouldContain("ANTIPHON_TASK_TOKEN");
        text.Contains(token, StringComparison.Ordinal).ShouldBeFalse();

        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(AgentTaskEndpoints.TokenHeader, token);
        using var fetched = await client.GetAsync(route, ct);
        fetched.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await fetched.Content.ReadAsStringAsync(ct)).ShouldBe(content);
        using var missing = await client.GetAsync(route + "-missing", ct);
        using var wrongIteration = await client.GetAsync($"/api/review-runs/{runId:D}/packs/{iteration + 1}/{group}", ct);
        using var wrongRun = await client.GetAsync($"/api/review-runs/{Guid.NewGuid():D}/packs/{iteration}/{group}", ct);
        foreach (var denied in new[] { missing, wrongIteration, wrongRun })
            denied.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var body = await missing.Content.ReadAsByteArrayAsync(ct);
        (await wrongIteration.Content.ReadAsByteArrayAsync(ct)).ShouldBe(body);
        (await wrongRun.Content.ReadAsByteArrayAsync(ct)).ShouldBe(body);

        var otherTaskId = Guid.NewGuid();
        var otherSessionId = Guid.NewGuid();
        var (otherToken, otherHash) = AgentTaskService.NewToken();
        var now = DateTime.UtcNow;
        db.AgentSessions.Add(new AgentSession
        {
            Id = otherSessionId, DefinitionName = "review-fixture", Status = SessionStatus.Running,
            CreatedAt = now, StartedAt = now, LastSeenAt = now, Cwd = task.WorkingDirectory,
        });
        db.AgentTasks.Add(new AgentTask
        {
            Id = otherTaskId, RootTaskId = otherTaskId, AgentSessionId = otherSessionId, Status = AgentTaskStatus.Dispatched,
            Goal = "Independently launched task", Title = "Other task", TokenHash = otherHash,
            WorkingDirectory = task.WorkingDirectory, CreatedAt = now, DispatchedAt = now,
        });
        await db.SaveChangesAsync(ct);
        using var unrelated = host.CreateClient();
        unrelated.DefaultRequestHeaders.Add(AgentTaskEndpoints.TokenHeader, otherToken);
        using var wrongTask = await unrelated.GetAsync(route, ct);
        wrongTask.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await wrongTask.Content.ReadAsByteArrayAsync(ct)).ShouldBe(body);

        (await db.AgentSessions.Where(session => session.Id == sessionId)
            .ExecuteUpdateAsync(update => update.SetProperty(session => session.Status, SessionStatus.Stopped), ct)).ShouldBe(1);
        using var stopped = await client.GetAsync(route, ct);
        stopped.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await stopped.Content.ReadAsByteArrayAsync(ct)).ShouldBe(body);
    }

    private sealed class DeliveryCut(string mode) : SaveChangesInterceptor
    {
        private int _fired;
        public Guid TaskId { get; set; }
        public bool Fired => Volatile.Read(ref _fired) != 0;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var messages = eventData.Context?.ChangeTracker.Entries<SessionQueuedMessage>()
                .Where(entry => TaskId != Guid.Empty && entry.Entity.ExecutionTaskId == TaskId);
            if (mode == "enqueue-recovery" && messages?.Any(entry => entry.State == EntityState.Added) == true
                && Interlocked.Exchange(ref _fired, 1) == 0)
                throw new InvalidOperationException("Injected failure before persisting the reviewer brief.");
            if (mode == "confirmation-recovery" && messages?.Any(entry => entry.State == EntityState.Modified
                    && entry.Entity.DeliveryVerdict == DeliveryVerdict.Delivered) == true
                && Interlocked.Exchange(ref _fired, 1) == 0)
                throw new OperationCanceledException("Injected interruption before persisting the reviewer receipt.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed record LaunchRequest(Guid SessionId, Guid AgentId, DateTime Generation, AgentLaunchSpec Spec);

    private sealed class CaptureLaunch : IAgentTaskLaunchSink
    {
        public LaunchRequest? Next { get; private set; }
        public void Enqueue(Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec) =>
            Next = new(sessionId, agentId, acceptedGeneration, spec);
    }

    private sealed class AdapterFactory(FakeAgentProtocolAdapter adapter) : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) => adapter;
    }

    private sealed class DeliveryHost(string connection, string checkout, FakeAgentProtocolAdapter adapter, DeliveryCut? cut)
        : AntiphonWebAppFactory
    {
        public CaptureLaunch Launch { get; } = new();
        protected override string ConnectionString => connection;

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            foreach (var hosted in services.Where(service => service.ServiceType == typeof(IHostedService)
                && (service.ImplementationType == typeof(AgentTaskDispatcherHostedService)
                    || service.ImplementationType == typeof(SessionReconciliationHostedService)
                    || service.ImplementationType == typeof(SessionHealthHostedService))).ToArray())
                services.Remove(hosted);
            services.RemoveAll<IAgentProtocolAdapterFactory>();
            services.AddSingleton<IAgentProtocolAdapterFactory>(new AdapterFactory(adapter));
            services.AddSingleton<IAgentTaskLaunchSink>(Launch);
            if (cut is not null)
                services.AddDbContext<AppDbContext>(options => options.AddInterceptors(cut));

            services.PostConfigure<ReviewExecutorSettings>(settings => settings.Enabled = false);
            services.PostConfigure<ReviewSettings>(settings =>
            {
                settings.Auth.Mode = ReviewAuthModes.GitHub;
                settings.Auth.ClientId = "fixture";
                settings.Auth.ClientSecret = "fixture";
                settings.Auth.KeyRingPath = Path.Combine(Path.GetDirectoryName(OperatorTokenPath)!, "review-keys");
                settings.PublicBaseUrl = null;
            });
            services.PostConfigure<ReviewAgentSettings>(settings => settings.Runner = "local");
            // Admission pacing for the live fleet can hold the fixture task before it reaches delivery.
            services.PostConfigure<SupervisionSettings>(settings => settings.CapacityRecovery.Enabled = false);
            services.PostConfigure<DelegationSettings>(settings =>
            {
                settings.Enabled = true;
                settings.AllowedRoots = [checkout];
                settings.BriefInlineMaxBytes = 12_000;
            });
            services.PostConfigure<AgentRegistrySettings>(settings =>
            {
                settings.DefaultDefinition = "review-fixture";
                settings.Definitions["review-fixture"] = new AgentDefinition
                {
                    Kind = "ClaudeCode",
                    Exe = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                };
            });
        }
    }
}
